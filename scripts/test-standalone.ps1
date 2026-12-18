param([Parameter(Mandatory)][string]$Archive)

$ErrorActionPreference = 'Stop'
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
    $connectionString = "Server=(localdb)\$instance;Database=master;Integrated Security=true;TrustServerCertificate=true"
    $discoveryBody = @{ connectionString = $connectionString } | ConvertTo-Json -Compress
    $discovery = Invoke-RestMethod -Uri "$($session.Url)/api/targets/discover-databases" -Method Post `
        -Headers $session.Headers -ContentType 'application/json' -Body $discoveryBody -TimeoutSec 30
    if ($discovery.engine -ne 'SQL Server' -or $discovery.currentDatabase -ne 'master') {
        throw 'Database discovery did not identify the isolated LocalDB connection.'
    }
    $body = @{
        name = 'Standalone smoke target'
        connectionString = $connectionString
        tags = @()
    } | ConvertTo-Json -Compress
    $target = Invoke-RestMethod -Uri "$($session.Url)/api/targets" -Method Post `
        -Headers $session.Headers -ContentType 'application/json' -Body $body -TimeoutSec 20
    if (-not $target.id) { throw 'The application did not create the disposable connection.' }

    function Test-LocalConnection($session, $targetId) {
        $result = Invoke-RestMethod -Uri "$($session.Url)/api/targets/$targetId/test" -Method Post `
            -Headers $session.Headers -TimeoutSec 20
        if (-not $result.succeeded -or $result.database -ne 'master') { throw 'LocalDB connection check failed.' }
    }

    Test-LocalConnection $session $target.id
    Stop-Package
    $session = Start-Package
    $persisted = Invoke-RestMethod -Uri "$($session.Url)/api/targets/$($target.id)" `
        -Headers $session.Headers -TimeoutSec 15
    if ($persisted.name -ne 'Standalone smoke target') { throw 'Connection metadata did not survive restart.' }
    Test-LocalConnection $session $target.id
    Write-Output 'Windows standalone ZIP served the frontend, discovered isolated LocalDB, and connected before and after restart.'
}
finally {
    Stop-Package
    if ($instanceCreated) {
        & $localDb stop $instance -k | Out-Null
        & $localDb delete $instance | Out-Null
    }
    Remove-Item -LiteralPath $scratch -Recurse -Force
    # Leave app data alone; this test is designed for a disposable Windows profile.
}
