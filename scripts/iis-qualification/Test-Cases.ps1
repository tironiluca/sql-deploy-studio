function Read-ControlTarget($Target, [string]$Id) {
    $deployment = ([Guid]$Id).ToString()
    [pscustomobject]@{
        firstTable = Scalar $Target.Observer "SELECT COUNT(*) FROM sys.tables WHERE name='QualificationFirst'"
        secondTable = Scalar $Target.Observer "SELECT COUNT(*) FROM sys.tables WHERE name='QualificationSecond'"
        history = Scalar $Target.Observer 'SELECT COUNT(*) FROM dbo.__schema_migrations'
        committed = Scalar $Target.Observer "SELECT COUNT(*) FROM dbo.__schema_migration_steps WHERE operation_id='$deployment' AND state='Committed'"
        running = Scalar $Target.Observer "SELECT COUNT(*) FROM dbo.__schema_migration_steps WHERE operation_id='$deployment' AND state='Running'"
    }
}

function Assert-ControlTarget($Result, [int]$First, [int]$Second, [int]$Running) {
    Assert-Case ($Result.firstTable -eq $First -and $Result.secondTable -eq $Second -and
        $Result.history -eq $First+$Second -and $Result.committed -eq $First+$Second -and
        $Result.running -eq $Running) 'Target effects, history, and receipts differed from the control expectation.'
}

function Test-Controls([ValidateSet('Resume','Between','MidCommand')][string]$Case) {
    New-Project "Control $Case"
    $targets = @(
        (New-Target ('Control'+$Case+'_A') 0)
        (New-Target ('Control'+$Case+'_B') 1)
    )
    foreach ($target in $targets) { Hold-Gate $target }
    $first = @"
IF CONNECTIONPROPERTY('net_transport') <> 'TCP' THROW 51000, 'Expected TCP.', 1;
CREATE TABLE dbo.QualificationFirst (Id int NOT NULL);
DECLARE @result int;
EXEC @result = sys.sp_getapplock @Resource=N'SqlDeploy.Qualification.Started',
    @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=0;
IF @result < 0 THROW 51001, 'Could not signal checkpoint.', 1;
EXEC @result = sys.sp_getapplock @Resource=N'SqlDeploy.Qualification.Gate',
    @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=90000;
IF @result < 0 THROW 51002, 'Qualification gate did not open.', 1;
"@
    $release = Freeze-Release "Control $Case" @($first,'CREATE TABLE dbo.QualificationSecond (Id int NOT NULL);')
    $id = New-Run $release $targets
    # Native Windows approval must reject the requester, even as project administrator.
    $null = Request POST "deployments/$id/approve" $null 403
    Approve-Run $id
    Await 'both target checkpoints' 30 { @($targets | Where-Object { At-Gate $_ }).Count -eq 2 }

    $pausedMs = $null
    if ($Case -ne 'MidCommand') {
        $pause = Request POST "deployments/$id/pause"
        Assert-Case ([bool]$pause.pauseRequestedAtUtc) 'The pause was not saved.'
        $clock = [Diagnostics.Stopwatch]::StartNew()
        foreach ($target in $targets) { Open-Gate $target }
        Await 'both migration boundaries to report Paused' 30 {
            @((Request GET "deployments/$id").targets | Where-Object status -eq 'Paused').Count -eq 2
        }
        $pausedMs = $clock.ElapsedMilliseconds
        foreach ($target in $targets) { Assert-ControlTarget (Read-ControlTarget $target $id) 1 0 0 }
    }

    $clock = [Diagnostics.Stopwatch]::StartNew()
    if ($Case -eq 'Resume') {
        $null = Request POST "deployments/$id/resume"
        $status = 'Succeeded'
        $expected = @(1,1,0)
        $stepState = 'Committed'
    } else {
        $null = Request POST "deployments/$id/cancel" @{reason='Disposable qualification'} 202
        if ($Case -eq 'Between') {
            $status = 'PartiallyApplied'
            $expected = @(1,0,0)
            $stepState = 'Committed'
        } else {
            $status = 'NeedsReconciliation'
            $expected = @(0,0,1)
            $stepState = 'NeedsReconciliation'
        }
    }
    Wait-Run $id $status
    $terminalMs = $clock.ElapsedMilliseconds
    $measurements = @(foreach ($target in $targets) {
        $measurement = Read-ControlTarget $target $id
        Assert-ControlTarget $measurement @expected
        Open-Gate $target
        $target.Observer.Dispose()
        $measurement
    })
    $steps = @((Request GET "deployments/$id/steps").steps)
    $stepCount = if ($Case -eq 'Resume') { 4 } else { 2 }
    Assert-Case ($steps.Count -eq $stepCount -and @($steps | Where-Object state -ne $stepState).Count -eq 0) 'Application control journal differed from target evidence.'
    if ($Case -ne 'Resume') { Assert-PlanBlocked $release $targets }
    Write-Evidence "control-$Case" ([ordered]@{
        result='PASS'; status=$status; targets=$measurements; stepCount=$steps.Count
        stepState=$stepState; gateReleaseToPauseMs=$pausedMs; controlToTerminalMs=$terminalMs
        freshWritePlanBlocked=($Case -ne 'Resume'); requesterApprovalDenied=$true
    })
}

