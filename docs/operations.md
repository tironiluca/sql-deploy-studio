# Operational telemetry

Dashboard → **Operational timings and worker queues** reads stored metadata for
the selected workspace. Query permission and visibility of every original/current
target environment in each included run are required. Loading the view never
opens SQL Server connections. Choose a 1–168 hour window.

The report includes current/recent deployment states, active/expired deployment
claims, cancellation requests/outcomes, unresolved and reconciled recovery,
validation outcomes/durations, personal notification delivery states, and target
failure rates. Failure rate is Failed / (Succeeded + Failed + RolledBack).
RolledBack and unresolved outcomes are reported separately. This is a terminal
outcome ratio, not an estimate of application availability.

Queue entry is recorded when a request becomes Queued, including release from a
schedule or progressive rollout. Claiming work persists elapsed queue wait and a
32-character correlation ID with its execution attempt. Approval wait starts
when PendingApproval is entered. Execution duration uses attempt start/finish;
validation duration includes the assertion evaluation. Intentional scheduling,
blocked stages and approval wait are excluded from queue time. Older records
without the required timestamps remain unavailable; migration does not invent
historical measurements. Percentiles use the nearest rank over recorded,
nonnegative finite samples.

The window includes currently active/waiting deployments even if created before
its start. Collections are bounded to 1,000 candidate deployments, 5,000 attempts,
target outcomes and checks, 1,000 personal deliveries and 200 correlation rows.
Truncation is explicit and restricted runs are excluded. A narrow window helps
investigate busy workspaces; these summaries do not replace execution evidence.

## Collection and correlation

The built-in .NET Meter and ActivitySource are named `SqlDeploy.Operations`.
Host-side diagnostic or OpenTelemetry collection can subscribe without changing
the release/execution path. No external exporter or destination is enabled by
default. Histograms observe events while the collector is attached; they are
not reconstructed after a restart. Stored report timings remain available.

| Instrument | Unit / labels |
|---|---|
| `sql_deploy.queue.wait` | milliseconds, no resource labels |
| `sql_deploy.approval.wait` | milliseconds, no resource labels |
| `sql_deploy.execution.duration` | milliseconds, bounded outcome |
| `sql_deploy.validation.duration` | milliseconds, Pre/Post/Other and bounded outcome |
| `sql_deploy.queue.depth` | work count, fixed worker kind |
| `sql_deploy.worker.active` | active work count, fixed worker kind |
| `sql_deploy.worker.expired_claims` | expired claim count where lease evidence exists |
| `sql_deploy.approval.pending` | pending request count |
| `sql_deploy.notification.failed` | current failed delivery count |
| `sql_deploy.telemetry.sample_age` | seconds since last successful host metadata sample; -1 before the first |

The host sampler reads metadata every 15 seconds. Queue gauges include deployment,
polling, Git publishing, sandbox and notification work. A recent sample establishes
sampler freshness, not individual worker-loop health. Expired claims identify
lease evidence; absent lease evidence is null/omitted, not zero or healthy.
Polling reports expired claims only with `Coordination:SharedStore` enabled: the
value counts active runs whose owner no longer holds a live claim. Git publishing
records no lease expiry. Collector failures can make samples stale; inspect
sample age before using queue counts.

Execution spans carry deployment/attempt IDs and inherit the attempt's stored
correlation ID as their trace ID when an ActivitySource listener is attached.
The attempt API and joined evidence export retain that correlation ID. HTTP
responses include `X-SqlDeploy-Correlation` for the request's trace ID; HTTP and
later background execution have distinct lifetimes.

Metric labels contain no workspace, user, target, server, database, repository or
assertion names/IDs. Traces contain only operation and deployment/attempt IDs.
SQL, validation evidence, result rows, parameters, connection strings, credentials,
notification destinations and native errors are excluded. Metrics/trace export
belongs under host administration with its own access and retention controls.

## APIs and qualification

GET `/api/operations?hours=24` returns the scoped report. GET
`/api/operations/host` requires the platform CanAdminister policy and returns only
the host sample, freshness and coverage. The report is current-workspace scoped,
even when the surrounding dashboard displays all accessible workspaces.

Local tests cover queue timing, persisted correlations, statistics, bounded metric
labels, span correlation, role/environment revocation and the browser view.
A [40-database load](qualification/sql-server-2022.md#fleet-load) shows how workers and
per-server slots interact. Measure the intended fleet and qualify the chosen collector and IIS/AD host
before setting numerical service targets. No real-fleet latency or availability
target is claimed from local fixtures.
