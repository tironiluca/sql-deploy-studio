# Fleet qualification for queue, SQL slots, and bounded output

This procedure covers the fleet-load portion of
[issue #16](https://github.com/tironiluca/sql-deploy-studio/issues/16). It creates
contention in one application process while keeping SQL effects and validation
data synthetic. Use the [isolated IIS setup](iis-execution-controls.md#prepare-the-fixture)
with its own metadata database and two disposable SQL Server instances.

## Configure and submit the burst

1. Configure `Deployment:MaxConcurrentDeployments=2`,
   `Deployment:MaxConcurrentTargets=4`, and
   `Deployment:MaxConcurrentTargetsPerServer=2`. Verify that the two SQL
   instances return distinct `SERVERPROPERTY('ServerName')` values. Give the
   24 fixture databases distinct physical file names if the instances share a
   host.
2. Configure `Deployment:MaxOutputRowsPerStep=20`,
   `Deployment:MaxOutputCharactersPerStep=2048`, and
   `Deployment:MaxSqlLogEntries=100`. Use a project with authorized background
   credentials. Create six Apply plans of four distinct database targets each,
   two per SQL instance, and verify the release and plan hashes before approval.
3. Before approval, hold a session-owned exclusive `SqlDeploy.Fleet.Gate`
   app lock in an independent SQL session on each of the eight databases
   assigned to the first two deployments. Use `sp_getapplock` with
   `@LockOwner='Session'` and `@LockTimeout=0`, as in the
   [execution-control fixture](iis-execution-controls.md#establish-a-sql-checkpoint).
   Keep those observer sessions open.

Use the following first migration on all 24 targets. The transaction-owned
checkpoint remains visible while the target is active. The recorded window
covers the first migration's SQL workload and gate wait.

~~~sql
CREATE TABLE dbo.FleetWindow (StartUtc datetime2 NOT NULL, EndUtc datetime2 NOT NULL);
DECLARE @start datetime2 = SYSUTCDATETIME(), @result int;
EXEC @result = sys.sp_getapplock @Resource=N'SqlDeploy.Fleet.Started',
    @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=0;
IF @result < 0 THROW 51000, 'Could not signal the fleet checkpoint.', 1;
EXEC @result = sys.sp_getapplock @Resource=N'SqlDeploy.Fleet.Gate',
    @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=90000;
IF @result < 0 THROW 51001, 'The fixture gate did not open.', 1;
WAITFOR DELAY '00:00:00.500';
SELECT TOP (120) CONCAT('ROW_PROBE:', ROW_NUMBER() OVER (ORDER BY a.object_id, b.object_id)) AS sample
FROM sys.all_objects a CROSS JOIN sys.all_objects b ORDER BY a.object_id, b.object_id;
INSERT dbo.FleetWindow VALUES (@start, SYSUTCDATETIME());
~~~

Use this second migration to exceed the character budget before exceeding the
row budget.

~~~sql
SELECT TOP (16) CONCAT('CHAR_PROBE:', REPLICATE('x', 710)) AS sample
FROM sys.all_objects ORDER BY object_id;
~~~

Use four further migrations with the following content to exhaust SQL log
storage across the deployment. Freeze all six versions in one release.

~~~sql
SELECT TOP (20) CONCAT('LOG_PROBE:', ROW_NUMBER() OVER (ORDER BY object_id)) AS sample
FROM sys.all_objects ORDER BY object_id;
~~~

## Observe admission, completion, and output

1. Approve the first deployment. Verify both targets per instance reach the
   checkpoint using `APPLOCK_TEST('public', N'SqlDeploy.Fleet.Started', 'Exclusive', 'Session')`.
   Approve the other five while the gates are held. Confirm the second run is
   claimed and has no target at the SQL checkpoint. The other four should
   remain queued and have no attempts.
2. Release one gate per SQL instance in the first deployment, from the
   observer sessions that own those gates. Wait for those targets to finish.
   Each SQL instance should then have one held checkpoint from each of the
   first two deployments. Release the rest of the gates and wait for all six
   deployments to settle.
3. Compare `queueWaitMilliseconds` from `GET /api/deployments/{id}/attempts`
   with the application's stored enqueue timestamp and attempt start. Use
   attempt IDs to detect duplicate claims. Measure target start to the first
   SQL window separately. That interval includes application work and cannot
   be assigned entirely to waiting for a SQL Server slot.
4. Calculate overlap using the target SQL timestamps in `dbo.FleetWindow` and,
   separately, the first receipt start through the final receipt finish per
   target. Compare intervals per server and jointly, using synchronized
   clocks if the engines run on different hosts. Confirm that each target has
   six committed receipts matching current history. This verifies durable
   application and observed execution concurrency as well as the live gate
   observations.
5. Check `GET /api/deployments/{id}` for each target's `ROW_PROBE:` and
   `CHAR_PROBE:` lines, step truncation notices, saved SQL log lines, and the
   `output-limit` notice. Expect 20 row-probe rows, a shortened character
   probe below 16 rows, two step notices, 100 stored SQL lines, and one
   persisted output-limit notice per target. Measure captured character
   content excluding the appended truncation suffix. Ensure output truncation
   leaves committed history and receipts intact.

## Observed on 2026-12-21

All six reviewed deployments succeeded with one attempt apiece on app commit
`dae9cbc`. The host was in-process IIS Express 10.0.26013.1000 with Windows
Authentication and two LocalDB 17.0.4025.3 instances on one workstation.
A fixture project administrator used the supported self-approval path. The
first approval to observed completion took 107.016 seconds, including the
intentional gate holds.

| Measure | Observed |
| --- | --- |
| Fleet | 24 databases, 12 per SQL instance, and 144 committed receipts matching target history |
| Deployment queue | Four deployments stayed queued without attempts while two workers were occupied. Across six attempts, enqueue-to-claim was 9.2 ms minimum, 36,993.5 ms median, and 79,451.5 ms maximum. |
| SQL overlap | Peak 2 per instance through both SQL and receipt windows. Peak 4 SQL windows together. The live gate test admitted one target from each of the first two deployments per instance after a slot freed. |
| App target start to first SQL | 138.6 ms minimum, 5,786.6 ms median, and 29,136.1 ms maximum across 24 targets. This includes the deliberate holds and app work around admission. |
| Per-step output | All 24 targets captured 20 of 120 row-probe rows and 3 of 16 character-probe rows. The last character-probe row was shortened. Captured probe content totalled 2,028 characters per target, excluding the truncation suffix. Each target had two step notices. |
| Persisted output | Exactly 100 SQL log lines and one output-limit notice per target. |

The deployment queue values matched the persisted enqueue-to-claim timestamps
within 1 ms. The target start fields in the API response omit the UTC offset
on this SQLite-backed fixture. The app writes them in UTC, so the target
timings above use the persisted start values interpreted as UTC and the SQL
engine's UTC timestamps. The IIS Express process stopped, 24 target databases
were dropped, and both LocalDB instances were removed.

This burst exercised contention and output limits with synthetic targets.
Repeat it under the intended Windows Server IIS app-pool identity with
representative networked SQL Servers, target count, release workload, and
approval rate. Collect the same timing and receipt evidence alongside queue
and SQL Server load measurements for that environment. [P1 execution recovery
checklist](p1.md#16--execution-recovery-and-limits)
