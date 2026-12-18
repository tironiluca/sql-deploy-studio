# What SQL Deploy Does

SQL Deploy applies versioned SQL migration files to one or more SQL Server
"targets" (databases), tracks which versions have been applied to each
target, and can roll back to a previous version. It's built for the case
where you have several environments/customers/regions running the same
schema and want to push a migration to all of them in one action, with a
safety net if some of them fail.

## Components

```
web (React/Vite, nginx)  →  api (ASP.NET Core 10)  →  target SQL Server(s)
                                    │
                                    └─ SQLite (app.db) — targets, deployment records
                                    └─ SignalR hub /hubs/logs — live log stream
```

- **api/Controllers** — HTTP surface: manage targets and migration files, start deployments.
- **api/Services**
  - `MigrationParser` — reads `*.sql` files from the migrations folder and splits each into an Up/Down block by convention comments.
  - `MigrationRunner` — decides which migrations are pending for a target, applies/rolls back, and records history in a `dbo.__schema_migrations` table it creates **on the target database**.
  - `SqlExecutor` — actually runs a batch of SQL against a target, with dry-run variants.
  - `CryptoService` — encrypts/decrypts target connection strings at rest (AES-256-GCM).
  - `DeploymentService` — orchestrates a deployment across all selected targets in parallel, publishes live log events, persists per-target status/logs for history (via `DeploymentWriteQueue`), and performs compensating rollback on partial failure.
  - `DeploymentSchedulerWorker` — a background service that starts approved deployments whose scheduled start time has arrived (see [Scheduled deployments](#scheduled-deployments)).
  - `MigrationLinter` — advisory static checks over a migration script, shown on the Deploy page and in the approval preview ([migrations.md](migrations.md#static-checks)).
  - `MigrationStatusService`, `SchemaDriftService`, `MigrationVerifyService` — the read-only fleet status and drift views and the sandbox Up/Down round-trip check ([fleet.md](fleet.md)).
  - `NotificationService` — fire-and-forget alerts to a chat webhook and/or email ([notifications.md](notifications.md)).
  - `OutOfBandDetector` — tells Git Sync whether a schema change could have come from a SQL Deploy deployment ([schema-polling.md](schema-polling.md#out-of-band-changes)).
- **api/Persistence/AppDbContext** — EF Core over SQLite, local to the API container. Stores `Target` rows (name, tags, encrypted connection string), `Deployment` rows (mode, targets, status, approval fields), `DeploymentPipeline` rows (a staged rollout's shared label — its stages are just `Deployment` rows with `PipelineId`/`StageIndex` set), and `SchemaSnapshot` rows (a captured schema dump plus environment/description metadata). This is the app's *own* bookkeeping database, separate from the SQL Server targets it deploys to.
- **web/** — Available Connections (register/list connections), Deploy (upload/preview migrations, choose connections + mode, watch live logs), Approvals (pending deployment decisions), Pipelines (define a multi-stage Dev→QA→Prod-style rollout), Import JSON (bulk-register connections from a connection-strings JSON blob), History (persisted deployment/pipeline history), Fleet (migration status matrix, schema drift, Up/Down verification), Query (run a read-only query across selected connections in parallel), Schema Compare (diff two schemas), and Schema Snapshots (capture and version a schema dump for later compare/deploy).

## In-app manual

The **Manual** button in the page header opens a side panel that explains how to operate the
section you are on: what it is for, the steps in order, and what is easy to miss. The
**Section** list in the panel switches to any other section or to *Getting started*. The text
lives in `web/src/manual.ts`, one topic per navigation item; a unit test fails when a
navigation item has no topic, so add one when you add a page.

## Scheduled deployments

An `Apply` or `Rollback` can carry a `ScheduledForUtc` start time. Approval is unchanged: the
request is `PendingApproval` and an approver still has to approve it. If the time is still in
the future at approval, the deployment moves to `Scheduled` instead of `Queued`. The
`DeploymentSchedulerWorker` checks every 15 seconds and claims each due deployment with a
single conditional update (`Scheduled` → `Queued`), so a concurrent cancel and the worker can
never both win, then starts it exactly like an immediate approval. A pending, scheduled or
queued request can be withdrawn with `POST /api/deployments/{id}/cancel`; a running one
can be asked to stop, paused or resumed (see [api-reference.md](api-reference.md)). A scheduled deployment that
is more than `Deployment:ScheduleGraceMinutes` (default 30) late — the service was down at its
start time — is cancelled instead of run late, with a notification. Scheduled requests are
persisted, so they survive a restart.

## Fleet, drift and verification

The **Fleet** tab shows a connection-by-migration matrix read from each target's
`dbo.__schema_migrations` (Applied / Pending / Drifted / Orphaned), a drift report that
compares every connection with a baseline snapshot, and a sandbox check that applies a
migration and its Down script on a connection tagged `SCRATCH`/`SANDBOX`/`VERIFY` and
compares the schema before and after. See [fleet.md](fleet.md).

## Notifications

Approval requests, finished Apply/Rollback runs, cancellations, Git Sync failures and
out-of-band schema changes can be pushed to a Teams/Slack/generic webhook and/or an SMTP
mailbox. They are optional, configured on the server, and never block the work they report on.
See [notifications.md](notifications.md).

## Schema snapshots

A `SchemaSnapshot` is a versioned, point-in-time capture of a target's
schema: the same catalog read `SchemaCompareService` uses for a live
compare, JSON-serialized and stored with an environment tag, optional
description, and who/when captured it (`api/Controllers/SchemaSnapshotsController.cs`).
Once stored, a snapshot can stand in for either side of a schema
compare/update-script request instead of a live connection — each side of
`POST /api/schema-compare`/`.../script` names either a `targetId` or a
`snapshotId` (`SchemaEndpointRequest`), and `SchemaCompareController`
resolves either into the same in-memory shape before diffing. Comparing a
snapshot against an empty target and building an update script from that
comparison produces a full create script, so a stored snapshot doubles as a
starting point for provisioning a new database. Data (row-level) snapshots
are not captured yet — only schema.

## Staged rollout (Pipelines)

A `DeploymentPipeline` is just a label plus an ordered set of `Deployment`
rows (`PipelineId` + `StageIndex` on each). Creating one via
`POST /api/pipelines` starts stage 0 exactly like a standalone deployment
would and leaves every later stage `Blocked`. When `DeploymentService`
finishes a deployment that belongs to a pipeline, it commits the terminal
state and the decision to unblock the next stage (on success) or cancel
every remaining `Blocked` stage (on failure) in one metadata transaction
through `DeploymentService.FinishAsync`. A rejected stage
is handled the same way, directly in `DeploymentsController.Reject`, since
a rejection never reaches `RunAsync`.

## How a deployment runs

1. UI calls `POST /api/deployments` with a mode (`Apply`, `DryRunCompile`, `DryRunTransaction`, `Rollback`), a list of target IDs, and (for `Rollback`) a `toVersion`.
2. The controller persists a `Deployment` row and returns immediately with a `deploymentId` and its status. `Apply`/`Rollback` come back `PendingApproval` and go no further until `POST /api/deployments/{id}/approve` (and, if they carry a future `scheduledForUtc`, until that time as well); `DryRunCompile`/`DryRunTransaction` come back `Queued` and start right away. A hosted worker finds persisted queued jobs, claims each atomically, and records an execution attempt with a renewable lease. No deployment work runs in a request-owned `Task.Run`. Interrupted or expired attempts require reconciliation and never retry automatically; see [deployment worker operation](deployment.md#configuration).
3. `DeploymentService` runs the deployment **concurrently across all targets** via `MigrationRunner`, remembering for each target which migration versions that run actually applied (for compensating rollback later).
4. `MigrationRunner` acquires the physical database write lock, verifies recorded hashes, and selects pending or recorded rollback versions. Atomic migration SQL and its history row commit on one connection and transaction. Compile checks do not initialize history; External mode is explicit and requires reconciliation after uncertain outcomes.
5. `SqlExecutor` splits scripts on `GO` and uses the runner's connection and transaction. Compile checks use `SET NOEXEC ON`; transaction simulation rolls back all selected Atomic scripts together. Migration commands and lock waits have configurable time limits.
6. Every step publishes a `log` event over SignalR (`/hubs/logs`) tagged with `deploymentId`/`targetId`/`level`/`message`; the Deploy page subscribes and appends them live.
7. If mode is `Apply` and **some but not all** targets failed, the service automatically undoes, on every target that *did* succeed, exactly the migrations this run applied there, newest first, by running their Down scripts (the "compensating rollback"). This keeps a multi-target Apply all-or-nothing in effect, even though each target's statements aren't in one distributed transaction. It works from the recorded list of applied versions, never from version ordering, and checks that every Down script exists before running any. A target the run changed nothing on (everything was already applied) is left `Succeeded` with a "Nothing to roll back" note; a target whose rollback can't run is marked `Failed` with the reason and the versions that are still applied.

## Authentication

Every endpoint above, and the SignalR hub, requires an authenticated
Windows identity (`Microsoft.AspNetCore.Authentication.Negotiate`, wired as
a global fallback policy in `Program.cs` rather than per-controller). That
real identity is what `RequestedBy`/`ApprovedBy`/`RejectedBy` record, and
it's what the approve endpoint checks to block self-approval. See
[security.md](security.md) for the NTLM/Kerberos distinction and its
implications for the Linux container this API ships in.

See [migrations.md](migrations.md) for the file format and versioning rules, and [security.md](security.md) for how target credentials are protected (and where they aren't).
