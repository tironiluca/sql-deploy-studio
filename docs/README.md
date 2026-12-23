# SQL Deploy — Documentation

SQL Deploy Studio is an open-source database deployment and management tool
for SQL Server, PostgreSQL and MySQL. It provides reviewed migration plans,
native SQL queries, schema and data comparison, fleet drift reporting, and
deployment evidence. Execution and comparison stay on a single engine.

This folder collects topic-based docs that go deeper than the root
[README.md](../README.md) quick start.

| Doc | Covers |
|---|---|
| [Public website and demo](public-demo.md) | The application on sample databases in the browser, local development and GitHub Pages publishing |
| [features.md](features.md) | Detailed feature reference |
| [First migration](../examples/getting-started/) | Disposable database exercise for all three engines |
| [multi-engine.md](multi-engine.md) | Engine compatibility, native dialect limits, and testing |
| [backup-retention.md](backup-retention.md) | Encrypted application backups, key recovery rehearsal, offline restore holds, reviewed retention and external backup receipts |
| [operations.md](operations.md) | Scoped operational timings, worker queues and payload-free .NET metrics |
| [impact.md](impact.md) | Scoped dependency graphs, size hints and private blocking/duration evidence |
| [overview.md](overview.md) | What the system does, its components, and how a deployment flows end to end |
| [deployment.md](deployment.md) | How to run it locally and things to change before running it anywhere shared |
| [iis-hosting.md](iis-hosting.md) | Running the API directly on Windows Server under IIS, as an alternative to Docker |
| [migrations.md](migrations.md) | The `.sql` migration file format, versioning, hashing, and rollback semantics |
| [api-reference.md](api-reference.md) | REST endpoints and the SignalR live-log hub |
| [security.md](security.md) | Encryption of stored connection strings, key management, and known gaps |
| [workspaces.md](workspaces.md) | Personal and project workspaces, credential profiles, membership, account preferences, and the legacy migration runbook |
| [best-practices.md](best-practices.md) | Operational guidance and gotchas learned from reading the implementation |
| [schema-polling.md](schema-polling.md) | Scheduled schema capture and Git publishing setup, and out-of-band change detection |
| [fleet.md](fleet.md) | The Fleet tab: migration status matrix, drift from a baseline snapshot, and sandbox Up/Down verification |
| [reference-data.md](reference-data.md) | Keyed reference-data comparison, explicit deletes, stale-data checks, and reviewed Up/Down data migrations |
| [git-releases.md](git-releases.md) | Pinned executable Git release sources, frozen migration review branches and draft pull requests |
| [automation.md](automation.md) | Scoped CI service identities, idempotent release/plan/deployment submissions, polling and evidence |
| [templates.md](templates.md) | Saved project rollout definitions, typed dependencies and expand/backfill/contract migration drafts |
| [sandboxes.md](sandboxes.md) | Durable clone jobs, typed row subsets, masks, quarantine, cancellation, expiry and cleanup |
| [release-records.md](release-records.md) | Append-only team review, advisory decisions, ticket links, notes and joined release evidence |
| [dashboard.md](dashboard.md) | Scoped personal/project dashboard summaries and explicitly requested profile health probes |
| [drift-policies.md](drift-policies.md) | Declared environment baselines, exact expiring decisions and reviewed remediation releases |
| [notifications.md](notifications.md) | Teams/Slack/webhook and email alerts: events, configuration and delivery behaviour |
| [P1 qualification runbook](qualification/p1.md) | Automated SQL Server checks, intended-host acceptance procedures and redacted evidence |
| [SQL Server results, December 2026](qualification/sql-server-2022.md) | What was tested on real engines, defects found, and fleet and retention measurements |
| [platform-decisions.md](platform-decisions.md) | Decisions to defer scaling, secret providers, sign-in, server objects and AI, and when to reopen them |
| [feature-roadmap.md](feature-roadmap.md) | Remaining implementation work: ownership transfers, data synchronization, delivery integration, schema polling qualification, and operations |
| [openapi.json](openapi.json) | Generated OpenAPI spec (import into Postman/Insomnia, or view via Swagger UI in dev) |

## At a glance

- **API**: ASP.NET Core 10, `api/` — REST controllers + a SignalR hub, SQLite for its
  own bookkeeping (targets, deployments), Microsoft.Data.SqlClient, Npgsql and MySqlConnector to talk to native
  target engines.
- **Web**: React + Vite + TypeScript, `web/`, served by nginx which also
  reverse-proxies `/api` and `/hubs` to the API container.
- **Orchestration**: `docker-compose.yml` — SQL Server (dev), API, Web.
