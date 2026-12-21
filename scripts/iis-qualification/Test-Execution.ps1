param([Parameter(Mandatory)][string]$PublishPath)
$ErrorActionPreference = 'Stop'

$os = Get-CimInstance Win32_OperatingSystem
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted' -or $os.ProductType -ne 3) {
    throw 'Run this harness only on the disposable Windows Server fixture.'
}

$root = Join-Path $env:RUNNER_TEMP 'iis-issue16'
$evidence = Join-Path $root 'evidence'
$publish = (Resolve-Path -LiteralPath $PublishPath).Path

$pool = 'SqlDeployQualification'
$site = 'SqlDeployQualification'
$baseUri = 'http://127.0.0.1:43916'
$poolAccount = "IIS AppPool\$pool"
$appcmd = Join-Path $env:SystemRoot 'System32/inetsrv/appcmd.exe'
$env:PATH = (Join-Path $env:ProgramFiles 'dotnet') + ';' + $env:PATH
$observers = [Collections.Generic.List[System.Data.SqlClient.SqlConnection]]::new()

function Assert-Case([bool]$Condition, [string]$Message) {
    if (-not $Condition) { throw $Message }
}

function New-Secret {
    'Qq1!' + [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(20))
}

function Invoke-Iis([string[]]$Arguments) {
    $result = & $appcmd @Arguments 2>&1
    if ($LASTEXITCODE -ne 0) { throw "IIS command failed ($($Arguments[0]) $($Arguments[1])): $($result -join ' ')" }
    $result
}

function Await([string]$Label, [int]$Seconds, [scriptblock]$Ready) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    do {
        if (& $Ready) { return }
        Start-Sleep -Milliseconds 150
    } while ($clock.Elapsed.TotalSeconds -lt $Seconds)
    throw "Deadline waiting for $Label."
}

function New-Client([Net.NetworkCredential]$Credential) {
    $handler = [Net.Http.HttpClientHandler]::new()
    $handler.UseProxy = $false
    $handler.AllowAutoRedirect = $false
    if ($Credential) { $handler.Credentials = $Credential }
    $client = [Net.Http.HttpClient]::new($handler)
    $client.Timeout = [TimeSpan]::FromSeconds(15)
    $client
}

function Request([string]$Method, [string]$Path, $Body = $null, [int]$Expected = 200, [switch]$Reviewer) {
    $client = if ($Reviewer) { $script:reviewerClient } else { $script:requesterClient }
    $request = [Net.Http.HttpRequestMessage]::new([Net.Http.HttpMethod]::new($Method), "$baseUri/api/$Path")
    try {
        if ($script:workspace) { $request.Headers.Add('X-SqlDeploy-Workspace', $script:workspace) }
        if ($null -ne $Body) {
            $request.Content = [Net.Http.StringContent]::new(($Body | ConvertTo-Json -Compress -Depth 10), [Text.Encoding]::UTF8, 'application/json')
        }
        $reply = $client.SendAsync($request).GetAwaiter().GetResult()
        try {
            if ([int]$reply.StatusCode -ne $Expected) {
                $route = $Path -replace '[a-fA-F0-9-]{36}','{id}'
                $server = $reply.Headers.Server.ToString()
                $title = [regex]::Match($reply.Content.ReadAsStringAsync().GetAwaiter().GetResult(), '<title>([\w .-]{1,90})</title>').Groups[1].Value
                throw "$Method $route returned $([int]$reply.StatusCode), expected $Expected. Server=$server. $title"
            }
            $content = $reply.Content.ReadAsStringAsync().GetAwaiter().GetResult()
            if ($content -and $reply.Content.Headers.ContentType?.MediaType -eq 'application/json') {
                $content | ConvertFrom-Json
            }
        } finally { $reply.Dispose() }
    } finally { $request.Dispose() }
}

function Reset-Clients {
    if ($script:requesterClient) { $script:requesterClient.Dispose() }
    if ($script:reviewerClient) { $script:reviewerClient.Dispose() }
    $script:requesterClient = New-Client $requesterCredentials
    $script:reviewerClient = New-Client $reviewerCredentials
}

function Open-Sql([string]$Endpoint, [string]$Database = 'master') {
    $connection = [System.Data.SqlClient.SqlConnection]::new(
        "Server=$Endpoint;Database=$Database;Integrated Security=true;Encrypt=true;TrustServerCertificate=true;Connect Timeout=8;Pooling=false"
    )
    try { $connection.Open(); $connection } catch { $connection.Dispose(); throw }
}

function Scalar($Connection, [string]$Sql) {
    $command = $Connection.CreateCommand()
    try {
        $command.CommandTimeout = 10
        $command.CommandText = $Sql
        $command.ExecuteScalar()
    } finally { $command.Dispose() }
}

