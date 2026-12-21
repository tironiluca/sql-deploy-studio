function Read-FleetWindow($Target, [string]$Id, [datetime]$AppStart) {
    $deployment = ([Guid]$Id).ToString()
    $command = $Target.Observer.CreateCommand()
    try {
        $command.CommandText = @"
SELECT w.StartUtc, w.EndUtc, MIN(s.started_at), MAX(s.finished_at),
    COUNT(*), SUM(CASE WHEN s.state='Committed' AND h.hash=s.migration_hash THEN 1 ELSE 0 END)
FROM dbo.FleetWindow w CROSS JOIN dbo.__schema_migration_steps s
JOIN dbo.__schema_migrations h ON h.version=s.version
WHERE s.operation_id='$deployment'
GROUP BY w.StartUtc,w.EndUtc
"@
        $reader = $command.ExecuteReader()
        try {
            Assert-Case ($reader.Read() -and $reader.GetInt32(4) -eq 6 -and $reader.GetInt32(5) -eq 6) 'Expected six committed receipts matching history.'
            $start = [DateTime]::SpecifyKind($reader.GetDateTime(0),[DateTimeKind]::Utc)
            $end = [DateTime]::SpecifyKind($reader.GetDateTime(1),[DateTimeKind]::Utc)
            $receiptStart = [DateTime]::SpecifyKind($reader.GetDateTime(2),[DateTimeKind]::Utc)
            $receiptEnd = [DateTime]::SpecifyKind($reader.GetDateTime(3),[DateTimeKind]::Utc)
            Assert-Case ($AppStart -le $start -and $receiptStart -le $start -and $start -lt $end -and $end -le $receiptEnd) 'Invalid SQL window ordering.'
            Assert-Case (-not $reader.Read()) 'A fixture target recorded multiple SQL windows.'
            [pscustomobject]@{
                engine=$Target.Engine; start=$start; end=$end; receiptStart=$receiptStart; receiptEnd=$receiptEnd
                startLagMs=($start-$AppStart).TotalMilliseconds
            }
        } finally { $reader.Dispose() }
    } finally { $command.Dispose() }
}

function Measure-Overlap($Windows, [string]$StartField, [string]$EndField) {
    $edges = @(foreach ($window in $Windows) {
        [pscustomobject]@{ time=$window.$StartField; step=1 }
        [pscustomobject]@{ time=$window.$EndField; step=-1 }
    })
    $active = 0
    $peak = 0
    foreach ($event in $edges | Sort-Object time,step) {
        $active += $event.step
        $peak = [Math]::Max($peak,$active)
    }
    $peak
}

function Summarize-Milliseconds($Values) {
    $data = @($Values | Sort-Object)
    $middle = [int][Math]::Floor($data.Count/2)
    $median = if ($data.Count % 2 -eq 0) { ($data[$middle-1]+$data[$middle])/2 } else { $data[$middle] }
    [ordered]@{ min=[Math]::Round($data[0],1); median=[Math]::Round($median,1); max=[Math]::Round($data[-1],1) }
}

