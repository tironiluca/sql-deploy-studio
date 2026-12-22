# How to Deploy SQL Deploy

This covers running the tool itself (not the migrations it applies to your
databases — see [migrations.md](migrations.md) for that).

## Local / dev, via Docker Compose

Copy `.env.example` to `.env`. Set `MSSQL_SA_PASSWORD` to a strong disposable
SQL Server password, `SQLDEPLOY_ENCRYPTION_KEY` to a stable base64-encoded random
32-byte key (generate with `openssl rand -base64 32`), and the required access
and administrator Windows group settings.

**Authentication limitation:** this Compose configuration is useful for
infrastructure development but is not a turnkey authenticated Linux installation.
The Linux API container cannot validate configured Windows group membership as
shipped. For an authenticated browser setup on Linux, use the [hosted OpenID
Connect build](android.md); on Windows, use [standalone](standalone.md) or
[IIS](iis-hosting.md). Do not disable authorization to work around this limitation.

```bash
docker compose up --build
```

This starts three services (`docker-compose.yml`):

| Service | Image/build | Port | Notes |
|---|---|---|---|
| `sqlserver` | `mcr.microsoft.com/mssql/server:2022-latest` | `14333:1433` | Dev SQL Server, password set with `MSSQL_SA_PASSWORD` |
| `api` | `./api` (ASP.NET Core 10) | `8080:8080` | Swagger UI at `/swagger` in dev |
| `web` | `./web` (Vite build served by nginx) | `5173:80` | nginx proxies `/api/*` and `/hubs/*` to `api:8080` |

Open the UI at `http://localhost:5173`. The API is reachable directly at
`http://localhost:8080` (Swagger only in `Development`).

An example target connection string pointing at the dev SQL Server container:

```
Server=sqlserver,1433;Database=master;User Id=sa;Password=<your-local-sql-password>;TrustServerCertificate=True;
```

## Configuration

Deployment dispatch uses the persisted `Queued` deployment row as its job. A hosted
worker claims it atomically and records an execution attempt before running SQL.
`Deployment:MaxConcurrentDeployments` defaults to 2 per process;
`Deployment:WorkerLeaseSeconds` defaults to 90 seconds, renewed every third of
that interval. Queued jobs survive restart even if the wakeup signal was lost.
History writes are awaited, and terminal deployment state and pipeline progression
commit together. The old process-local history-write channel is removed.

An expired execution lease or a legacy `Running` deployment without an attempt
is held as `NeedsReconciliation`. It does not retry, report success, or advance a
pipeline. **History → Recovery → Execution attempts** shows the persisted attempt timeline;
`GET /api/deployments/{id}/attempts` exposes the same scoped metadata. Review target
migration history, actual schema/data effects, and the captured SQL before
submitting another request. Do not clear this state by changing metadata while
an older SQL session might still be running. Target deletion and sharing remain
blocked while reconciliation is outstanding.