function New-Target([string]$Label, [int]$Engine = 0, [switch]$Recovery) {
    if ($Label -notmatch '^[a-zA-Z0-9_]{1,60}$') { throw 'Unexpected fixture target label.' }
    $endpoint = $endpoints[$Engine]
    $master = Open-Sql $endpoint
    try { $null = Scalar $master "CREATE DATABASE [$Label]" } finally { $master.Dispose() }
    $observer = Open-Sql $endpoint $Label
    $observers.Add($observer)
    $null = Scalar $observer "CREATE USER [SqlDeployFixture] FOR LOGIN [SqlDeployFixture]; ALTER ROLE db_owner ADD MEMBER [SqlDeployFixture];"
    $connectionString = "Server=$endpoint;Database=$Label;User ID=SqlDeployFixture;Password=$sqlPassword;Encrypt=true;TrustServerCertificate=true"
    $target = Request POST 'targets' @{name=$Label;connectionString=$connectionString;tags=@();allowBackgroundUse=$true}
    if ($Recovery) {
        $null = Request PUT "workspace/profiles/$($target.id)" @{
            name='Review fixture';purpose='ReadWrite';connectionString=$connectionString
            isService=$false;allowBackgroundUse=$false;disabled=$false
        } -Reviewer
    }
    [pscustomobject]@{ Label=$Label; Id=$target.id; Observer=$observer; Engine=$Engine; Held=$false }
}

function New-Project([string]$Name) {
    $script:workspace = $null
    $user = Request GET 'auth/me'
    $approver = Request GET 'auth/me' -Reviewer
    Assert-Case ($user.userId -and $approver.userId -and $user.userId -ne $approver.userId -and -not $user.canApprove) 'Requester and reviewer sign-in did not resolve to distinct Windows roles.'
    $project = Request POST 'workspace/projects' @{
        name=$Name; initialAccess=@{kind='account';principal=$approver.name;role='Administrator'}
    }
    $script:workspace = $project.workspaceId
    Assert-Case ([bool](Request GET 'auth/me' -Reviewer).canApprove) 'The reviewer did not receive project approval permission.'
}

function Freeze-Release([string]$Name, [string[]]$Migrations) {
    $versions = @(for ($i=0; $i -lt $Migrations.Count; $i++) {
        $version = '{0:D4}' -f ($i+1)
        $null = Request POST 'migrations' @{fileName=$version+'_fixture.sql';content=$Migrations[$i]}
        $version
    })
    Request POST 'releases' @{name=$Name;versions=$versions}
}

function New-Run($Release, $Targets) {
    $targetIds = @($Targets | ForEach-Object Id)
    $plan = Request POST 'plans' @{releaseId=$Release.id;mode='Apply';targetIds=$targetIds}
    $run = Request POST 'deployments' @{releaseId=$Release.id;planId=$plan.id;mode='Apply';targetIds=$targetIds}
    $preview = Request GET "deployments/$($run.deploymentId)/preview" -Reviewer
    Assert-Case ($run.status -eq 'PendingApproval' -and $preview.releaseSha256 -eq $Release.sha256 -and
        $preview.planSha256 -eq $plan.sha256) 'The approval preview did not match the reviewed release and plan.'
    $run.deploymentId
}

function Approve-Run([string]$Id) {
    $approved = Request POST "deployments/$Id/approve" -Reviewer
    Assert-Case ($approved.status -eq 'Queued') 'The approved deployment did not enter the queue.'
}

function Wait-Run([string]$Id, [string]$Expected) {
    Await "deployment to reach $Expected" 180 {
        $state = (Request GET "deployments/$Id").status
        if ($state -ne $Expected -and $state -notin 'Running','Queued') { throw "Unexpected deployment status $state." }
        $state -eq $Expected
    }
}

function Assert-PlanBlocked($Release, $Targets) {
    $blocked = Request POST 'plans' @{releaseId=$Release.id;mode='Apply';targetIds=@($Targets | ForEach-Object Id)} 400
    Assert-Case ($blocked.message -match 'unresolved execution history') 'The target did not reject a fresh plan for unresolved history.'
}

function Hold-Gate($Target) {
    $result = Scalar $Target.Observer @"
DECLARE @result int;
EXEC @result = sys.sp_getapplock @Resource = N'SqlDeploy.Qualification.Gate',
    @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 0;
SELECT @result;
"@
    Assert-Case ($result -eq 0) 'Could not reserve the qualification gate.'
    $Target.Held = $true
}

function Open-Gate($Target) {
    if ($Target.Held) {
        $null = Scalar $Target.Observer "EXEC sys.sp_releaseapplock @Resource = N'SqlDeploy.Qualification.Gate', @LockOwner = 'Session'"
        $Target.Held = $false
    }
}