function Test-Fleet {
    New-Project 'Synthetic two-instance fleet'
    $windowSql = @"
IF CONNECTIONPROPERTY('net_transport') <> 'TCP' THROW 51000, 'Expected TCP.', 1;
CREATE TABLE dbo.FleetWindow (StartUtc datetime2 NOT NULL, EndUtc datetime2 NOT NULL);
DECLARE @start datetime2 = SYSUTCDATETIME(), @result int;
EXEC @result = sys.sp_getapplock @Resource=N'SqlDeploy.Qualification.Started',
    @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=0;
IF @result < 0 THROW 51001, 'Could not signal checkpoint.', 1;
EXEC @result = sys.sp_getapplock @Resource=N'SqlDeploy.Qualification.Gate',
    @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=90000;
IF @result < 0 THROW 51002, 'Qualification gate did not open.', 1;
WAITFOR DELAY '00:00:00.500';
SELECT TOP (120) CONCAT('ROW_PROBE:', ROW_NUMBER() OVER (ORDER BY a.object_id,b.object_id)) AS sample
FROM sys.all_objects a CROSS JOIN sys.all_objects b ORDER BY a.object_id,b.object_id;
INSERT dbo.FleetWindow VALUES (@start,SYSUTCDATETIME());
"@
    $charSql = "SELECT TOP (16) CONCAT('CHAR_PROBE:', REPLICATE('x',710)) AS sample FROM sys.all_objects ORDER BY object_id;"
    $extraSql = "SELECT TOP (20) CONCAT('LOG_PROBE:', ROW_NUMBER() OVER (ORDER BY object_id)) AS sample FROM sys.all_objects ORDER BY object_id;"
    $release = Freeze-Release 'Fleet output and timing' @($windowSql,$charSql,$extraSql,$extraSql,$extraSql,$extraSql)
    $jobs = @(foreach ($jobIndex in 1..6) {
        $targets = @(foreach ($engine in 0..1) {
            foreach ($targetIndex in 1..2) {
                $target = New-Target ('Fleet_{0}_{1}_{2}' -f $jobIndex,$engine,$targetIndex) $engine
                if ($jobIndex -le 2) { Hold-Gate $target }
                $target
            }
        })
        [pscustomobject]@{ Id=(New-Run $release $targets); Targets=$targets }
    })

    $clock = [Diagnostics.Stopwatch]::StartNew()
    Approve-Run $jobs[0].Id
    Await 'four saturated fleet checkpoints' 30 { @($jobs[0].Targets | Where-Object { At-Gate $_ }).Count -eq 4 }
    foreach ($job in $jobs[1..5]) { Approve-Run $job.Id }
    Await 'two active workers and four queued without an attempt' 25 {
        if (@(Request GET "deployments/$($jobs[1].Id)/attempts").Count -ne 1) { return $false }
        foreach ($job in $jobs[2..5]) {
            if ((Request GET "deployments/$($job.Id)").status -ne 'Queued' -or
                @(Request GET "deployments/$($job.Id)/attempts").Count -ne 0) { return $false }
        }
        $true
    }
    Start-Sleep -Milliseconds 500
    Assert-Case (@($jobs[1].Targets | Where-Object { At-Gate $_ }).Count -eq 0) 'A competing deployment entered SQL while both server slots were held.'
    foreach ($engine in 0..1) { Open-Gate ($jobs[0].Targets | Where-Object Engine -eq $engine | Select-Object -First 1) }
    Await 'one checkpoint from each run on both instances' 55 {
        foreach ($engine in 0..1) {
            $first = @($jobs[0].Targets | Where-Object { $_.Held -and $_.Engine -eq $engine -and (At-Gate $_) })
            $second = @($jobs[1].Targets | Where-Object { $_.Engine -eq $engine -and (At-Gate $_) })
            if ($first.Count -ne 1 -or $second.Count -ne 1) { return $false }
        }
        $true
    }
    foreach ($job in $jobs) { foreach ($target in $job.Targets) { Open-Gate $target } }
    foreach ($job in $jobs) { Wait-Run $job.Id 'Succeeded' }
    $completedMs = $clock.ElapsedMilliseconds

    $timings = python (Join-Path $PSScriptRoot 'metadata.py') $metadata queue
    Assert-Case ($LASTEXITCODE -eq 0) 'Could not read redacted timestamps.'
    $timestamps = $timings | ConvertFrom-Json -AsHashtable
    $queue = [Collections.Generic.List[double]]::new()
    $windows = [Collections.Generic.List[object]]::new()
    $characterCounts = [Collections.Generic.List[double]]::new()
    foreach ($job in $jobs) {
        Await 'completed deployment attempt' 15 {
            $attempts = @(Request GET "deployments/$($job.Id)/attempts")
            $attempts.Count -eq 1 -and $attempts[0].state -eq 'Succeeded'
        }
        $attempt = @(Request GET "deployments/$($job.Id)/attempts")[0]
        $enqueue = [DateTime]::SpecifyKind([datetime]$timestamps.queued[$job.Id.ToLowerInvariant()], [DateTimeKind]::Utc)
        $claim = ([DateTimeOffset]$attempt.startedAtUtc).UtcDateTime
        $measured = ($claim-$enqueue).TotalMilliseconds
        Assert-Case ($null -ne $attempt.queueWaitMilliseconds -and $measured -ge 0 -and
            [Math]::Abs($measured - $attempt.queueWaitMilliseconds) -lt 1) 'Published queue timing differs from stored timestamps.'
        $queue.Add($measured)
        $detail = Request GET "deployments/$($job.Id)"
        Assert-Case (-not $detail.logsTruncated -and @($detail.targets | Where-Object status -eq 'Succeeded').Count -eq 4) 'Fleet target completion or output evidence is incomplete.'
        foreach ($target in $job.Targets) {
            $start = [DateTime]::SpecifyKind([datetime]$timestamps.targets[$target.Label], [DateTimeKind]::Utc)
            $windows.Add((Read-FleetWindow $target $job.Id $start))
            $logs = @($detail.logs | Where-Object targetId -eq $target.Id)
            $sql = @($logs | Where-Object level -eq 'sql')
            $row = @($sql | Where-Object message -Match '^ROW_PROBE:')
            $characters = @($sql | Where-Object message -Match '^CHAR_PROBE:')
            $shortened = @($characters | Where-Object message -Match '\[truncated\]$')
            $contentLength = ($characters | ForEach-Object { ($_.message -replace ' \[truncated\]$','').Length } | Measure-Object -Sum).Sum
            $stepNotices = @($sql | Where-Object message -Like 'SQL output truncated by configured*')
            $logNotices = @($logs | Where-Object level -eq 'output-limit')
            Assert-Case ($row.Count -eq 20 -and $characters.Count -eq 3 -and $shortened.Count -eq 1 -and
                $contentLength -gt 1900 -and $contentLength -le 2048 -and $stepNotices.Count -eq 2 -and
                $sql.Count -eq 100 -and $logNotices.Count -eq 1) 'A target did not enforce the configured output limits.'
            $characterCounts.Add($contentLength)
            $target.Observer.Dispose()
        }
    }
    $serverPeaks = @(foreach ($engine in 0..1) {
        $subset = @($windows | Where-Object engine -eq $engine)
        $sqlPeak = Measure-Overlap $subset start end
        $receiptPeak = Measure-Overlap $subset receiptStart receiptEnd
        Assert-Case ($subset.Count -eq 12 -and $sqlPeak -eq 2 -and $receiptPeak -eq 2) 'A server did not exercise exactly two shared slots.'
        [ordered]@{ instance=$engine+1; targets=$subset.Count; sqlWindowPeak=$sqlPeak; receiptWindowPeak=$receiptPeak }
    })
    $combined = Measure-Overlap $windows start end
    Assert-Case ($combined -eq 4) 'The two independent server budgets did not reach capacity together.'

    Write-Evidence 'fleet' ([ordered]@{
        result='PASS'; deployments=6; targets=$windows.Count; committedMatchingReceipts=6*$windows.Count
        configuredWorkers=2; configuredServerSlots=2; queuedWithoutAttempts=4; sharedSlotsAcrossRuns=$true
        firstApprovalToCompletionMs=$completedMs; queueWaitMs=(Summarize-Milliseconds $queue)
        targetStartToFirstSqlMs=(Summarize-Milliseconds @($windows | ForEach-Object startLagMs))
        serverPeaks=$serverPeaks; combinedSqlPeak=$combined
        rowProbeRowsPerTarget=20; characterProbeRowsPerTarget=3
        characterContentPerTarget=@($characterCounts | Select-Object -Unique)
        stepNoticesPerTarget=2; persistedSqlLinesPerTarget=100; persistedOutputLimitNoticesPerTarget=1
    })
}
