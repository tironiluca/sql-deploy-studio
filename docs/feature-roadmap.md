# SQL Deploy feature roadmap

Remaining work as of 20 October 2026.

This is the consolidated backlog for capabilities that are still missing or
partially implemented. Existing behavior and operating procedures are documented
in [workspaces.md](workspaces.md), [migrations.md](migrations.md),
[schema-polling.md](schema-polling.md), and the other topic guides. Existing
feature IDs are retained, with completed implementation work removed rather
than renumbering the remaining items. Code inspection does not establish that
deployment-environment checks have passed.

## Priorities and dependencies

Keep SQL Server, Windows authentication, and the existing React and ASP.NET Core
application as the foundation. Extend the current workspace, credential,
execution, and schema services.

P1 covers core usability, reviewed releases, and validation. P2 covers delivery
and operational expansion. P3 work depends on a demonstrated operating need.
The P0 execution controls (cancellation, pause, bounded output, and per-server
limits) are implemented; see [deployment.md](deployment.md) and
[best-practices.md](best-practices.md).

| Milestone | Remaining scope | Priority |
|---|---|---|
| M3 | Deployment-environment qualification for reviewed releases and rollout controls | P1 |
| M4 | Data synchronization, Git release delivery, automation, clone lifecycle, and polling gaps | P2; polling integrity gaps are P1 |
| M5 | Operations qualification and conditional scaling | P2/P3 |

The execution journal and run controls support M3. Reviewed releases
and validation are prerequisites for automated promotion, generated data
changes, and remediation releases. M1 connection improvements can proceed
independently while preserving current authorization boundaries.

## M1 Workspace implementation