function Read-CrashTarget($Target, [string]$Id) {
    $deployment = ([Guid]$Id).ToString()
    [pscustomobject]@{
        marker = Scalar $Target.Observer 'SELECT COUNT(*) FROM dbo.TerminationProbe'
        history = Scalar $Target.Observer 'SELECT COUNT(*) FROM dbo.__schema_migrations'
        running = Scalar $Target.Observer "SELECT COUNT(*) FROM dbo.__schema_migration_steps WHERE operation_id='$deployment' AND state='Running'"
        reviewed = Scalar $Target.Observer "SELECT COUNT(*) FROM dbo.__schema_migration_steps WHERE operation_id='$deployment' AND state='Reviewed'"
        committed = Scalar $Target.Observer "SELECT COUNT(*) FROM dbo.__schema_migration_steps WHERE operation_id='$deployment' AND state='Committed'"
        matching = Scalar $Target.Observer "SELECT COUNT(*) FROM dbo.__schema_migration_steps s JOIN dbo.__schema_migrations h ON h.version=s.version AND h.hash=s.migration_hash WHERE s.operation_id='$deployment' AND s.state='Committed'"
    }
}

function Assert-CrashTarget($Result, [int]$Rows, [int]$Running, [int]$Reviewed, [int]$Committed) {
    Assert-Case ($Result.marker -eq $Rows -and $Result.history -eq $Rows -and
        $Result.running -eq $Running -and $Result.reviewed -eq $Reviewed -and
        $Result.committed -eq $Committed -and $Result.matching -eq $Committed) 'Crash checkpoint and durable target evidence disagree.'
}