function At-Gate($Target) {
    (Scalar $Target.Observer "SELECT APPLOCK_TEST('public', N'SqlDeploy.Qualification.Started', 'Exclusive', 'Session')") -eq 0
}

function Read-Worker {
    $id = Invoke-Iis @('list','wp',"/apppool.name:$pool",'/text:WP.NAME')
    Assert-Case (@($id).Count -eq 1 -and $id -match '^\d+$') 'Expected exactly one worker in the fixture pool.'
    $process = Get-CimInstance Win32_Process -Filter "ProcessId=$id"
    Assert-Case ($process.Name -eq 'w3wp.exe') 'The fixture is not hosted inside full IIS.'
    $sid = (Invoke-CimMethod -InputObject $process -MethodName GetOwnerSid).Sid
    Assert-Case ($sid -eq $poolSid) 'The IIS worker is not running under its ApplicationPoolIdentity SID.'
    Assert-Case ('aspnetcorev2_inprocess.dll' -in @(Get-Process -Id ([int]$id) -Module | ForEach-Object ModuleName)) 'The IIS process is not hosting ASP.NET Core in process.'
    [int]$id
}

function Write-Evidence([string]$Name, $Result) {
    $Result | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $evidence "$Name.json") -Encoding utf8
    Write-Output "Recorded $Name."
}

. (Join-Path $PSScriptRoot 'Test-Cases.ps1')
. (Join-Path $PSScriptRoot 'Test-Fleet.ps1')

$requesterName = 'QualRequester'
$reviewerName = 'QualReviewer'
$approverGroup = 'QualApprovers'
$requesterPassword = New-Secret
$reviewerPassword = New-Secret
$sqlPassword = New-Secret
$appKey = [Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))
foreach ($secret in $requesterPassword,$reviewerPassword,$sqlPassword,$appKey) { Write-Output "::add-mask::$secret" }
$requesterCredentials = [Net.NetworkCredential]::new($requesterName,$requesterPassword,$env:COMPUTERNAME)
$reviewerCredentials = [Net.NetworkCredential]::new($reviewerName,$reviewerPassword,$env:COMPUTERNAME)
$script:requesterClient = $null
$script:reviewerClient = $null
$script:workspace = $null

