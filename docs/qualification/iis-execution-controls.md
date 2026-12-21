# IIS execution-control qualification

[Issue #16](https://github.com/tironiluca/sql-deploy-studio/issues/16) tracks execution control and recovery on the intended IIS host. This procedure exercises the pause, resume, and cancellation endpoints with a reviewed release against two databases. The first run used IIS Express and LocalDB.

## Prepare the fixture

Use an isolated IIS site and two fresh SQL Server databases on the same instance for each case. Install the app with its own metadata store and encryption key. Configure Windows Authentication and authorized deployment and approval roles. Use the same publish settings and app pool identity planned for the intended host. See [IIS hosting](../iis-hosting.md). For a local IIS Express run, use a custom site configuration and bind only to localhost. See [Microsoft's IIS Express command-line reference](https://learn.microsoft.com/en-us/iis/extensions/using-iis-express/running-iis-express-from-the-command-line).

Set the per-server limit to two for this procedure so both targets can reach the checkpoint together. Add both databases to a new project workspace with approved background-use profiles. Verify that an anonymous request is denied and that the Windows test identities can sign in. Use the normal approval path and record who submitted and approved the deployment by role.

## Establish a SQL checkpoint

Open a dedicated SQL session in each target database. Keep both sessions open after acquiring the session-owned gate on each target.

~~~sql
DECLARE @result int;
EXEC @result = sys.sp_getapplock @Resource = N'SqlDeploy.Qualification.Gate',
    @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 0;
IF @result < 0 THROW 51000, 'Could not acquire the qualification gate.', 1;
~~~

Save these two synthetic migrations in the test project. The first creates its table inside the migration transaction, takes the checkpoint lock, and waits for the observer to open the gate. The second gives a visible boundary after the first commit.

~~~sql
-- 0001_qualification-first.sql
CREATE TABLE dbo.QualificationFirst (Id int NOT NULL);
DECLARE @result int;
EXEC @result = sys.sp_getapplock @Resource = N'SqlDeploy.Qualification.Started',
    @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 0;
IF @result < 0 THROW 51000, 'Could not signal the qualification checkpoint.', 1;
EXEC @result = sys.sp_getapplock @Resource = N'SqlDeploy.Qualification.Gate',
    @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 60000;
IF @result < 0 THROW 51001, 'Qualification gate did not open.', 1;
EXEC sys.sp_releaseapplock @Resource = N'SqlDeploy.Qualification.Gate', @LockOwner = 'Session';
EXEC sys.sp_releaseapplock @Resource = N'SqlDeploy.Qualification.Started', @LockOwner = 'Session';
~~~

~~~sql
-- 0002_qualification-second.sql
CREATE TABLE dbo.QualificationSecond (Id int NOT NULL);
~~~

Freeze both versions (`POST /api/releases`), create an Apply plan for both targets (`POST /api/plans`), and submit the deployment (`POST /api/deployments`). Verify `PendingApproval` and check the approval preview against the release and plan before approving. For the API path, send the project workspace header as described in the [API reference](../api-reference.md) and poll `GET /api/deployments/{id}`.

After approval, poll the following query from each observer session with a bounded deadline. A result of `0` on both targets confirms the first migration reached the checkpoint while the gate is still held. If either target times out or ends early, record a failed or blocked case.

~~~sql
SELECT APPLOCK_TEST('public', N'SqlDeploy.Qualification.Started', 'Exclusive', 'Session');
~~~

## Exercise the controls

Use a fresh deployment and fresh databases for each case.

1. **Pause and resume.** Request pause while both gates are held. Open each gate by calling `sp_releaseapplock` for `SqlDeploy.Qualification.Gate` from its owning observer session, using `@LockOwner = 'Session'`. Wait for both targets to report `Paused`. Verify one applied version and one committed receipt on each target, with the second table absent. Resume and verify `Succeeded` with two applied versions and two committed receipts per target.
2. **Cancel between migrations.** Repeat the pause sequence and wait for both targets to report `Paused`. Cancel while still paused. Verify `PartiallyApplied`, one applied version and one committed receipt per target, and no second table.
3. **Cancel in flight.** Cancel immediately after observing both SQL checkpoints, keeping the gates held until the run settles. Verify `NeedsReconciliation` in the application step journal, one `Running` SQL receipt per target, and no applied versions or fixture tables. If the driver confirms rollback and returns a clean cancellation, record that observed outcome with its receipt and journal states.

Compare the target catalog and `dbo.__schema_migrations` with `dbo.__schema_migration_steps`, using the deployment ID as `operation_id` when reading receipts. Compare the receipts with `GET /api/deployments/{id}/steps`. For an unresolved run, request a new Apply plan for the same targets and verify a rejection that cites unresolved execution history. Preserve uncertain state in the disposable fixture until the evidence is reviewed. Close the observer sessions and clean up the fixture after review.

## Observed on 2026-12-21

All three cases passed on app commit `adc75e1` using Windows build 26300, IIS Express 10.0.26013.1000 with in-process ASP.NET Core 10.0.16, and SQL Server LocalDB 17.0.4025.3. The loopback site denied anonymous access with HTTP 401 and accepted Windows authentication. One authorized project administrator used the application's supported self-approval path. Each reviewed release targeted two fresh databases on one LocalDB instance, with a configured limit of two slots.

| Case | App outcome | Durable SQL evidence per target | Observed time |
| --- | --- | --- | --- |
| Pause and resume | Both `Paused`, then `Succeeded` | One history row and one committed receipt while paused. Two history rows and two committed receipts after resume. | Both paused 375 ms from starting gate release. Success 596 ms after sending resume. |
| Cancel between migrations | `PartiallyApplied` | First table, one history row, one committed receipt. The second table was absent. | 591 ms from sending cancel to observing terminal status. |
| Cancel in flight | `NeedsReconciliation` | Both fixture tables absent, zero history rows, and one unresolved `Running` receipt. | 622 ms from sending cancel to observing terminal status. |

Both cancellation cases rejected a new Apply plan with HTTP 400 for unresolved execution history. The observed times include HTTP and polling latency and describe individual runs. The validation process was stopped, its synthetic databases were dropped, and the disposable LocalDB instance was deleted.

Full Windows Server IIS with the intended app-pool identity and networked SQL Server remains pending. Repeat the three controls there with the intended reviewer roles, then collect evidence for bounded output, hard process termination around commit, and representative queue and slot limits. See the [P1 execution recovery checklist](p1.md#16--execution-recovery-and-limits).
