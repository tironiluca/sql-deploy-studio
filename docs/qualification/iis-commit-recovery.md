# Process termination around a SQL Server commit

This procedure extends [issue #16](https://github.com/tironiluca/sql-deploy-studio/issues/16)
with a forced process exit on each side of the database commit. Use the
[isolated IIS setup](iis-execution-controls.md#prepare-the-fixture), one
application process and private SQLite metadata store, and a fresh disposable
target database for each case. Keep the SQL instance running when terminating
the app. Restart the same site with the same metadata and encryption key.

## Hold the history insert inside the transaction

Prepare the following schema on the fresh target. The test trigger runs after
the runner inserts migration history and before it records the committed receipt
and commits the transaction. Install this trigger only on the synthetic target.

~~~sql
CREATE TABLE dbo.TerminationProbe (Id int NOT NULL PRIMARY KEY);
CREATE TABLE dbo.__schema_migrations (
    version nvarchar(64) NOT NULL PRIMARY KEY,
    hash varbinary(32) NOT NULL,
    applied_at datetime2 NOT NULL DEFAULT SYSUTCDATETIME(),
    applied_by nvarchar(255) NULL
);
GO
CREATE TRIGGER dbo.HoldQualificationCommit ON dbo.__schema_migrations AFTER INSERT AS
BEGIN
    SET NOCOUNT ON;
    IF NOT EXISTS (SELECT 1 FROM inserted WHERE version = '0001') RETURN;
    DECLARE @result int;
    EXEC @result = sys.sp_getapplock @Resource = N'SqlDeploy.Crash.BeforeCommit',
        @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 0;
    IF @result < 0 THROW 51000, 'Could not signal the pre-commit checkpoint.', 1;
    EXEC @result = sys.sp_getapplock @Resource = N'SqlDeploy.Crash.CommitGate',
        @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 60000;
    IF @result < 0 THROW 51001, 'The fixture did not open the commit gate.', 1;
END;
GO
~~~

From an independent SQL session on the target, acquire the gate and keep that
session open.

~~~sql
DECLARE @result int;
EXEC @result = sys.sp_getapplock @Resource = N'SqlDeploy.Crash.CommitGate',
    @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 0;
IF @result < 0 THROW 51002, 'Could not acquire the observer gate.', 1;
~~~

Save `INSERT dbo.TerminationProbe (Id) VALUES (41);` as version `0001`. Freeze it,
plan an Apply run for the fixture target, inspect the preview hashes, and
approve through the normal application workflow. Wait with a bounded deadline
for `APPLOCK_TEST('public', N'SqlDeploy.Crash.BeforeCommit', 'Exclusive', 'Session')`
to return `0` from the observer session. Check that the application step and
target receipt are `Running`. Read the marker and history with
`WITH (READUNCOMMITTED)` only for this checkpoint. One row in each table plus
the transaction-owned lock demonstrates the in-flight write.

## Terminate at each boundary

1. **Before commit.** Keep the SQL gate held. Force-stop only the disposable
   in-process IIS worker PID after confirming the checkpoint. After it exits,
   use normal committed reads to verify zero marker and history rows and one
   `Running` receipt for the deployment. Then release the observer gate.
2. **After commit, before app completion.** While SQL is at the history
   checkpoint, open an independent SQLite connection to the fixture's metadata
   file and execute `BEGIN IMMEDIATE`. Keep the write reservation and verify the
   deployment step is `Running` in `DeploymentSteps`. Release the SQL gate with
   `sp_releaseapplock` from its owning observer session, using
   `@LockOwner = 'Session'`. From the independent SQL connection, verify under
   read committed isolation that the marker and history row exist and that the
   deployment's `Committed` receipt matches the history version and migration
   hash. The SQLite reservation prevents the app from completing its journal
   while this proof is collected. Force-stop the worker while the reservation
   is still held. Release SQLite and verify the app step persisted as `Running`
   and that committed SQL evidence still matches. Record the case as blocked
   if the reservation ends or the worker exits before the SQL commit is proven.

The reservation applies to the whole SQLite metadata file. Use it only on the
private fixture. Acquiring it before the history insert can block SQL output
logging and prevent the target from reaching commit.

## Verify restart and reconciliation

Restart the app without editing its metadata. After lease expiry, verify one
original attempt in `NeedsReconciliation`, an interrupted app step, and rejection
of a new Apply plan for the target. Compare SQL history and receipts to
`GET /api/deployments/{id}/steps` and validate that the original attempt never
restarts by checking `GET /api/deployments/{id}/attempts`.

- Before commit, receipt-only reconciliation should return HTTP 409. Verify
  the rollback independently before recording explicit manual acknowledgement.
  Confirm the step becomes `Reviewed` and the deployment becomes `Failed`.
- After commit, receipt-only reconciliation should sync the app step to
  `Committed` and settle the interrupted deployment as `PartiallyApplied`.
  Confirm that both the target receipt and current migration history agree.

Remove the fixture trigger after review. Submit a new reviewed Apply request
for the same release. The before-commit case should apply exactly once, and the
after-commit case should create no new migration steps. Check that each target
ends with exactly one marker row and one history row.

## Observed on 2026-12-21

Both cases passed on app commit `a6b192e` using in-process IIS Express
10.0.26013.1000 with Windows Authentication and SQL Server LocalDB 17.0.4025.3.
Each run used a separate target and metadata store. The configured fixture
lease was 15 seconds. The Windows project administrator used the application's
supported self-approval path.

| Termination point | Durable SQL evidence after exit | Reconciliation | New reviewed run |
| --- | --- | --- | --- |
| Before commit | Zero marker and history rows. One `Running` receipt. | Receipt-only review returned 409. After manual acknowledgement, the step was `Reviewed` and the deployment was `Failed`. | One committed step and one marker row. |
| After commit and before app completion | One marker row, one history row, and one `Committed` receipt matching history. The SQLite step still read `Running`. | Receipt-only review set the step to `Committed` and the deployment to `PartiallyApplied`. | Zero new steps and one preserved marker row. |

The restarted app flagged the original attempt after 15.476 seconds in the
before-commit case and 15.418 seconds in the after-commit case, measured from
the termination request through polling. Both cases kept exactly one attempt
and rejected a fresh Apply plan until reconciliation. The worker processes
stopped and both databases and the LocalDB instance were removed.

Repeat both cases on the intended Windows Server IIS host with its app-pool
identity and a representative networked SQL Server. Bounded output and
representative fleet queue and slot limits also remain open. See the
[P1 execution recovery checklist](p1.md#16--execution-recovery-and-limits).
