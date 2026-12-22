# Disposable PostgreSQL and MySQL servers for test-standalone.ps1. Each gets its own
# data folder, loopback port and random password, and accepts encrypted connections.
# An installed service and its data are never used.

function Find-ServerTool([string]$Name, [string[]]$Folders) {
    if ($IsWindows) { $Name += '.exe' }
    $Folders | Where-Object { $_ } | ForEach-Object { Join-Path $_ $Name } | Get-Item -ErrorAction SilentlyContinue |
        Sort-Object { [regex]::Match($_.FullName, '\d+(\.\d+)?').Value -as [double] } -Descending |
        Select-Object -First 1 -ExpandProperty FullName
}

function New-ServerSecret { [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(16)) }

function Get-FreePort {
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $listener.Start()
    try { $listener.LocalEndpoint.Port } finally { $listener.Stop() }
}

function Start-ServerTool([string]$File, [string[]]$Arguments, [hashtable]$Environment = @{}) {
    $start = [Diagnostics.ProcessStartInfo]::new($File)
    $start.UseShellExecute = $false
    foreach ($argument in $Arguments) { $start.ArgumentList.Add($argument) }
    foreach ($name in $Environment.Keys) { $start.Environment[$name] = $Environment[$name] }
    [Diagnostics.Process]::Start($start)
}

# Waits for this process only. Start-Process -Wait would also wait for the server it leaves running.
function Invoke-ServerTool([string]$File, [string[]]$Arguments, [hashtable]$Environment = @{}) {
    $process = Start-ServerTool $File $Arguments $Environment
    try {
        if (-not $process.WaitForExit(120000)) { $process.Kill($true); throw "$(Split-Path -Leaf $File) did not finish." }
        if ($process.ExitCode -ne 0) { throw "$(Split-Path -Leaf $File) failed (exit code $($process.ExitCode))." }
    }
    finally { $process.Dispose() }
}

# Windows releases the files of a stopped server a moment after its processes end.
function Remove-ServerFolder([string]$Path) {
    $until = [DateTime]::UtcNow.AddSeconds(30)
    while ($true) {
        try { Remove-Item -LiteralPath $Path -Recurse -Force -ErrorAction Stop; return }
        catch { if ([DateTime]::UtcNow -gt $until) { throw }; Start-Sleep -Milliseconds 500 }
    }
}

function Start-DisposablePostgreSql([string]$Bin, [string]$Root) {
    $data = Join-Path $Root 'postgresql'
    $port = Get-FreePort
    $secret = New-ServerSecret
    $secretFile = Join-Path $Root 'postgresql.secret'
    [IO.File]::WriteAllText($secretFile, $secret)
    Invoke-ServerTool (Join-Path $Bin 'initdb') @('-D', $data, '-U', 'smoke', '-A', 'scram-sha-256', "--pwfile=$secretFile", '-E', 'UTF8', '--locale=C')

    $key = [Security.Cryptography.RSA]::Create(2048)
    $request = [Security.Cryptography.X509Certificates.CertificateRequest]::new('CN=localhost', $key, 'SHA256', [Security.Cryptography.RSASignaturePadding]::Pkcs1)
    $certificate = $request.CreateSelfSigned([DateTimeOffset]::UtcNow.AddDays(-1), [DateTimeOffset]::UtcNow.AddDays(1))
    [IO.File]::WriteAllText((Join-Path $data 'server.crt'), $certificate.ExportCertificatePem())
    [IO.File]::WriteAllText((Join-Path $data 'server.key'), $key.ExportPkcs8PrivateKeyPem())
    if (-not $IsWindows) { [IO.File]::SetUnixFileMode((Join-Path $data 'server.key'), 'UserRead,UserWrite') }
    Add-Content -LiteralPath (Join-Path $data 'postgresql.conf') -Value "listen_addresses = '127.0.0.1'", "port = $port", 'ssl = on', "unix_socket_directories = ''"

    $control = Join-Path $Bin 'pg_ctl'
    Invoke-ServerTool $control @('-D', $data, '-l', (Join-Path $Root 'postgresql.log'), '-w', '-t', '90', 'start')
    $main = Get-Process -Id ([int](Get-Content -LiteralPath (Join-Path $data 'postmaster.pid') -TotalCount 1))
    $server = @{ Stop = {
        Invoke-ServerTool $control @('-D', $data, '-m', 'immediate', '-w', 'stop')
        # pg_ctl returns when the PID file is gone, shortly before the process ends.
        if (-not $main.WaitForExit(30000)) { throw 'PostgreSQL did not stop within 30 seconds.' }
    }.GetNewClosure() }
    try { Invoke-ServerTool (Join-Path $Bin 'createdb') @('-h', '127.0.0.1', '-p', "$port", '-U', 'smoke', 'smoke') @{ PGPASSWORD = $secret } }
    catch { & $server.Stop; throw }
    $server.ConnectionString = "Host=127.0.0.1;Port=$port;Database=smoke;Username=smoke;Password=$secret;SSL Mode=Require"
    $server
}

function Start-DisposableMySql([string]$Bin, [string]$Root) {
    $data = Join-Path $Root 'mysql'
    $port = Get-FreePort
    $secret = New-ServerSecret
    $setup = Join-Path $Root 'mysql.sql'
    [IO.File]::WriteAllText($setup, "CREATE DATABASE smoke;`nCREATE USER 'smoke'@'%' IDENTIFIED BY '$secret';`nGRANT ALL ON smoke.* TO 'smoke'@'%';`nALTER USER 'root'@'localhost' IDENTIFIED BY '$secret';`n")
    $mysqld = Join-Path $Bin 'mysqld'
    Invoke-ServerTool $mysqld @('--no-defaults', '--initialize-insecure', "--datadir=$data")
    $arguments = @('--no-defaults', "--datadir=$data", "--port=$port", '--bind-address=127.0.0.1', '--mysqlx=OFF', "--init-file=$setup", "--log-error=$(Join-Path $Root 'mysql.log')")
    if (-not $IsWindows) { $arguments += "--socket=$(Join-Path $Root 'mysql.sock')" }
    $process = Start-ServerTool $mysqld $arguments
    $server = @{ Stop = { if (-not $process.HasExited) { $process.Kill($true); $process.WaitForExit() } $process.Dispose() }.GetNewClosure() }
    try {
        # The server opens its port only after it has run the setup file.
        $until = [DateTime]::UtcNow.AddSeconds(90)
        while ($true) {
            if ($process.HasExited) { throw "mysqld exited during startup (code $($process.ExitCode))." }
            $probe = [Net.Sockets.TcpClient]::new()
            try { $probe.Connect('127.0.0.1', $port); break }
            catch { if ([DateTime]::UtcNow -gt $until) { throw 'mysqld did not start within 90 seconds.' }; Start-Sleep -Milliseconds 250 }
            finally { $probe.Dispose() }
        }
    }
    catch { & $server.Stop; throw }
    $server.ConnectionString = "Server=127.0.0.1;Port=$port;Database=smoke;User ID=smoke;Password=$secret;SSL Mode=Required"
    $server
}