function Test-Recovery([ValidateSet('BeforeCommit','AfterCommit')][string]$Case) {
    New-Project "Recovery $Case"
    $target = New-Target ('Recovery'+$Case) 0 -Recovery
    Hold-Gate $target
    $null = Scalar $target.Observer @"
CREATE TABLE dbo.TerminationProbe (Id int NOT NULL PRIMARY KEY);
CREATE TABLE dbo.__schema_migrations (
    version nvarchar(64) NOT NULL PRIMARY KEY, hash varbinary(32) NOT NULL,
    applied_at datetime2 NOT NULL DEFAULT SYSUTCDATETIME(), applied_by nvarchar(255) NULL
);
"@
    $null = Scalar $target.Observer @"
CREATE TRIGGER dbo.HoldQualificationCommit ON dbo.__schema_migrations AFTER INSERT AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @result int;
    EXEC @result = sys.sp_getapplock @Resource=N'SqlDeploy.Qualification.Started',
        @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=0;
    IF @result < 0 THROW 51000, 'Could not signal commit checkpoint.', 1;
    EXEC @result = sys.sp_getapplock @Resource=N'SqlDeploy.Qualification.Gate',
        @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=90000;
    IF @result < 0 THROW 51001, 'Qualification gate did not open.', 1;
END;
"@
    $release = Freeze-Release "Recovery $Case" @("
IF CONNECTIONPROPERTY('net_transport') <> 'TCP' THROW 51000, 'Expected TCP.', 1;
INSERT dbo.TerminationProbe VALUES (41);")
    $id = New-Run $release @($target)
    Approve-Run $id
    Await 'history insert checkpoint' 30 { At-Gate $target }
    $attempt = @(Request GET "deployments/$id/attempts")
    Assert-Case ($attempt.Count -eq 1 -and $attempt[0].state -eq 'Running') 'Expected one active attempt at the crash checkpoint.'
    Assert-Case ((Scalar $target.Observer 'SELECT COUNT(*) FROM dbo.TerminationProbe WITH (READUNCOMMITTED)') -eq 1 -and
        (Scalar $target.Observer 'SELECT COUNT(*) FROM dbo.__schema_migrations WITH (READUNCOMMITTED)') -eq 1) 'The open SQL transaction did not show both in-flight rows.'

    $holder = $null
    $signal = Join-Path $root 'commit-ready.json'
    $releaseFile = Join-Path $root 'commit-release.flag'
    $probe = Join-Path $PSScriptRoot 'metadata.py'
    $confirmed = $null
    try {
        $workerId = Read-Worker
        if ($Case -eq 'AfterCommit') {
            $arguments = @($probe,$metadata,'hold',$id,$signal,$releaseFile) | ForEach-Object { '"{0}"' -f $_ }
            $holder = Start-Process -FilePath (Get-Command python).Source -ArgumentList $arguments -WindowStyle Hidden -PassThru
            Await 'SQLite write reservation' 12 {
                if ($holder.HasExited) { throw 'The journal reservation helper exited early.' }
                Test-Path -LiteralPath $signal
            }
            Open-Gate $target
            $confirmed = Read-CrashTarget $target $id
            Assert-CrashTarget $confirmed 1 0 0 1
            Assert-Case (-not $holder.HasExited) 'SQLite reservation ended before SQL commit was confirmed.'
        }
        $clock = [Diagnostics.Stopwatch]::StartNew()
        $process = Get-Process -Id $workerId
        $process.Kill()
        Assert-Case ($process.WaitForExit(5000)) 'The disposable IIS worker did not exit.'
        if ($holder) {
            Assert-Case (-not $holder.HasExited) 'SQLite reservation did not span termination.'
            $null = New-Item -ItemType File -Path $releaseFile
            Assert-Case ($holder.WaitForExit(5000) -and $holder.ExitCode -eq 0) 'The journal reservation did not release.'
        }
        $states = python $probe $metadata step $id
        Assert-Case ($LASTEXITCODE -eq 0 -and @(($states | ConvertFrom-Json)).Count -eq 1 -and ($states | ConvertFrom-Json) -eq 'Running') 'The app journal completed before the worker was terminated.'
        $after = Read-CrashTarget $target $id
        if ($Case -eq 'BeforeCommit') { Assert-CrashTarget $after 0 1 0 0 }
        else { Assert-CrashTarget $after 1 0 0 1 }
        Open-Gate $target

        Reset-Clients
        Await 'IIS app restart' 50 {
            try { $null = Request GET 'auth/me'; $true } catch { $false }
        }
        Assert-Case ((Read-Worker) -ne $workerId) 'The worker did not restart as a new process.'
        Wait-Run $id 'NeedsReconciliation'
        $recoveryMs = $clock.ElapsedMilliseconds
        $attempts = @(Request GET "deployments/$id/attempts")
        Assert-Case ($attempts.Count -eq 1 -and $attempts[0].id -eq $attempt[0].id -and
            $attempts[0].state -eq 'NeedsReconciliation') 'The interrupted attempt was replayed or not flagged.'
        Assert-PlanBlocked $release @($target)

        $review = @{notes='Inspected target row, history, and receipt after worker termination.';acknowledgeUnknown=$false}
        if ($Case -eq 'BeforeCommit') {
            $unresolved = Request POST "deployments/$id/reconcile" $review 409 -Reviewer
            Assert-Case (@($unresolved.unresolvedStepIds).Count -eq 1) 'Expected the receipt-only review to identify the unresolved step.'
            $review.acknowledgeUnknown = $true
            $reviewed = Request POST "deployments/$id/reconcile" $review -Reviewer
            Assert-Case ($reviewed.status -eq 'Failed') 'Manual acknowledgement claimed a commit.'
            Assert-CrashTarget (Read-CrashTarget $target $id) 0 0 1 0
            $expectedStepState = 'Reviewed'
            $retrySteps = 1
        } else {
            $reviewed = Request POST "deployments/$id/reconcile" $review -Reviewer
            Assert-Case ($reviewed.status -eq 'PartiallyApplied') 'Receipt-only review did not recover the commit.'
            Assert-CrashTarget (Read-CrashTarget $target $id) 1 0 0 1
            $expectedStepState = 'Committed'
            $retrySteps = 0
        }
        $step = @((Request GET "deployments/$id/steps").steps)
        Assert-Case ($step.Count -eq 1 -and $step[0].state -eq $expectedStepState -and $reviewed.reconciledAtUtc) 'Reconciliation was not durably recorded.'
        $null = Scalar $target.Observer 'DROP TRIGGER dbo.HoldQualificationCommit'
        $next = New-Run $release @($target)
        Approve-Run $next
        Wait-Run $next 'Succeeded'
        Assert-CrashTarget (Read-CrashTarget $target $next) 1 0 0 $retrySteps
        Assert-Case (@((Request GET "deployments/$next/steps").steps).Count -eq $retrySteps -and
            @(Request GET "deployments/$id/attempts").Count -eq 1) 'A committed migration replayed or the original attempt restarted.'
        Write-Evidence "recovery-$Case" ([ordered]@{
            result='PASS'; confirmedBeforeExit=$confirmed; durableAfterExit=$after; applicationStepOnDisk='Running'
            attemptCount=1; recoveredAttemptState='NeedsReconciliation'; terminationToRecoveryMs=$recoveryMs
            reviewedStep=$expectedStepState; reviewedDeployment=$reviewed.status; manualAcknowledgement=$review.acknowledgeUnknown
            freshWritePlanBlocked=$true; newReviewedRunSteps=$retrySteps
        })
    } finally {
        if ($holder -and -not $holder.HasExited) {
            $null = New-Item -ItemType File -Path $releaseFile -Force
            $null = $holder.WaitForExit(5000)
        }
        $target.Observer.Dispose()
    }
}
