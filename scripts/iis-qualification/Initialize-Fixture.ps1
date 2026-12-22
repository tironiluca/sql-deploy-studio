param([Parameter(Mandatory)][ValidateSet('IIS','Sql')][string]$Phase)
$ErrorActionPreference = 'Stop'
$os = Get-CimInstance Win32_OperatingSystem
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $os.ProductType -ne 3) {
    throw 'Use this installer only on a disposable GitHub-hosted Windows Server runner.'
}

$root = Join-Path $env:RUNNER_TEMP 'iis-issue16'
$null = New-Item -ItemType Directory -Path (Join-Path $root 'evidence') -Force
$ProgressPreference = 'SilentlyContinue'

function Download-MicrosoftInstaller([string]$Uri, [string]$Name) {
    $path = Join-Path $root $Name
    Invoke-WebRequest -Uri $Uri -OutFile $path -TimeoutSec 300
    $signature = Get-AuthenticodeSignature -LiteralPath $path
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch 'Microsoft Corporation') {
        throw "Could not verify the Microsoft signature for $Name."
    }
    $path
}

function Invoke-Installer([string]$Path, [string[]]$Arguments) {
    $process = Start-Process -FilePath $Path -ArgumentList $Arguments -WindowStyle Hidden -Wait -PassThru
    if ($process.ExitCode -notin 0,3010) { throw "Installer $(Split-Path -Leaf $Path) exited with $($process.ExitCode)." }
}

if ($Phase -eq 'IIS') {
    & powershell.exe -NoProfile -NonInteractive -Command '$ErrorActionPreference = "Stop"; $result = Install-WindowsFeature Web-Server,Web-Windows-Auth -IncludeManagementTools; if (-not $result.Success) { exit 1 }'
    if ($LASTEXITCODE -ne 0) { throw 'IIS and Windows Authentication could not be installed.' }
    $bundle = Download-MicrosoftInstaller 'https://builds.dotnet.microsoft.com/dotnet/aspnetcore/Runtime/10.0.16/dotnet-hosting-10.0.16-win.exe' 'dotnet-hosting.exe'
    Invoke-Installer $bundle @('/install','/quiet','/norestart','OPT_NO_X86=1')
    Stop-Service WAS -Force
    Start-Service W3SVC
    $appcmd = Join-Path $env:SystemRoot 'System32/inetsrv/appcmd.exe'
    $ancm = & $appcmd list config /section:system.webServer/globalModules | Select-String 'name="AspNetCoreModuleV2"'
    if ($LASTEXITCODE -ne 0 -or -not $ancm) { throw 'The ASP.NET Core module was not registered in full IIS.' }
    Write-Output 'Installed full IIS with Windows Authentication and the ASP.NET Core module.'
    return
}

$sqlMedia = Download-MicrosoftInstaller 'https://download.microsoft.com/download/3/8/d/38de7036-2433-4207-8eae-06e247e17b25/SQLEXPR_x64_ENU.exe' 'sql2022-express.exe'
$setup = Join-Path $root 'sql-setup'
Invoke-Installer $sqlMedia @('/q', ('/x:"{0}"' -f $setup))

$sysadmin = [Security.Principal.WindowsIdentity]::GetCurrent().Name
$sqlInstances = @(
    @{ Name = 'SQLQUALA'; Port = 49436 }
    @{ Name = 'SQLQUALB'; Port = 49437 }
)
$evidence = foreach ($instance in $sqlInstances) {
    $name = $instance.Name
    Write-Host "Installing fixture instance $name."
    Invoke-Installer (Join-Path $setup 'setup.exe') @(
        '/Q', '/ACTION=Install', '/FEATURES=SQLEngine', "/INSTANCENAME=$name",
        ('/SQLSYSADMINACCOUNTS="{0}"' -f $sysadmin), '/SQLSVCSTARTUPTYPE=Automatic',
        '/TCPENABLED=1', '/NPENABLED=0', '/UPDATEENABLED=0', '/IACCEPTSQLSERVERLICENSETERMS'
    )
    $service = 'MSSQL$' + $name
    Stop-Service -Name $service
    $registry = "HKLM:/SOFTWARE/Microsoft/Microsoft SQL Server/MSSQL16.$name/MSSQLServer"
    $tcp = Join-Path $registry 'SuperSocketNetLib/Tcp'
    Set-ItemProperty -LiteralPath $tcp -Name ListenOnAllIPs -Value 0
    $hasLoopback = $false
    foreach ($ip in Get-ChildItem -LiteralPath $tcp | Where-Object PSChildName -Match '^IP\d+$') {
        $address = (Get-ItemProperty -LiteralPath $ip.PSPath -Name IpAddress).IpAddress
        $enabled = $address -eq '127.0.0.1'
        Set-ItemProperty -LiteralPath $ip.PSPath -Name Enabled -Value ([int]$enabled)
        if ($enabled) {
            $hasLoopback = $true
            Set-ItemProperty -LiteralPath $ip.PSPath -Name TcpDynamicPorts -Value ''
            Set-ItemProperty -LiteralPath $ip.PSPath -Name TcpPort -Value ([string]$instance.Port)
        }
    }
    if (-not $hasLoopback) { throw "SQL Server $name has no loopback interface configuration." }
    # The runner keeps Windows sysadmin access and uses a separate fixture login for the app.
    Set-ItemProperty -LiteralPath $registry -Name LoginMode -Value 2
    Start-Service -Name $service
    $endpoint = "tcp:127.0.0.1,$($instance.Port)"
    $engine = & sqlcmd -S $endpoint -E -C -l 30 -b -W -h -1 -s '|' -Q "SET NOCOUNT ON; SELECT CONVERT(varchar(32), SERVERPROPERTY('ProductVersion')), CONVERT(varchar(32), CONNECTIONPROPERTY('net_transport'));"
    if ($LASTEXITCODE -ne 0 -or ($engine -join '') -notmatch '^(\d+\.\d+\.\d+\.\d+)\|TCP\s*$') {
        throw "Could not validate TCP for $name."
    }
    [pscustomobject]@{ label = $name; productVersion = $Matches[1]; transport = 'TCP'; port = $instance.Port }
}
[ordered]@{
    operatingSystem = $os.Caption
    osBuild = $os.BuildNumber
    iis = 'Full IIS with ASP.NET Core Module V2'
    sqlInstances = @($evidence)
} | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $root 'evidence/fixture.json') -Encoding utf8
