# Reusable rollouts and migration templates

On Pipelines, configure explicit migration versions and stage connections, then
open Saved rollout templates. Save a project name, typed parameter definitions
and migration dependencies. Values and credential secrets are excluded from the
saved definition. Templates are shared with project release authors, use revision
checks for edits, and cannot reference connections in another workspace.

Select a saved template to load its setup. Enter nonsecret parameter values and
create a reviewed pipeline. Every run freezes current SQL into one immutable
release and creates fresh target/profile/policy plans for every stage. The first
change stage awaits approval; later stages remain blocked until prior stages
succeed. Editing or deleting a template cannot change an existing run. Changed
definitions require saving and reviewing the new revision.

Supply an existing immutable release ID to promote the same artifact. Its
selection, parameter/dependency definitions, assertions, prerequisites and schema
preconditions must match the template. The selected release SQL is authoritative;
template names and source labels do not verify source provenance. Use a pinned
Git import when that provenance is required. Every target appears in one stage;
use another reviewed pipeline for a subsequent schema/data phase on the same
database. Credentials and current environment grants are checked on each run.

API: `GET/POST /api/templates`, `PUT/DELETE /api/templates/{id}` with the current
revision, and `POST /api/templates/{id}/runs` with revision, parameters, optional
profile selections and optional release ID. A run supports `Idempotency-Key`;
reuse it with identical inputs after uncertain responses. A saved revision is
metadata and never grants execution or approval permission.

## Expand, backfill, contract

On Migration Scripts, open Expand, backfill and contract templates. Generate a
draft, read its SQL and warnings, then save and deploy through the normal review
path. Select the template database engine before generating. PostgreSQL uses native quoted names and types; MySQL targets the selected database and produces External-mode DDL. Generation writes no database data. The supported generator uses simple
schema/table/column identifiers; broader SQL changes can use a manually authored
and reviewed migration.

* Expand adds a nullable column of a supported type. Its Down drops that column,
  including data copied into it. Deploy compatible readers/writers before copying
  data, and review dependencies before any rollback.
* Backfill copies one source column into a matching nullable destination,
  preserving existing non-NULL destination values. It requires an ordinary table
  and a nonnullable integer key with an unfiltered, unique, single-column index.
  Temporal/memory-optimized tables, generated destinations and unsupported types
  are rejected by SQL preconditions.
* Contract drops the retired column after application compatibility and data
  checks. It has no automatic Down. Independently verify recovery backups and
  application dependencies before approval.

Backfill uses External transaction mode. Each chunk commits the updates and its
checkpoint together (`dbo.__sql_deploy_backfills` on SQL Server, `public.__sql_deploy_backfills` on PostgreSQL, or `__sql_deploy_backfills` in MySQL’s selected database). The deployment database lock and native checkpoint-row locks serialize reviewed operations; MySQL requires InnoDB and routine creation/execution privileges for its generated helper procedure. The stable ID is bound to a definition hash;
changing its table, columns, version or chunk size under the same ID is rejected.
The initial maximum key is fixed. Inserts above that ceiling are excluded; keep
keys stable and coordinate concurrent writes/inserts/deletes with the application.
This is a copy operation, not continuous synchronization or a consistent snapshot
of a changing source. Source NULLs stay NULL and still advance the checkpoint.

Use a separate release for each phase and SQL validation assertions for completion
and application invariants. Select Backfill checkpoints to inspect status, last
and ceiling keys and row counts using the selected authorized Query profile
(`GET /api/templates/backfills/{targetId}`). These counts contain no copied values.

A cancellation, timeout or process loss can leave committed chunks. Existing
execution receipts block blind retries. Inspect the target checkpoint and SQL
receipts, reconcile the interrupted run through the normal recovery workflow,
then submit the identical script in a new reviewed run. On MySQL, if interruption left the generated helper procedure behind, inspect it and remove it before resuming the unchanged script. It resumes after the last
committed key. A Completed checkpoint makes the script a no-op if the final
migration-history write had been interrupted. Never mark partial work as rolled
back. Never edit the SQL or reuse the ID for another data change.

Transaction simulation and automatic compensation are unavailable for this
backfill. Command timeout still bounds execution; choose chunk sizes and timeout
for a measured disposable sandbox. Local tests parse generated SQL with
[Microsoft ScriptDom](https://www.nuget.org/packages/Microsoft.SqlServer.TransactSql.ScriptDom/170.191.0)
and cover template scope, stale revisions and immutable typed stage plans. The
SQL integration check requires `SQLDEPLOY_TEST_SQL_CONNECTION`; absence of that
variable does not qualify real checkpoint/locking/recovery behavior; see the
[SQL Server 2022 results](qualification/sql-server-2022.md). Native template integration tests use `SQLDEPLOY_TEST_POSTGRES_CONNECTION` and `SQLDEPLOY_TEST_MYSQL_CONNECTION`; run with disposable databases.
