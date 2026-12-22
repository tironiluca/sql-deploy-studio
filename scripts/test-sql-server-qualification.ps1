[CmdletBinding(DefaultParameterSetName='External')]
param(
    [Parameter(Mandatory, ParameterSetName='LocalDb')][switch]$UseLocalDb,
    [Parameter(Mandatory, ParameterSetName='External')][switch]$ConfirmDisposableTarget,
    [string]$SqlPackagePath,
    [string]$ResultsDirectory = (Join-Path $PSScriptRoot '../artifacts/sql-server-qualification')
)
$ErrorActionPreference = 'Stop'
if ($PSCmdlet.ParameterSetName -eq 'External' -and (-not $ConfirmDisposableTarget -or [string]::IsNullOrWhiteSpace($env:SQLDEPLOY_TEST_SQL_CONNECTION))) {
    throw 'Set SQLDEPLOY_TEST_SQL_CONNECTION for an authorized disposable test server and explicitly confirm it. Never use production.'
}
if ($UseLocalDb -and -not $IsWindows) { throw 'LocalDB is only available on Windows.' }

$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$run = New-Item -ItemType Directory -Path (Join-Path $ResultsDirectory ([Guid]::NewGuid().ToString('N'))) -Force
$trx = Join-Path $run.FullName 'qualification.trx'
$instance = 'SqlDeployP1_' + [Guid]::NewGuid().ToString('N').Substring(0,12)
$previousConnection = $env:SQLDEPLOY_TEST_SQL_CONNECTION
$previousReportDirectory = $env:SQLDEPLOY_QUALIFICATION_REPORT_DIRECTORY
$previousSqlPackage = $env:SQLDEPLOY_TEST_SQLPACKAGE
$created = $false
$locationPushed = $false
try {
    if ($UseLocalDb) {
        $localDb = (Get-Command SqlLocalDB.exe -ErrorAction SilentlyContinue).Source
        if (-not $localDb) {
            $localDb = Get-ChildItem "$env:ProgramFiles\Microsoft SQL Server\*\Tools\Binn\SqlLocalDB.exe" -ErrorAction SilentlyContinue |
                Sort-Object FullName -Descending | Select-Object -First 1 -ExpandProperty FullName
        }
        if (-not $localDb) { throw 'SQL Server LocalDB is not installed.' }
        & $localDb create $instance | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'Could not create an isolated LocalDB instance.' }
        $created = $true
        & $localDb start $instance | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'Could not start the isolated LocalDB instance.' }
        # The certificate exception applies only to the per-run local named pipe.
        $env:SQLDEPLOY_TEST_SQL_CONNECTION = "Server=(localdb)\$instance;Database=master;Integrated Security=true;TrustServerCertificate=true"
    }

    $env:SQLDEPLOY_QUALIFICATION_REPORT_DIRECTORY = $run.FullName
    if ($SqlPackagePath) {
        $env:SQLDEPLOY_TEST_SQLPACKAGE = (Resolve-Path -LiteralPath $SqlPackagePath).Path
        if (-not (Test-Path -LiteralPath $env:SQLDEPLOY_TEST_SQLPACKAGE -PathType Leaf)) { throw 'SqlPackage path is not a trusted executable file.' }
    }
    # The trait excludes ordinary mocked tests. Select the P1 SQL Server cases;
    # all other opt-in cases can also be run separately with Qualification=SqlServer.
    $classes = @('SqlServerP1QualificationTests','QueryParameterTests','QueryAssetSqlTests','ExecutionControlsTests','MigrationIntegritySqlTests','DeploymentStepSqlTests','FleetSqlIntegrationTests','SchemaPollingTests','WorkClaimTests','QueryCancellationTests','ReviewedPipelineSqlTests','MigrationRollbackSqlTests')
    $filter = 'Qualification=SqlServer&(' + (($classes | ForEach-Object { "FullyQualifiedName~.$($_)." }) -join '|') + ')'
    if ($SqlPackagePath) { $filter = "($filter)|Qualification=SqlPackage" }
    Push-Location $repo
    $locationPushed = $true
    & dotnet test tests/SqlDeploy.Api.Tests -c Release --filter $filter --results-directory $run.FullName --logger 'trx;LogFileName=qualification.trx'
    $testExit = $LASTEXITCODE

    if (-not (Test-Path -LiteralPath $trx -PathType Leaf)) { throw 'Qualification produced no TRX. No real-engine evidence was collected.' }
    [xml]$result = Get-Content -LiteralPath $trx -Raw
    $counters = $result.SelectSingleNode('//*[local-name()="ResultSummary"]/*[local-name()="Counters"]')
    if (-not $counters) { throw 'Qualification result has no counters.' }

    $total = [int]$counters.total
    $passed = [int]$counters.passed
    $executed = [int]$counters.executed
    $failed = [int]$counters.failed
    $notExecuted = [int]$counters.notExecuted
    # Guard against a mistyped filter, lost fixture or a skip being mistaken for success.
    # This floor is intentionally conservative; all actual discovered results must pass.
    $qualified = $testExit -eq 0 -and $total -ge 25 -and $executed -eq $total -and $passed -eq $total -and $failed -eq 0 -and $notExecuted -eq 0
    $engineFile = Join-Path $run.FullName 'engine.json'
    $exportersFile = Join-Path $run.FullName 'exporters.json'
    $engine = $null
    if (Test-Path -LiteralPath $engineFile -PathType Leaf) { $engine = Get-Content -LiteralPath $engineFile -Raw | ConvertFrom-Json }
    if (-not $engine -or $engine.productVersion -notmatch '^\d+(\.\d+){1,3}$' -or [int]$engine.engineEdition -lt 1) { $qualified = $false }
    if ($SqlPackagePath -and -not (Test-Path -LiteralPath $exportersFile -PathType Leaf)) { $qualified = $false }
    $commit = (& git rev-parse HEAD).Trim()
    $summary = [ordered]@{
        format = 'sql-deploy-p1-sql-server-qualification-v1'
        commit = $commit
        fixture = $(if ($UseLocalDb) { 'isolated-localdb' } else { 'operator-designated-disposable-sql-server' })
        testScope = 'P1 SQL Server integration cases (not intended-host qualification)'
        engine = $engine
        exporterComparisonRequested = [bool]$SqlPackagePath
        collectedAtUtc = [DateTime]::UtcNow.ToString('O')
        total = $total
        executed = $executed
        passed = $passed
        failed = $failed
        notExecuted = $notExecuted
        result = $(if ($qualified) { 'pass' } else { 'incomplete-or-failed' })
    }
    # Publish only this summary. The raw local TRX may contain SQL/test details;
    # do not upload it from a privately configured environment.
    $summary | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $run.FullName 'summary.json') -Encoding utf8
    $summary | ConvertTo-Json
    if (-not $qualified) { throw 'P1 qualification failed, was skipped, or did not run the expected suite.' }
}
finally {
    if ($locationPushed) { Pop-Location }
    $env:SQLDEPLOY_TEST_SQL_CONNECTION = $previousConnection
    $env:SQLDEPLOY_QUALIFICATION_REPORT_DIRECTORY = $previousReportDirectory
    $env:SQLDEPLOY_TEST_SQLPACKAGE = $previousSqlPackage
    if ($created) {
        & $localDb stop $instance -k | Out-Null
        & $localDb delete $instance | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'Failed to delete the isolated LocalDB instance; inspect the disposable test host.' }
    }
}
