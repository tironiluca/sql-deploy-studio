# Tests the packaged Windows application with isolated SQL Server LocalDB, and with
# disposable PostgreSQL and MySQL servers when their programs are installed.
# -RequireAllEngines fails when one of them is missing instead of leaving it out.
param([Parameter(Mandatory)][string]$Archive, [switch]$RequireAllEngines)

$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'standalone-databases.ps1')
if (-not $IsWindows) { throw 'The standalone smoke test requires Windows and SQL Server LocalDB.' }

$data = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'SqlDeployStudio'
if (Test-Path -LiteralPath $data) {
    throw 'Use a fresh Windows profile. This test will not touch an existing SQL Deploy Studio data folder.'
}

$localDb = (Get-Command SqlLocalDB.exe -ErrorAction SilentlyContinue).Source
if (-not $localDb) {
    $localDb = Get-ChildItem "$env:ProgramFiles\Microsoft SQL Server\*\Tools\Binn\SqlLocalDB.exe" |
        Sort-Object FullName -Descending | Select-Object -First 1 -ExpandProperty FullName
}
if (-not $localDb) { throw 'SQL Server LocalDB is not installed.' }

$instance = 'SqlDeploySmoke_' + [Guid]::NewGuid().ToString('N').Substring(0, 12)
$scratch = [IO.Directory]::CreateTempSubdirectory('sql-deploy-smoke-').FullName
$app = $null
$instanceCreated = $false
$servers = @()

function Start-Package {
    # Each launch gets a new ephemeral port and session. Never read a previous
    # process's redirected output while the new process is starting.
    $launch = [Guid]::NewGuid().ToString('N')
    $stdout = Join-Path $scratch "$launch.stdout"
    $stderr = Join-Path $scratch "$launch.stderr"
    $script:app = Start-Process -FilePath $exe -WorkingDirectory (Split-Path -Parent $exe) `
        -ArgumentList '--Standalone:Port=0', '--Standalone:OpenBrowser=false' `
        -RedirectStandardOutput $stdout -RedirectStandardError $stderr -PassThru
    $until = [DateTime]::UtcNow.AddSeconds(90)
    do {
        if ($app.HasExited) { throw "The standalone executable exited during startup (code $($app.ExitCode))." }
        if (-not (Test-Path -LiteralPath $stdout -PathType Leaf)) {
            Start-Sleep -Milliseconds 250
            continue
        }
        # A redirected file can be empty until the first write. ReadToEnd
        # always returns a string, even when we reach EOF immediately.
        $stream = [IO.File]::Open($stdout, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::ReadWrite)
        $reader = [IO.StreamReader]::new($stream)
        try { $log = $reader.ReadToEnd() } finally { $reader.Dispose() }
        if ([string]::IsNullOrEmpty($log)) {
            Start-Sleep -Milliseconds 250
            continue
        }
        # Keep the captures together and wait for the full 32-byte hex token.
        $link = [regex]::Match($log, '(?<origin>http://127\.0\.0\.1:[0-9]+)/#local-session=(?<token>[A-F0-9]{64})\b')
        if ($link.Success) {
            return @{
                Url = $link.Groups['origin'].Value
                Headers = @{ 'X-SqlDeploy-Local-Session' = $link.Groups['token'].Value }
            }
        }
        Start-Sleep -Milliseconds 250
    } while ([DateTime]::UtcNow -lt $until)
    throw 'The standalone executable did not start within 90 seconds.'
}

function Stop-Package {
    if ($script:app) {
        if (-not $app.HasExited) {
            Stop-Process -InputObject $app -Force
            $app.WaitForExit()
        }
        $app.Dispose()
        $script:app = $null
    }
}