F07 reviewed ownership transfers and offboarding are implemented; see
[workspaces.md](workspaces.md#ownership-transfers-and-offboarding). Transfers
preserve historical scopes, revoke credential/background grants and pause jobs.
Account and membership removal require an expiring impact review, including
last-administrator protection and stale-resource checks.

F03 Windows group mappings and environment action grants are implemented; see
[workspaces.md](workspaces.md#windows-groups-and-environment-action-grants). Real
AD/Negotiate qualification remains outstanding. F04 connection grouping and entry-owned colors are implemented; see
[workspaces.md](workspaces.md#connection-groups-and-header-colors). F05 explicit entry
selection and declared credential lifecycle status are also implemented.

F06 typed saved-query parameters, personal/project snippets and account comparison
presets are implemented; see
[workspaces.md](workspaces.md#typed-query-parameters-and-comparison-presets).
Data values are bound separately from quoted identifiers, unresolved placeholders
are rejected and entered values are excluded from saved assets and history.
F04 to F06 were [tested on the real engines](qualification/sql-server-2022.md). Personal notification preferences remain part of F27's scoped routing.

## M3 Reviewed releases and deployment validation

F12–F17 implementation is complete. F17 adds reviewed canary cohorts, durable
observation, bounded batches, pause/release and stop thresholds; see
[deployment.md](deployment.md#canary-and-progressive-rollout). Environment
qualification remains in the verification table below.

F16 environment policies are implemented with bound approver quorums, expiry,
windows, freezes and reviewed release exceptions; see
[migrations.md](migrations.md#environment-policies). F15 SQL validation gates and scoped evidence are implemented; see
[migrations.md](migrations.md#sql-validation-gates). F12 immutable bundles and F13 reviewed plans freeze new deployment and
pipeline requests; see
[migrations.md](migrations.md#immutable-release-bundles). Execution and preview
use the same artifact, and every pipeline stage references the same release. Bind approval to the immutable release and plan revision,
target set, credential bindings, policy version, and validation definitions.
Resolve empty migration selections into a concrete reviewed set. Changed inputs
require replanning and approval.

Recheck expected history at execution and use scoped preconditions for
out-of-band schema changes. Declare schema capture scope and comparison rules
so unrelated catalog changes do not invalidate a plan accidentally.

Start assertions with a scalar satisfying a typed comparison or a query expected
to return no rows. Record timeout, SQL error, unexpected result shape, and
truncated evidence distinctly. Use authorized database profiles with suitable
permissions. Failed prechecks block SQL; failed postchecks block later pipeline
stages and expose recovery actions. Automatic compensation requires an explicit
reviewed policy for a reversible release.

Acceptance: editing or deleting a draft after approval cannot alter executed
SQL; environments promote the same release artifact; stale plans require
review; failed postchecks prevent promotion; evidence links the release, plan,
target, assertion, and execution attempt. Sandbox Up/Down verification remains
a separate qualification step.

## M4 Data management and delivery integration

| ID | Remaining feature | Concrete result |
|---|---|---|
| F31 | Schema exporter qualification | Compare exporters on the same representative database and record coverage, stability and unattended-authentication evidence. |

F18 reference-data comparison and reviewed migration generation are implemented;
see [reference-data.md](reference-data.md). Declared keys, supported types,
NULL/string rules, ignored columns and identity behavior are explicit. Encrypted
bounded previews bind profile revisions and reject stale data; deletes require
selection. Generated atomic Up/Down scripts recheck destination metadata and
compared rows under a table lock. It was [tested on SQL Server 2022](qualification/sql-server-2022.md).

F19 pinned Git release imports and durable review-branch/draft PR publishing are
implemented; see [git-releases.md](git-releases.md). Imported artifacts use the
same freezing/planning/approval path, and retryable publishing preserves its
original SQL payload, base and branch. Import, publishing and recovery were
[tested against a local Git host](qualification/sql-server-2022.md#git-host-for-23-and-28).
A run with a real repository and a scoped token is pending.

F20 scoped CI identities, idempotent release/plan/deployment submission, status
polling and evidence exports are implemented; see [automation.md](automation.md).
Service scopes preserve environment authorization and human approval. Atomic
idempotency prevents duplicate persisted requests, including concurrent retries.
PowerShell, Azure Pipelines, GitHub Actions and Postman examples exclude
credentials. The GitHub Actions script runs against SQL Server in the tests. Real
host authentication qualification remains outstanding.

F21 project rollout definitions and expand/backfill/contract migration templates
are implemented; see [templates.md](templates.md). Runs freeze typed parameters,
dependencies and fresh reviewed stage plans. External backfill chunks commit data
and a hash-bound target checkpoint together; interrupted work requires receipt
reconciliation before an identical reviewed script resumes. Checkpoints,
cancellation and recovery were [tested on SQL Server 2022](qualification/sql-server-2022.md).

F22 durable clone jobs, typed subsets, source-side masks, physical-database
quarantine, cancellation, expiry and ownership-checked cleanup are implemented;
see [sandboxes.md](sandboxes.md). Constraint verification gates availability;
interrupted/failed work stays quarantined. Unsupported external/dynamic schema
references fail closed. The lifecycle was [tested on SQL Server 2022](qualification/sql-server-2022.md);
a representative schema remains outstanding.

F23 append-only comments, advisory reviewer decisions, HTTPS ticket links and
release notes are implemented; see [release-records.md](release-records.md).
Records bind release/plan hashes and preserve execution approval controls.
Scoped exports join review records with artifacts, approvals, outcomes and
validation evidence and identify bounded collection truncation.

Acceptance: pinned Git and interactive releases use the same policies; repeated
CI submissions are idempotent; stale data previews are rejected; failed masking
cannot expose unsanitized rows; interrupted clone jobs have recoverable status.

### Remaining schema-polling requirements (F31)

Task-scope baselines, immutable claimed options, bounded transient capture
retries, secret redaction, and credential-guide alignment are implemented; see
[schema-polling.md](schema-polling.md). Local Git fixture tests cover unchanged
exports, scope revisions, retry exclusion, immutable payloads/messages, and
credential redaction. The hosted worker was also
[tested over HTTPS with live databases](qualification/sql-server-2022.md#git-host-for-23-and-28).

SqlPackage and the in-process reader were compared on the same synthetic database;
see the [exporter decision](schema-polling.md#exporter-decision). Still required:
repeat the comparison on a representative database with the intended unattended
authentication.

## M5 Operations and investigation

| ID | Remaining feature | Concrete result |
|---|---|---|
| F30 | Conditional scaling and platform extensions | Shared polling, repository/branch and server-slot claims for processes on one host are implemented. Remote workers, another metadata store, external secret providers, and additional sign-in providers follow when justified. |

F27 personal/project subscriptions, an in-app inbox, transactional notification
outboxes, persisted delivery attempts, retry budgets and deduplication are
implemented; see [notifications.md](notifications.md). Delivery and inbox reads
recheck resource/environment visibility. Legacy channels also use durable
attempts and receive Legacy activity only. Persistent log cursors support
authorized replay and reconnect; external delivery remains at least once.
Delivery was [tested through real SMTP and HTTPS receivers](qualification/sql-server-2022.md).
Teams, Slack, a mail provider and the intended host remain outstanding.

F28 recorded queue entry/claim and validation timings, attempt correlations,
scoped operational summaries, host queue sampling and .NET metrics/spans are
implemented; see [operations.md](operations.md). Bounded labels exclude secrets
and payloads, missing historical timings remain unknown, and host samples do not
assert individual worker liveness. A [40-database load](qualification/sql-server-2022.md#fleet-load)
was measured. Real fleet targets and collector/IIS qualification remain outstanding.

F24 personal/project dashboard summaries and optional explicit-profile health
probes are implemented; see [dashboard.md](dashboard.md). Stored views preserve
workspace, environment and personal-profile visibility. Probe statuses distinguish
credential/permission failures from connectivity, with stale-result indicators.

F25 scoped baseline policies, immutable observations, expiring acknowledgements
and exact-finding exceptions/revocation are implemented; see
[drift-policies.md](drift-policies.md). Remediation drafts use the comparison
engine, recheck stale schema and freeze observed hashes into release expectations.
Planning and execution preserve those preconditions and normal approval rules.
Drift, exceptions and remediation were [tested on SQL Server 2022](qualification/sql-server-2022.md).

F26 scoped static dependency/impact graphs, approximate row/size hints, optional
blocking samples and retained migration durations are implemented; see
[impact.md](impact.md). Missing/external references, bounds and incomplete dynamic
SQL coverage are explicit. Private encrypted reports recheck environment access.
Catalog and DMV reads were [tested on SQL Server 2022](qualification/sql-server-2022.md);
a representative schema remains outstanding.

F29 encrypted metadata, migration and key backups, append-only recovery
rehearsal evidence, offline restore into a quarantined recovery hold, separate
reviewed retention for captured SQL, logs, query history, snapshots and release
artifacts, and operator-reported external backup receipts are implemented; see
[backup-retention.md](backup-retention.md). Retention keeps active, failed and
recoverable runs, referenced artifacts, idempotency keys and pending Git
payloads; applying a batch rechecks the exact reviewed candidates. Audit APIs
remain append-only; stronger tamper evidence requires a separately controlled
store. A rehearsal verifies archive integrity and credential decryption only; no
SQL Server restore is performed, and external receipts are not independently
verified. Retention was [measured on a synthetic history of 5,000 runs](qualification/sql-server-2022.md#retention-on-a-long-history).
Intended-host restore qualification remains outstanding.

For F30, `Coordination:SharedStore` adds store-side claims for polling tasks,
polling runs, repository branches and per-server execution slots, so several API
processes on one host can share a store. It is off by default. Database write
locking is unchanged. [deployment.md](deployment.md#running-more-than-one-api-process)
lists what still applies to each process. SQLite keeps this to one host; processes
on several hosts need another metadata store.

## Delivery order

1. Add reviewed data changes, Git release sources, automation, templates, and
   clone lifecycle work on the implemented release/plan/validation path.
2. Expand scoped notifications, dashboards, drift policies, and operational
   tooling; introduce F30 platform extensions only when needed.
3. Complete the SQL Server, Windows host, exporter, and recovery qualification
   below before considering the deployment environment verified.

## Outstanding verification and release evidence

Existing tests and implementation are inputs to these checks. The following
evidence is still needed for new features and deployment readiness:

| Area | Required evidence |
|---|---|
| Hosting and access | Verify real Windows/AD and Negotiate behavior in the intended host, project/group changes, environment grants, profile selection, and access revocation across REST, MCP, background jobs, exports, and live/replayed events. |
| Connections | [Tested on SQL Server, PostgreSQL and MySQL](qualification/sql-server-2022.md): grouping, entries of one target with their own login and color, expired and revoked credentials, a second person, and readable headers in both themes and on phones. Nothing engine-specific is known to be open. |
| Reusable assets | [Tested on SQL Server](qualification/sql-server-2022.md): exact values of every type, NULL, quoted identifiers, refused input, roles, preset persistence and value exclusion. Nothing engine-specific is known to be open. |
| Execution controls | Automated runs on a SQL Server cover bounded output, per-server slots across databases, and mid-command and between-migration cancellation. Still needed on a disposable representative target: hard process termination around SQL commit, pause and cancel through the intended IIS host, server limits under real fleet load, and reconciliation before rerun. |
| Reproducibility | Draft edits/deletion after approval, changed profile/policy bindings, stale history, and promotion of the same immutable release. |
| Validation | Typed scalar and zero-row assertions, timeout/error/result-shape failures, bounded evidence, and blocked downstream stages after a failed postcheck. |
| Polling | Exporter comparison on a representative database, a remote repository with real credentials, and several processes under IIS before `Coordination:SharedStore` is used there. |
| Data and operations | Stale data previews, masking failure quarantine, clone cleanup, durable notification retries/deduplication, and authorized reconnect replay. |
| Recovery and retention | Local API tests cover the encrypted archive format, wrong-passphrase, tamper, traversal and non-empty-destination rejection, key and migration recovery, restore quarantine and hold release, platform-administrator authorization, and retention protection of recoverable runs, references, idempotency keys and other users' history. Still needed: an offline restore on the intended IIS host with its app pool identity, ACLs and key handling; restoring an archive taken by an earlier build; archive size against the real metadata store; and a retention run against a copy of real history. |

Use the existing .NET, TypeScript, unit, build, and browser checks relevant to
each implementation slice. The [P1 qualification runbook](qualification/p1.md)
links the eleven P1 issues to automated tests and intended-host procedures. SQL
Server integration tests report explicit skips without
`SQLDEPLOY_TEST_SQL_CONNECTION`. The isolated LocalDB qualification tier requires
actual executed passing tests, not skipped cases. Verify actual database boundaries
on a disposable representative target and record the result; LocalDB does not
establish intended-host authentication, network or fleet recovery behavior.

Track queue wait, approval wait, validation failures, cancellation outcomes,
recovery actions, and notification delivery failures. Set numerical service
targets after measuring the real fleet.

## Later scope requiring a concrete need

Five areas of the conditional work below and in F30 are deferred. The
[decisions](platform-decisions.md) record the evidence, the options and the
conditions for reopening each area.

Revisit server-level objects, permission and SQL Agent job comparison,
and specialized SQL Server features. PostgreSQL and MySQL support native
connections, queries and deployments; see the [engine compatibility matrix](multi-engine.md)
for supported operations, dialect-specific transaction boundaries and recovery
limitations. Representative environment qualification remains outstanding. Consider application health probes after SQL validation gates.
Optional AI explanations may summarize diffs or propose drafts through the same
release and approval controls. Multi-tenant hosting and large distributed
deployments remain conditional platform work.