try {
    $requester = New-LocalUser -Name $requesterName -Password (ConvertTo-SecureString $requesterPassword -AsPlainText -Force)
    $reviewer = New-LocalUser -Name $reviewerName -Password (ConvertTo-SecureString $reviewerPassword -AsPlainText -Force)
    $localUsers = Get-LocalGroup -SID 'S-1-5-32-545'
    foreach ($principal in $requester,$reviewer) {
        if ($principal.SID.Value -notin @(Get-LocalGroupMember -Group $localUsers | ForEach-Object { $_.SID.Value })) {
            Add-LocalGroupMember -Group $localUsers -Member $principal
        }
    }
    $null = New-LocalGroup -Name $approverGroup
    Add-LocalGroupMember -Group $approverGroup -Member "$env:COMPUTERNAME\$reviewerName"
    $approverSid = (Get-LocalGroup -Name $approverGroup).SID.Value

    Assert-Case ($site -notin @(Invoke-Iis @('list','site','/text:name'))) 'The fixture site already exists.'
    foreach ($section in 'anonymousAuthentication','windowsAuthentication') {
        $null = Invoke-Iis @('unlock','config',"/section:system.webServer/security/authentication/$section")
    }
    $null = Invoke-Iis @('add','apppool',"/name:$pool",'/managedRuntimeVersion:','/processModel.identityType:ApplicationPoolIdentity','/processModel.maxProcesses:1')
    $null = Invoke-Iis @('add','site',"/name:$site",'/bindings:http/127.0.0.1:43916:',"/physicalPath:$publish")
    $null = Invoke-Iis @('set','app',"$site/","/applicationPool:$pool")
    $poolSid = ([Security.Principal.NTAccount]$poolAccount).Translate([Security.Principal.SecurityIdentifier]).Value
    & icacls.exe $publish /grant ('*{0}:(OI)(CI)(RX)' -f $poolSid) | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Could not grant the pool read access to the release.' }
    foreach ($directory in 'data','logs','Migrations','WorkspaceMigrations','ManagedBackups') {
        $path = (New-Item -ItemType Directory -Path (Join-Path $publish $directory) -Force).FullName
        & icacls.exe $path /grant ('*{0}:(OI)(CI)(M)' -f $poolSid) | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "Could not grant the pool access to $directory." }
    }
    $metadata = Join-Path $publish 'data/app.db'
    $settings = @{
        SQLDEPLOY_ENCRYPTION_KEY=$appKey; ASPNETCORE_ENVIRONMENT='Production'
        Authorization__RequiredGroup='S-1-5-11'; Authorization__AdministratorGroup=$approverSid; Authorization__ApproverGroup=$approverSid
        ConnectionStrings__AppDb="Data Source=$metadata"
        Deployment__WorkerLeaseSeconds='30'; Deployment__MaxConcurrentDeployments='2'
        Deployment__MaxConcurrentTargets='4'; Deployment__MaxConcurrentTargetsPerServer='2'
        Deployment__MaxOutputRowsPerStep='20'; Deployment__MaxOutputCharactersPerStep='2048'; Deployment__MaxSqlLogEntries='100'
    }
    $managerPath = Join-Path $env:SystemRoot 'System32/inetsrv/Microsoft.Web.Administration.dll'
    Add-Type -Path $managerPath
    $manager = [Microsoft.Web.Administration.ServerManager]::new()
    try {
        $variables = $manager.ApplicationPools[$pool].GetCollection('environmentVariables')
        foreach ($setting in $settings.GetEnumerator()) {
            $variable = $variables.CreateElement('add')
            $variable['name'] = $setting.Key
            $variable['value'] = $setting.Value
            $variables.Add($variable)
        }
        $manager.CommitChanges()
    } finally { $manager.Dispose() }

    Reset-Clients
    try {
        Await 'Windows-authenticated IIS application' 90 {
            try { $null = Request GET 'auth/me'; $true } catch { $false }
        }
    } catch {
        $null = Request GET 'auth/me'
        throw
    }
    $null = Read-Worker
    $requesterIdentity = Request GET 'auth/me'
    $reviewerIdentity = Request GET 'auth/me' -Reviewer
    Assert-Case ($requesterIdentity.userId -and $reviewerIdentity.userId -and
        $requesterIdentity.userId -ne $reviewerIdentity.userId -and
        -not $requesterIdentity.canApprove -and $reviewerIdentity.canApprove) 'IIS did not authenticate the two distinct fixture roles.'
    $anonymous = New-Client $null
    try {
        $response = $anonymous.GetAsync("$baseUri/api/auth/me").GetAwaiter().GetResult()
        try { Assert-Case ([int]$response.StatusCode -eq 401) 'Anonymous sign-in was not denied by IIS.' }
        finally { $response.Dispose() }
    } finally { $anonymous.Dispose() }
    Write-Evidence 'host' ([ordered]@{
        result='PASS'; commit=$env:GITHUB_SHA; operatingSystem=$os.Caption
        osBuild=$os.BuildNumber; iis='w3wp in-process'; appPoolIdentity='ApplicationPoolIdentity'
        workerOwnerSidVerified=$true; anonymousStatus=401; distinctWindowsRoles=$true
    })

    & (Join-Path $PSScriptRoot 'Initialize-Fixture.ps1') -Phase Sql
    $fixture = Get-Content -LiteralPath (Join-Path $evidence 'fixture.json') -Raw | ConvertFrom-Json
    $endpoints = @($fixture.sqlInstances | ForEach-Object { "tcp:127.0.0.1,$($_.port)" })
    Assert-Case ($endpoints.Count -eq 2 -and $endpoints[0] -ne $endpoints[1] -and
        @($fixture.sqlInstances | Where-Object transport -eq 'TCP').Count -eq 2) 'The fixture requires two distinct TCP instances.'
    foreach ($endpoint in $endpoints) {
        $master = Open-Sql $endpoint
        try {
            Assert-Case ((Scalar $master "SELECT CONVERT(varchar(8), CONNECTIONPROPERTY('net_transport'))") -eq 'TCP') 'A fixture connection was not TCP.'
            $null = Scalar $master "CREATE LOGIN [SqlDeployFixture] WITH PASSWORD = '$sqlPassword', CHECK_POLICY=ON;"
        } finally { $master.Dispose() }
    }

    Test-Controls 'Resume'
    Test-Controls 'Between'
    Test-Controls 'MidCommand'
    Test-Recovery 'BeforeCommit'
    Test-Recovery 'AfterCommit'
    Test-Fleet
    Write-Evidence 'summary' ([ordered]@{ result='PASS'; commit=$env:GITHUB_SHA; cases=6 })
} finally {
    foreach ($observer in $observers) { $observer.Dispose() }
    if ($script:requesterClient) { $script:requesterClient.Dispose() }
    if ($script:reviewerClient) { $script:reviewerClient.Dispose() }
    & $appcmd stop site "/site.name:$site" 2>$null | Out-Null
    & $appcmd stop apppool "/apppool.name:$pool" 2>$null | Out-Null
}