try {
    Expand-Archive -LiteralPath $Archive -DestinationPath $scratch
    $exe = Join-Path $scratch 'SqlDeployStudio/SqlDeploy.Api.exe'
    if (-not (Test-Path -LiteralPath $exe)) { throw 'The package is missing SqlDeploy.Api.exe.' }

    & $localDb create $instance | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Could not create an isolated LocalDB instance.' }
    $instanceCreated = $true
    & $localDb start $instance | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Could not start the isolated LocalDB instance.' }

    $session = Start-Package
    $page = Invoke-WebRequest -Uri "$($session.Url)/" -TimeoutSec 15
    if ($page.StatusCode -ne 200 -or $page.Content -notmatch 'id="root"') {
        throw 'The packaged frontend did not load.'
    }

    $connections = @(@{
        Engine = 'sqlserver'; Label = 'SQL Server'; Database = 'master'
        ConnectionString = "Server=(localdb)\$instance;Database=master;Integrated Security=true;TrustServerCertificate=true"
    })
    $installed = @(
        @{ Engine = 'postgresql'; Label = 'PostgreSQL'; Start = 'Start-DisposablePostgreSql'
           Program = Find-ServerTool 'initdb' @($env:PGBIN, "$env:ProgramFiles\PostgreSQL\*\bin") }
        @{ Engine = 'mysql'; Label = 'MySQL'; Start = 'Start-DisposableMySql'
           Program = Find-ServerTool 'mysqld' @("$env:ProgramFiles\MySQL\MySQL Server *\bin", 'C:\tools\mysql\*\bin') }
    )
    foreach ($engine in $installed) {
        if (-not $engine.Program) {
            if ($RequireAllEngines) { throw "$($engine.Label) is not installed." }
            Write-Output "$($engine.Label) is not installed; its check is left out."
            continue
        }
        Write-Output "$($engine.Label): $((& $engine.Program --version) -join ' ')"
        $server = & $engine.Start (Split-Path -Parent $engine.Program) $scratch
        $servers += $server
        $connections += @{ Engine = $engine.Engine; Label = $engine.Label; Database = 'smoke'; ConnectionString = $server.ConnectionString }
    }

    foreach ($connection in $connections) {
        $discoveryBody = @{ connectionString = $connection.ConnectionString; engine = $connection.Engine } | ConvertTo-Json -Compress
        $discovery = Invoke-RestMethod -Uri "$($session.Url)/api/targets/discover-databases" -Method Post `
            -Headers $session.Headers -ContentType 'application/json' -Body $discoveryBody -TimeoutSec 30
        if ($discovery.engine -ne $connection.Label -or $discovery.currentDatabase -ne $connection.Database) {
            throw "Database discovery did not identify the isolated $($connection.Label) connection."
        }
        $body = @{
            name = "Standalone smoke $($connection.Label)"
            engine = $connection.Engine
            connectionString = $connection.ConnectionString
            tags = @()
        } | ConvertTo-Json -Compress
        $target = Invoke-RestMethod -Uri "$($session.Url)/api/targets" -Method Post `
            -Headers $session.Headers -ContentType 'application/json' -Body $body -TimeoutSec 20
        if (-not $target.id) { throw "The application did not create the disposable $($connection.Label) connection." }
        $connection.Id = $target.id
    }

    function Test-Connections($session) {
        foreach ($connection in $connections) {
            $result = Invoke-RestMethod -Uri "$($session.Url)/api/targets/$($connection.Id)/test" -Method Post `
                -Headers $session.Headers -TimeoutSec 20
            if (-not $result.succeeded -or $result.database -ne $connection.Database) { throw "$($connection.Label) connection check failed." }
        }
    }

    Test-Connections $session
    Stop-Package
    $session = Start-Package
    foreach ($connection in $connections) {
        $persisted = Invoke-RestMethod -Uri "$($session.Url)/api/targets/$($connection.Id)" `
            -Headers $session.Headers -TimeoutSec 15
        if ($persisted.name -ne "Standalone smoke $($connection.Label)") { throw "$($connection.Label) connection metadata did not survive restart." }
    }
    Test-Connections $session
    Write-Output "$([Environment]::OSVersion.VersionString), package $((Get-Item -LiteralPath $exe).VersionInfo.ProductVersion)"
    Write-Output "Windows standalone ZIP served the frontend, discovered and connected to $($connections.Label -join ', ') before and after restart."
}
finally {
    Stop-Package
    foreach ($server in $servers) { try { & $server.Stop } catch { Write-Warning "Could not stop a disposable server: $_" } }
    if ($instanceCreated) {
        & $localDb stop $instance -k | Out-Null
        & $localDb delete $instance | Out-Null
    }
    Remove-Item -LiteralPath $scratch -Recurse -Force
    # Leave app data alone; this test is designed for a disposable Windows profile.
}
