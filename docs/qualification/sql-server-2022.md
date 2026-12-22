# SQL Server qualification results, December 2026

These results come from disposable databases with synthetic data. They cover what
SQL Deploy does against a real SQL Server. They do not cover the intended IIS host,
Active Directory, a production network or a representative private schema: those
cases in the [P1 runbook](p1.md) remain **NOT RUN**.

## Conditions

| Item | Value |
|---|---|
| Engines | SQL Server 2022 16.0.4335.5 Developer (two Linux containers), PostgreSQL 16.15, MySQL 8.0.46 |
| Host | Ubuntu cloud container, 4 virtual CPUs, shared by the tests and the database servers |
| Application | .NET SDK 10.0.116; HTTP API, planner, worker and scheduler in one test process; test identities instead of Windows sign-in |
| Full .NET suite | 1,249 passed, 0 failed, 1 skipped (the SqlPackage comparison needs integrated authentication) |
| Windows | `sql-server-qualification.yml` on LocalDB 17.0.4025.3, commit `c0dc37c`: 86 of 86 passed, none skipped, including the SqlPackage comparison |

LocalDB runs the classes listed in `scripts/test-sql-server-qualification.ps1`.
The other classes below ran on SQL Server 2022 only.

## Results by issue

| Issue | Tested on SQL Server | Test class | Still open |
|---|---|---|---|
| [#17](https://github.com/tironiluca/sql-deploy-studio/issues/17) releases | Frozen SQL runs in every stage after its draft was changed and deleted. Changed targets or validations need a new plan. An empty selection freezes concrete versions. Review, approval, checks and attempt refer to the same release and plan. | `ReviewedPipelineSqlTests` | Intended host |
| [#18](https://github.com/tironiluca/sql-deploy-studio/issues/18) validation | Passing, failing, timed-out, wrongly shaped and oversized checks. A failed postcheck blocks the next stage, and only a reviewed rollback undoes the change. | `ReviewedPipelineSqlTests`, `MigrationIntegritySqlTests` | Intended host |
| [#19](https://github.com/tironiluca/sql-deploy-studio/issues/19) policies | Two distinct approvers, a freeze waived only for the named release, an expired exception, a window that closes before the worker starts. | `ReviewedPipelineSqlTests` | Real AD users |
| [#20](https://github.com/tironiluca/sql-deploy-studio/issues/20) rollout | Canary observation continues after a restart. Each later batch needs release and approval. A failed canary stops the wider batches. | `ReviewedPipelineSqlTests` | Intended host |
| [#21](https://github.com/tironiluca/sql-deploy-studio/issues/21) Up/Down | A failing or missing Down is never reported as verified, on all three engines. | `FleetSqlIntegrationTests`, `NativeFleetTests` | Representative scripts |
| [#22](https://github.com/tironiluca/sql-deploy-studio/issues/22) reference data | Compare, select, deploy and reverse through review. Stale rows are rejected. | `SchemaEvidenceSqlTests` | Nothing engine-specific known |
| [#25](https://github.com/tironiluca/sql-deploy-studio/issues/25) templates | An interrupted backfill keeps its data and checkpoint together. It resumes only with the identical script, without skipped or repeated rows. | `ReviewedPipelineSqlTests` | Chunk size on a representative table |
| [#26](https://github.com/tironiluca/sql-deploy-studio/issues/26) clones | Masked subset, broken subset in quarantine, cancellation during the copy, expiry, and cleanup that needs the ownership marker. | `SchemaEvidenceSqlTests` | Representative schema |
| [#27](https://github.com/tironiluca/sql-deploy-studio/issues/27) exporters | Comparison and [decision](../schema-polling.md#exporter-decision). | `SqlServerP1QualificationTests` | Representative private catalog |
| [#29](https://github.com/tironiluca/sql-deploy-studio/issues/29) notifications | Real SMTP and HTTPS receivers on the same host that fail, redirect and recover. A restart, a revoked membership and a complete log replay. | `NotificationSqlTests` | Teams, Slack and a mail provider |
| [#30](https://github.com/tironiluca/sql-deploy-studio/issues/30) telemetry | [Measured below](#fleet-load). `dotnet-counters` read the metrics from the running process. | `OperationsLoadSqlTests` | Intended collector and IIS |
| [#31](https://github.com/tironiluca/sql-deploy-studio/issues/31) drift | Drift found, excepted by exact finding, and removed only by a reviewed release. | `SchemaEvidenceSqlTests` | Representative schema |
| [#32](https://github.com/tironiluca/sql-deploy-studio/issues/32) impact | Dependencies, sizes, unknown references, a blocked session, and a login without server-state permission. | `SchemaEvidenceSqlTests` | Representative schema |
| [#34](https://github.com/tironiluca/sql-deploy-studio/issues/34) retention | [Measured below](#retention-on-a-long-history). | `RetentionScaleTests` | A copy of real history |
| [#35](https://github.com/tironiluca/sql-deploy-studio/issues/35) shared claims | Real processes compete for tasks, branches and server slots. Includes expiry, a killed process and a lost slot. | `WorkClaimTests` | Several processes under IIS |

## Defects found and fixed

- Cancelling a deployment or query had no effect once a SQL Server batch had sent
  a message with `RAISERROR … WITH NOWAIT`. Generated backfills could not be stopped.
- Impact reports never showed sizes, failed while a session was blocked, and called
  the result empty when the login could not see other sessions.
- A view repaired from a drift finding stayed on the drift report. The tool's own
  tables were reported as drift.
- Applying a retention batch on a long history blocked every other writer.
- Archives still contained text that retention had removed.

## Known behavior: ordinary SQL errors need reconciliation

Fifteen common errors were run in Atomic migrations on SQL Server 2022. Thirteen
of them ended as `NeedsReconciliation`, for example an object that already exists,
a duplicate key, a failed conversion and `THROW`. SQL Server had rolled back
everything each time. Only `RAISERROR` and dropping a missing table ended as
`Failed`. Earlier builds do the same.

The runner uses `SET XACT_ABORT ON`, so the server ends the transaction on these
errors. The client then cannot tell a rollback from a script that committed by
itself, and holds the database until someone reviews it. This is the safe side,
but it makes a person review a change that left nothing behind. See
[migrations.md](../migrations.md#database-write-locking-and-transactions).

## Fleet load

One reviewed deployment to each of 40 databases on one SQL Server, all queued
together. The set includes one cancelled run, one failed check and one failed script.

| Workers | Slots per server | Finished after | Median execution |
|---|---|---|---|
| 2 | 2 | 7.6 s | 0.31 s |
| 4 | 2 (default) | 7.7 s | 0.70 s |
| 16 | 2 (default) | 7.2 s | 2.33 s |
| 4 | 4 | 5.7 s | 0.46 s |
| 8 | 8 | 4.2 s | 0.57 s |
| 16 | 16 | 4.7 s | 0.89 s |

`Deployment:MaxConcurrentTargetsPerServer` was the limit: more workers without more
slots only wait inside the run. These are single runs with tiny scripts, so they
show where the limit is, not what a real fleet will take. No service target is
derived from them. The operations report took 0.14 to 0.20 s.

## Retention on a long history

A synthetic store of 95.1 MiB with 5,000 runs, 15,000 scripts, 50,000 log lines,
10,000 query-history entries, 1,000 snapshots of 20 KB and 10,000 releases. Three
batches of the default size, before and after the change:

| Step | Before | After |
|---|---|---|
| Review a batch | 14.7–20.3 s | 0.29–0.54 s |
| Apply a batch | 13.6–17.6 s | 0.34–0.51 s |
| Longest wait of another writer | 17.6 s | 0.47 s |

Before and after selected the same records in 28 combinations of rules, users and
permissions. Removing everything eligible from a second history of 5,000 mixed runs
took 60 batches of at most 0.52 s. Active, failed and recoverable runs, referenced
releases, idempotency keys, pending Git payloads and other users' history remained.
A changed candidate was refused and nothing was removed. SQLite keeps the freed
space for reuse: that store was 128.8 MiB afterwards, 30.4 MiB of it free.

## Repeat the checks

Set `SQLDEPLOY_TEST_SQL_CONNECTION` to a disposable SQL Server whose login may
create databases, as described in the [runbook](p1.md#automated-tiers), and run
the .NET suite. Two sizes can be raised to the ones measured here:

- `SQLDEPLOY_TEST_FLEET=40` for the fleet load.
- `SQLDEPLOY_TEST_RETENTION_RUNS=5000` for retention.