Worker leases protect application bookkeeping. Database-level write serialization
and Atomic migration accounting are described in [migrations.md](migrations.md#database-write-locking-and-transactions). A lease alone does not guarantee SQL executes once.
The durable migration-step journal and reconciliation workflow are described below.

Execution controls are persisted on the deployment, so they survive a restart:
a **cancellation** request is noticed within about a second by the worker holding
the attempt and stops the active command; a **pause** request is honored before
the next migration of each connection (the connection keeps its database write
lock and server slot while paused). A queued deployment can be cancelled before a
worker claims it. The final outcome is recorded from the step journal: `Cancelled`
when nothing committed, `PartiallyApplied` when migrations committed,
`NeedsReconciliation` when a command was interrupted mid-flight. Interrupted
work is never retried automatically.

| Setting | Where | Purpose |
|---|---|---|
| `SQLDEPLOY_ENCRYPTION_KEY` | env var on `api` | Base64, 32 raw bytes. AES-256-GCM key used to encrypt/decrypt stored target connection strings. **Must** be set and stable in any persistent environment — see [security.md](security.md). |
| `ConnectionStrings:AppDb` | `api/appsettings.json` | Where the API's own SQLite bookkeeping DB lives (`data/app.db`, relative to the content root — same on Docker and IIS). |
| `Crypto:KeyEnvVar` | `api/appsettings.json` | Name of the env var read for the encryption key (defaults to `SQLDEPLOY_ENCRYPTION_KEY`). |
| Migrations folder | `api/Migrations/` inside the container, mounted from `./api/Migrations` on the host | Where `.sql` migration files are read from and uploaded to. |
| Serilog file sink path | `api/appsettings.json`, `Serilog:WriteTo:File:Args:path` | `logs/api-.log`, relative to the content root (mounted to `./logs` on the host in Docker Compose). |
| `Deployment:MaxConcurrentTargets` | `api/appsettings.json` (default `10`) | Caps how many targets a single deployment runs against simultaneously — see [best-practices.md](best-practices.md). |
| `Deployment:MaxConcurrentTargetsPerServer` | `api/appsettings.json` (default `2`, range 1-100) | Caps simultaneous migration sessions per SQL Server across all deployments and aliases in this API process, or across every process sharing the store when `Coordination:SharedStore` is on - see [best-practices.md](best-practices.md). |
| `Coordination:SharedStore` | `api/appsettings.json` (default `false`) | Turns on store-side claims so several API processes on one host can share the store. See [Running more than one API process](#running-more-than-one-api-process). |
| `Coordination:LeaseSeconds` | `api/appsettings.json` (default `90`, range 15-3600) | How long a claim lasts without renewal. Work left by a stopped process is picked up after this time. |
| `Deployment:MaxOutputRowsPerStep`, `Deployment:MaxOutputCharactersPerStep`, `Deployment:MaxSqlLogEntries` | `api/appsettings.json` (defaults `1000`, `65536`, `5000`) | Bound the SQL output captured per migration step and stored per connection; truncation is reported in the log. |
| `Deployment:ScheduleGraceMinutes` | `api/appsettings.json` (default `30`) | How far past its scheduled start a deployment may still begin; later than this it is cancelled (service outage) or refused (late approval). |
| `Deployment:SchedulerIntervalSeconds` | `api/appsettings.json` (default `15`) | How often the scheduler looks for scheduled deployments that are due. |
| `Notifications:*` | env vars / `api/appsettings.json` | Optional chat webhook and email alerts. The webhook address and SMTP password are secrets: set `Notifications__WebhookUrl` / `Notifications__Smtp__Password` as environment variables. See [notifications.md](notifications.md). |
| `Verification:AllowedTags` | `api/appsettings.json` (default `SCRATCH`, `SANDBOX`, `VERIFY`) | Connection tags that mark a database as safe for **Verify migration** to apply and roll back migrations on — see [fleet.md](fleet.md). |

Persistent volumes, all already compose volumes:
- `./api/Migrations` — the migration files themselves.
- `./logs` — application logs.
- `./api/data` — `app.db` (SQLite), holding registered `Target`s and deployment history. Without this mount the API container's filesystem is ephemeral and that state is lost on recreation.

## Running more than one API process

Run one API process per store unless you have a reason not to. The default
configuration assumes it, and one process is the simplest way to operate the
tool.

`Coordination:SharedStore=true` lets several API processes **on the same host**
use one `app.db`. Set it to the same value in all of them, along with the same
`Deployment:MaxConcurrentTargetsPerServer`, encryption key and
`SchemaPolling:CheckoutDirectory`. Processes then share these claims through the
store:

| Claim | Effect |
|---|---|
| Polling task | A due task or run-now request is captured by one process. |
| Polling run | Only the owner can record the run's result. A starting process leaves runs with a live owner alone. |
| Repository and branch | One process at a time publishes to a branch. |
| SQL Server slot | `MaxConcurrentTargetsPerServer` counts migration sessions in every process. |

A claim lasts `Coordination:LeaseSeconds` and is renewed while the work runs. A
process that cannot renew its claim stops the work before another process can
take it over. Losing a server slot interrupts the running migration, which can
leave the step as `NeedsReconciliation`. When a process is killed, another one
returns its polling runs to the queue after the lease expires. Deployments,
clone jobs, notifications and Git deliveries were already claimed through the
store and need no extra setting.

Limits to know before enabling it:

- All processes must run on one host. SQLite does not support this over a
  network share, and lease expiry uses the host clock.
- `Deployment:MaxConcurrentDeployments` and `SchemaPolling:MaxConcurrentCaptures`
  still apply to each process, so the totals grow with the number of processes.
- Live log messages reach only browsers connected to the process that runs the
  deployment. Stored logs and results are complete; reload to see them.
- Migration files are edited under an in-process lock. Send workspace file
  changes and backup operations to one process.
- Processes waiting for a slot check for one a few times per second. The order
  is not strictly first come, first served.

SQLite allows one writer at a time. Adding processes gives you overlap during a
restart, or isolation between workers. It does not raise metadata write
throughput.

To go back to one process, stop all of them, turn the setting off and start one.
Startup then returns interrupted polling runs to the queue.

## Building the images standalone

```bash
# API
docker build -t sqldeploy-api ./api
docker run -p 127.0.0.1:8080:8080 -e SQLDEPLOY_ENCRYPTION_KEY -e Authorization__RequiredGroup -e Authorization__AdministratorGroup sqldeploy-api

# Web (expects the API reachable at /api and /hubs — usually fronted by the same nginx as in web/Dockerfile, or another reverse proxy)
docker build -t sqldeploy-web ./web
docker run -p 5173:80 sqldeploy-web
```

## Continuous integration

The root `azure-pipelines.yml` defines portable build validation for Azure DevOps.
Run the same checks locally with `dotnet test tests/SqlDeploy.Api.Tests/SqlDeploy.Api.Tests.csproj -c Release`
and `npm ci`, `npm run typecheck`, `npm test`, and `npm run build` from `web/`.

## Authentication

Shared hosting defaults to Windows Integrated Authentication and group
requirements. Windows/IIS uses the Windows access token to resolve group
membership; the existing Linux Compose container does not provide that token.
The optional hosted OpenID Connect mode supports authorized browsers on Windows,
Linux and Android via a single HTTPS origin. Standalone Windows uses a private
loopback session.

See [security.md](security.md), [workspaces.md](workspaces.md) and
[android.md](android.md) for authentication modes, project permissions, scoped
credential profiles and configuration.

## Migration step journal and recovery

Each deployment step records its target, execution attempt, Up or Down direction,
transaction mode, actual script hash, timestamps, and outcome. Its exact SQL is
captured before execution. Completed steps stay recorded when a later step on
that same target fails. Compensation includes those earlier committed steps.
Missing Down scripts produce `PartiallyApplied`; failed recovery produces
`RollbackFailed`. A rollback on one connection cannot hide a failed rollback
on another.

For real deployments, `dbo.__schema_migration_steps` is created on the target.
A Running marker is written before each SQL step. Atomic SQL, migration history,
and its Committed receipt share one transaction. A lost response can therefore
be reconciled from the SQL receipt without applying the migration again.
Unresolved Running markers block later SQL Deploy writes to the same physical
database, including writes through a different target alias. Deployment SQL
credentials need access to this bookkeeping table as well as migration history.

Use **History → Recovery → Migration step journal** to inspect outcomes and review a run.
`GET /api/deployments/{id}/steps` returns scoped evidence. Reconciliation requires
Query, Deploy, and Approve capabilities plus the configured approver AD group.
It checks the original server/database identity, operation ID, hashes, and
current migration history. An old receipt whose current history has changed
also requires an explicit manual review.
A mismatch cannot be acknowledged as an ordinary review.

`POST /api/deployments/{id}/reconcile` takes `notes` and optional
`acknowledgeUnknown: true`. A conclusive committed receipt restores the app's
step outcome. Without conclusive evidence, inspect actual data/schema effects
and repair migration history before explicitly acknowledging manual review.
Acknowledgement uses a write credential to clear the SQL-side hold; it does not
prove that SQL applied or rolled back. Review attempts and completed reviews
are audited. A reviewed original request never retries or promotes a pipeline;
create a new reviewed request using the reconciled database history instead.

Active worker leases prevent reconciliation. Unreviewed partial and failed
rollback runs also block new writes, target deletion, and ownership transfer.
Older interrupted runs without a step journal require explicit manual review.

Restoring an app-metadata backup that predates an interrupted run may leave SQL
receipts without their original app record. Recover matching metadata or use a
DBA-reviewed bookkeeping repair; do not discard unresolved SQL-side markers
without inspecting the actual migration effects. The managed offline restore in
[backup-retention.md](backup-retention.md) marks every queued, scheduled or running
request in the restored metadata `NeedsReconciliation` and holds startup until that
review is recorded.


## Canary and progressive rollout

Pipelines now includes a canary form using an immutable release with frozen
post-deployment SQL assertions. Select the full target set and a first cohort,
then preview the remaining connections in batches of 1–50. The API equivalent is
`POST /api/pipelines/progressive` with `releaseId`, `targetIds`, `canaryTargetIds`,
optional typed nonsecret `parameters`, `profileSelections`, and `settings`:
`batchSize`, `observationSeconds` (0–86400), `stopAfterFailures` (1–50), and
`pauseBetweenBatches`. At most 100 unique connections and 50 first-cohort
connections are supported. Target selection order determines later cohorts.

Every stage freezes the same release, the full cohort order, observation and
stop settings, and its own target plan, values, credentials and environment
policies. A progressive release must execute postchecks. Existing stage-based
pipelines can also supply `rollout` settings; their stages become the reviewed
cohorts. Progressive stages receive new plans together rather than reusing
plans from another pipeline. Editing cohort membership, order or settings
requires a fresh pipeline and approvals.

A cohort succeeds only after its SQL and validation complete. The next stage
then enters Observing with a persisted UTC deadline. The scheduler resumes the
wait after a restart and releases it for approval only after the deadline.
Observation is time for operator inspection; it does not run additional health
probes. No later-cohort SQL runs during this wait. Every cohort still requires
its environment's approval quorum and current grants before execution.

Enable manual release between cohorts to enter AwaitingRelease after observation.
Operators can also pause during observation; when its interval ends, that cohort
waits for manual release. In the pipeline detail, **Release cohort** returns it
to PendingApproval. The endpoint is
`POST /api/pipelines/{id}/stages/{deploymentId}/release`; it checks the preceding
successful stage and the immutable rollout binding, and cannot shorten an
unfinished observation. Releasing a cohort clears its observation pause and
does not approve SQL execution. Cancellation stops the waiting cohort and later
blocked stages, preserving earlier successes. Connection deletion, transfer,
Legacy import and account offboarding recognize these waiting states.

The failure threshold stops additional connections within the active cohort;
already-active SQL may finish. A failed SQL validation stops further target
admission immediately. Any failed cohort blocks all later cohorts regardless of
its threshold. Committed steps remain available for reviewed recovery; there is
no implicit compensation. Existing execution pause, cancellation, server limits,
policy windows, evidence and reconciliation checks apply to each batch.

Tests cover cohort construction, immutable bindings, persisted observation,
restart, pause/release, cancellation, changed plans and bounded admission. Real
SQL commit, host termination and fleet-load qualification remain the external
checks listed in the feature roadmap.
