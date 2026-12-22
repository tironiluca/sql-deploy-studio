# Migration File Format

Migrations live as `.sql` files in `api/Migrations/` (mounted from the host
in Docker Compose, or uploaded via the UI/API at runtime).

## File naming

`MigrationParser` derives a migration's **version** from the file name: the
substring before the first underscore.

```
0001_create_users.sql   →  version "0001"
```

The filename version remains the stable **migration ID** in deployment requests and
database history. Scripts can also have an editable **topic**, **version group**, and
non-negative integer **step**. Apply orders by topic, version group, numeric step,
then migration ID and filename. Text comparisons are ordinal. Without metadata,
ordering remains by migration ID; keep IDs the same width (`0001`, `0002`, … `0010`).
Rollback still selects recorded IDs above `toVersion` and undoes them in reverse
recorded application order. Compensating rollback reverses the completed steps.

Grouping metadata lives in `.sql-deploy-metadata.json` beside each workspace's SQL
files. Include this file in backups. Metadata edits preserve SQL, applied hashes,
and IDs; they change future execution order. Review pending deployments before
reordering scripts. Topic and version group allow 100 characters each; step ranges
from 0 to 2147483647. Existing scripts default to ungrouped, no version group, step 0.

## Up/Down blocks

For a reversible migration, include both markers, matched with a
case-insensitive regex:

```sql
-- +migrate Up
<statements that apply the change>

-- +migrate Down
<statements that undo the change>
```

Example (`api/Migrations/0001_create_users.sql`):

```sql
-- +migrate Up
IF OBJECT_ID('dbo.Users','U') IS NULL
BEGIN
  CREATE TABLE dbo.Users (
    Id INT IDENTITY(1,1) PRIMARY KEY,
    Email NVARCHAR(255) NOT NULL UNIQUE,
    CreatedAt DATETIME2 NOT NULL DEFAULT SYSUTCDATETIME()
  );
END

-- +migrate Down
IF OBJECT_ID('dbo.Users','U') IS NOT NULL
BEGIN
  DROP TABLE dbo.Users;
END
```

Everything between `-- +migrate Up` and `-- +migrate Down` becomes the Up
script; everything after `-- +migrate Down` to end-of-file becomes the Down
script.

A file with neither marker is also valid: its entire contents become the Up
script. This creates a one-way migration, so it cannot be rolled back. A file
with a Down marker but no Up marker is invalid and has an empty Up script.

### `GO` batch separators

`GO` is supported the way sqlcmd/SSMS support it. It is a client-tool directive,
not real T-SQL (the server rejects it with a syntax error), so `SqlExecutor`
cuts the Up (or Down) block on `GO` lines with `SqlBatchSplitter` and sends each
batch as its own `SqlCommand` on a single connection. That lets a script open
with `SET QUOTED_IDENTIFIER ON` / `GO` and then `CREATE OR ALTER FUNCTION`, which
must be the first statement in its batch.

- A separator is a line containing only `GO`, case-insensitive, with optional
  surrounding whitespace, a repeat count (`GO 5`) and a trailing `-- comment`.
  `GO` inside a block comment, string literal or `[bracketed identifier]` is
  left alone.
- The dry-run settings (`SET NOEXEC ON`, the simulated `BEGIN TRAN`) are
  session-level, so they cover every batch in the block.
- Batches are **not** atomic with each other. If batch 3 fails, batches 1 and 2
  have already run — the same as running the file in sqlcmd. Use
  `DryRunTransaction` first, and keep multi-batch migrations idempotent.
- Line numbers in SQL Server error messages count from the start of the
  failing batch, not the file.

## Versioning, hashing, and drift detection

On a target database, `MigrationRunner` creates (once) a bookkeeping table:

```sql
dbo.__schema_migrations(
  version NVARCHAR(64) PRIMARY KEY,
  hash VARBINARY(32) NOT NULL,       -- SHA-256 of the Up script's text
  applied_at DATETIME2 DEFAULT SYSUTCDATETIME(),
  applied_by NVARCHAR(255) NULL
)
```

- **Apply**: while holding the database write lock, verify recorded Up
  hashes for scripts still present in the workspace library before choosing pending
  versions. An edited applied script blocks the run before any migration SQL executes.
  Older history entries with no workspace file are retained and do not block Apply
  or dry runs. Only selected pending scripts execute; an earlier unselected script
  is not added to the run. The default Atomic mode commits each
  migration's SQL and its history row on one connection and transaction.
- **Rollback**: missing historical scripts still block rollback; restore them first.
  Select versions actually present in migration history above
  `toVersion`, verify their hashes and available Down scripts, then run them
  newest first. Each Atomic Down and its history-row deletion commit together.
  Unapplied files do not have their Down scripts executed.
- Drift checks bind the Up text and transaction mode. The default Atomic mode
  retains the original Up-only SHA-256 format for existing history. External
  mode uses a distinct hash envelope. Down text is not yet immutable; editing
  a Down script is outside the current hash check and requires review.

## Database write locking and transactions

Migration apply, rollback, clone destinations, and the entire sandbox verifier
use the same SQL Server application lock, scoped to the actual database and
`public` principal. Target aliases and different profiles addressing that
same database therefore coordinate. The lock is session owned and released
when the operation closes; it does not depend on the app's target ID or worker
lease. Direct database writers outside SQL Deploy do not acquire this lock.

Atomic is the default transaction contract. Do not include `BEGIN TRAN`,
`COMMIT`, or `ROLLBACK` in an Atomic migration. For scripts that manage their
transactions or require execution outside a transaction, declare this before
the Up marker:

```sql
-- +migrate Transaction External
-- +migrate Up
<SQL that controls its own commits>
-- +migrate Down
<reviewed recovery SQL>
```

Deployment steps additionally use SQL-side receipts and unresolved-write holds;
see [journal recovery](deployment.md#migration-step-journal-and-recovery).

External mode remains serialized by the database lock, but its SQL and history
row cannot share one atomic commit. Errors or lost transaction/commit outcomes
require reconciliation and do not retry automatically. Approval previews show
this mode explicitly. Transaction simulation rejects External scripts. `USE`
is rejected; use separate targets for different databases. The static contract
check is a heuristic, and unexpected transaction changes from stored procedures
or dynamic SQL can still require reconciliation.

On SQL Server, an ordinary error in an Atomic migration, such as an object that
already exists or a duplicate key, makes the server undo the whole script. The step
ends as `Failed` and the database accepts new work, but only when the runner can
prove it: the transaction was still open at the last error, and no statement ran
after that error. The step still ends as `NeedsReconciliation` when:

- the script, a procedure or a trigger ended the transaction itself, for example a
  trigger that rolls back and then writes an audit row;
- a procedure catches the error and throws it again, because its handler could have
  done the same;
- the command timed out or was cancelled, the connection was lost, or the commit
  failed.

`Deployment:DatabaseLockTimeoutSeconds` defaults to 30 (range 1–600), and
`Deployment:SqlCommandTimeoutSeconds` defaults to 120 (range 1–3600) for migration
commands. A lock timeout runs no migration SQL. Worker shutdown and user
cancellation both propagate to migration commands, including a batch that is
sending progress messages (`RAISERROR ... WITH NOWAIT`). A command cancelled while it
was running leaves the step `NeedsReconciliation`: SQL Server may have rolled an
Atomic migration back, but the client cannot prove it, so the database stays held
until the run is reconciled. A cancellation noticed between migrations stops
before the next one starts and leaves no uncertain step.
`Deployment:SqlCommandTimeoutSeconds` also applies to the scripts run by the
dry-run endpoints.

### Adapting a script that manages its own transactions

A script written for SSMS or sqlcmd often opens its own `BEGIN TRAN`/`COMMIT` or starts
with `USE [db]`, and the policy above rejects it. **Adapt for deployment** rewrites
the text to meet the migration transaction rules, changing as little as it can.
Adaptation is an explicit preparation step: saving a migration or starting Apply does
not run the adapter automatically. Nothing is saved or executed by adaptation itself.

#### Adapt in Migration Scripts

1. Open **Migration Scripts** and choose **New migration**, or **Edit** on an existing
   script. For a new script, enter a unique `.sql` file name and paste the SQL, or use
   **Import SQL file**.
2. Press **Adapt for deployment** in the popup. The rewritten SQL replaces the editor
   text, and the result lists the transaction mode, changes, and warnings. Nothing is
   saved or run yet. Resolve any **The script still cannot be deployed** message.
3. Review the result and choose **Create migration** or **Save changes**. Adaptation
   preserves an existing script's file name, migration ID, and grouping metadata.
   Editing SQL clears the previous adaptation result; adapt again to check the new text.
4. Open the saved script with **View → Open in Deploy**, test it using the appropriate
   dry-run mode below, and request Apply after reviewing the results.

When adaptation changes SQL, it counts as an unsaved edit. **Cancel edit** or Escape
asks before discarding it. Changing an already-applied Up script causes hash drift;
prefer a new migration for changes to deployed databases.

#### Adapt from Deploy

1. Select the project workspace you intend to deploy from. Open **Deploy**, choose
   **Test in a transaction**, and continue to **Migrations**.
2. Expand **Upload or paste a SQL migration**. Choose **Upload file** and pick a `.sql`
   file, or choose **Paste SQL** and enter the script and a unique file name, such as
   `0003_add_deployment_example.sql`.
3. Press **Adapt for deployment**. When adapting an uploaded file, the page switches
   to **Paste SQL**, keeps its file name, and puts the rewritten text in **SQL script**.
4. Review the SQL, the reported **Atomic** or **External** mode, and every change and
   warning. If the result says **The script still cannot be deployed**, fix the reported
   issue and adapt again. Add a reviewed `-- +migrate Down` block if rollback is needed;
   the adapter does not generate one.
5. Choose **Save migration**. The saved migration is selected automatically. Continue
   to **Connections**, select test targets, and choose **Start dry run**. **Test in a
   transaction** supports Atomic scripts only. For External scripts, switch to **Check
   SQL compilation**, then test actual execution on a disposable database through the
   normal approval flow.
6. After reviewing the test results, choose **Apply migrations** in a project workspace,
   confirm the saved script and intended connections, and choose **Request approval**.

Both the Migration Scripts editor and the Deploy upload/paste panel use the same
adapter. A successful adaptation means the transaction policy accepts the text;
it does not prove compilation, runtime behavior, database permissions, or compatibility
with every target.

#### What gets rewritten

| Found in the Up or Down script | Result |
|---|---|
| One `BEGIN TRAN` as the first statement and one `COMMIT` as the last, nothing else touching transactions | Both are replaced by `/* adapted: removed … */` comments and the script stays **Atomic**: the runner commits the SQL and its history row together. |
| `ROLLBACK`, `SAVE TRAN`, several transactions, `BEGIN DISTRIBUTED`, `WITH MARK`, `@@TRANCOUNT`/`XACT_STATE()`, `SET IMPLICIT_TRANSACTIONS`, `SET XACT_ABORT OFF`, or anything not clearly a single outer pair | Text untouched; `-- +migrate Transaction External` is added (or replaces an `Atomic` declaration). |
| `CREATE`/`DROP`/`ALTER DATABASE` (not `SCOPED CONFIGURATION`), `BACKUP`/`RESTORE DATABASE`/`LOG`, `DBCC SHRINKDATABASE`/`SHRINKFILE` | Same: these cannot run inside a transaction, so the script is declared External. |
| One `USE <db>` ahead of every other statement | Replaced by a comment; the script runs in the database of each selected target. |
| `USE` later in the script, or more than once | Not rewritten. The result is reported as not deployable; split the script by database. |

The mode is per file, so if either the Up or the Down script needs External, neither
is unwrapped. Removed statements keep their place, so SQL Server's line numbers still
point at the right lines, and adapting an already adapted script changes nothing.
Statements inside comments, string literals and `[bracketed]` names are ignored.

The response carries `sql`, `mode`, `deployable`, `changed`, `changes` (what was rewritten)
and `warnings`. `deployable` is true only when the policy accepts the adapted Up and Down.
A script that declares External already is left alone apart from the `USE` rule. Fix
a malformed or repeated `Transaction` declaration first; the script is returned unchanged.

External mode gives up the single atomic commit, so prefer the Atomic result when it is
offered. The unwrapping is a text heuristic, not a T-SQL parser: it only removes a pair it
can recognise and otherwise keeps the original behaviour. Adapting an Up script that is
already applied changes its hash and shows as drift, so adapt new scripts.

#### Example: keep the runner in charge of the transaction

Before adaptation:

```sql
-- +migrate Up
USE [ExampleDb];
GO
BEGIN TRANSACTION;
CREATE TABLE dbo.DeploymentExample (Id INT NOT NULL PRIMARY KEY);
COMMIT;

-- +migrate Down
DROP TABLE dbo.DeploymentExample;
```

After adaptation (Atomic mode):

```sql
-- +migrate Up
/* adapted: removed USE [ExampleDb] */
GO
/* adapted: removed BEGIN TRANSACTION */
CREATE TABLE dbo.DeploymentExample (Id INT NOT NULL PRIMARY KEY);
/* adapted: removed COMMIT */

-- +migrate Down
DROP TABLE dbo.DeploymentExample;
```

The table is created in each selected connection's database. Confirm the connections
before requesting Apply; the removed `USE` no longer chooses `ExampleDb`.

#### Adaptation in an API workflow

Call `POST /api/migrations/adapt` with JSON, using the authentication and workspace
selection described in the [API reference](api-reference.md):

```json
{
  "fileName": "0003_add_deployment_example.sql",
  "content": "-- +migrate Up\nBEGIN TRAN;\nCREATE TABLE dbo.DeploymentExample (Id INT NOT NULL PRIMARY KEY);\nCOMMIT;\n-- +migrate Down\nDROP TABLE dbo.DeploymentExample;\n"
}
```

Check `deployable`, review `sql`, `mode`, `changes`, and `warnings`, then save the returned
`sql` as the `content` of `POST /api/migrations`, with the chosen `fileName` and
`overwrite: false`. Keep adaptation before release creation and approval so reviewers
see the SQL that will run. Follow the same dry-run and approval steps as in the UI;
`deployable: true` alone is not a successful deployment or test.

## Dry-run modes

| Mode | What happens on the target |
|---|---|
| `Apply` | Executes and records history using the declared transaction mode. |
| `DryRunCompile` | Uses `SET NOEXEC ON` on the selected scripts; no migration history object is created. Parsing and compilation do not prove runtime or business correctness. |
| `DryRunTransaction` | Runs all selected Atomic scripts and simulated history changes in one transaction, then rolls it back. Later scripts can depend on earlier ones. External scripts are rejected. |
| `Rollback` | Executes Down only for recorded applied versions above `toVersion`. |

Transaction dry runs can still have effects outside SQL Server's transaction
boundary. Use disposable targets for destructive or externally acting scripts.

## Managing migration scripts

The **Migration Scripts** tab (`/#migrations`) manages the selected workspace's SQL library:

- **New migration** opens an Up/Down template in a popup. Enter a unique `.sql` file name,
  then type or paste SQL, or use **Import SQL file** to load a local file for review.
  **Create migration** saves the file without running it and refuses duplicate file names
  or versions. Maximum size: 10 MB.
- Filter the list by file name, migration ID, topic, or version group. The count shows
  how many scripts match; **Clear filter** restores the full list. It shows rollback
  availability and modification time. **View** opens the full saved SQL; **Open in Deploy** replaces the previous
  Deploy selection with this script's version.
- **Edit** opens SQL, topic, version group, and step in the popup while preserving the file name and migration ID. **Save changes**
  replaces the file. **Cancel edit** or Escape closes the popup and asks before discarding
  edited text. Leaving the browser also asks for confirmation. If the file changed after opening it, saving is refused;
  copy your edits before reopening the latest file.
- **Adapt for deployment** is available in both the **New migration** and **Edit migration**
  popups. It rewrites transaction handling and a leading `USE` into the draft, with changes
  and warnings for review. Choose **Create migration** or **Save changes** to persist it;
  see the [adaptation walkthrough](#adapting-a-script-that-manages-its-own-transactions).
- **Delete** previews the file and requires **Confirm delete**. This removes the file and
  its Down script; it does not reverse database changes. Applied versions become orphaned
  in Fleet and cannot be rolled back through the missing file. Persisted deployment history
  and captured SQL remain available. A changed file must be reopened before deleting it.
- Tick scripts to show the selection toolbar, then choose **Edit metadata** for bulk
  changes. The toolbar shows how many selected scripts are hidden by the filter.
  Check only the fields to change, enter their values, and choose **Save selected metadata**. Blank topic/version group clears
  that field. Optionally assign consecutive steps starting at a chosen number in the
  current list order. Hidden selections are included. Up to 100 scripts can be changed
  together; a stale or missing script rejects the entire metadata update. Use
  **Open selected in Deploy** to replace the previous Deploy selection with these scripts.

In a project, **Choose from My workspace** opens your personal library on this page
or in **Deploy → Migrations**. Preview and select scripts, then copy them to the
project. Copies carry their grouping metadata and keep the personal originals.
Deploy automatically selects the copied scripts. Project deploy permission is required;
other members cannot browse your personal source library. Copies never overwrite
conflicting project filenames or migration IDs. An identical copy can be retried safely.
Refresh the personal list after a stale-source error. Copying saves scripts; deployment
still follows the normal target selection and approval flow.

API: create/update accepts optional `metadata: {topic, releaseVersion, step}`.
`PUT /api/migrations/metadata` accepts `{scripts:[{file, revision, metadata}]}`.
`GET /api/migrations/personal` lists the caller's own scripts in a project;
`GET /api/migrations/personal/{file}` previews one;
`POST /api/migrations/from-personal` copies `{scripts:[{file, revision}]}` and returns
the migration `versions` to select for deployment. List responses include metadata
and a revision that covers both SQL and metadata.

Prefer a new migration over editing an already-applied Up script: changing it causes hash
drift on databases that applied the earlier text. Review unfinished and scheduled deployments
before editing or deleting files they may use; these operations do not check deployment
dependencies or query target databases.

## Uploading migrations

In **Deploy → Migrations → Upload or paste a SQL migration**, choose **Upload
file** to preview a `.sql` file, or **Paste SQL** to create a migration from text.
Paste directly into the SQL script field with Ctrl+V, or use **Paste from
clipboard**. If browser clipboard access is unavailable, direct pasting still
works. Review or edit the script and its unique file name, then choose **Save
migration**. A timestamp-based file name is suggested; change it to match your
versioning convention if needed. Saved migrations are selected automatically.
Both input methods support plain SQL, Up/Down markers, and `GO` separators.

**Adapt for deployment** rewrites a script that has its own `BEGIN TRAN`/`COMMIT` or a
`USE` (see [adapting a script](#adapting-a-script-that-manages-its-own-transactions)). It
replaces the SQL script field with the result and lists what changed; a picked file is
loaded into the field first. Nothing is saved until you review the script and choose
**Save migration**.

`POST /api/migrations/upload` (multipart form, field `file`) accepts a
single `.sql` file up to 10 MB, strips invalid filename characters, and
writes it straight into the migrations folder — no version-collision check
against existing files. Files may be a plain one-way Up script or use Up/Down
markers. See [best-practices.md](best-practices.md) for how to use this safely.

## Saving a Schema Compare draft

In **Schema Compare**, select the changes you want and choose **Save as migration…**
(`POST /api/schema-compare/migration`). The page shows a draft with a `-- +migrate Up` block
that makes the destination match the source and a `-- +migrate Down` block that turns it
back. Edit it, then **Save as migration** writes it with `POST /api/migrations`, which refuses
to overwrite a file or reuse a version, and **Open in Deploy** ticks it for you.

The draft warnings identify commented steps that need manual SQL. Schema Compare can widen
an `int` identity column to `bigint` in place when its dependencies allow it. Narrowing it
in the Down block requires review. Recover any rows removed by Up separately. Test the result
with **Test in a transaction**, then
prove Down undoes Up with **Verify migration** on the Fleet page ([fleet.md](fleet.md)).

## Static checks

Every migration is scanned for statements that deserve a second look. The results appear on
the Deploy page for the migrations you tick, and in the Approvals preview next to the script
the approver is reading (`GET /api/migrations/lint`). **They are advisory: nothing is
blocked, and a clean result does not mean a script is safe.** The scan is a text heuristic,
not a T-SQL parser. Comments, string literals and the insides of `[bracketed]` names are
ignored, so a keyword in them does not count.

| Severity | Code | Triggered by |
|---|---|---|
| High | `DROP_TABLE` | `DROP TABLE` (temp tables `#t` and variables are ignored) |
| High | `DROP_COLUMN` | `DROP COLUMN` |
| High | `DROP_CONTAINER` | `DROP DATABASE`, `DROP SCHEMA` |
| High | `TRUNCATE` | `TRUNCATE TABLE` |
| High | `DELETE_WITHOUT_WHERE` | a `DELETE` statement with no `WHERE` |
| High | `SERVER_LEVEL` | `xp_cmdshell`, `sp_configure`, `RECONFIGURE`, `SHUTDOWN`, linked-server procedures, `OPENROWSET`, `OPENDATASOURCE` |
| Warning | `UPDATE_WITHOUT_WHERE` | an `UPDATE … SET` with no `WHERE` (often an intended backfill) |
| Warning | `ALTER_COLUMN` | `ALTER COLUMN`: may rewrite the table, hold a long lock or truncate data |
| Warning | `DROP_OBJECT` | dropping an index, constraint, synonym, sequence, type or statistics |
| Warning | `RENAME` | `sp_rename` |
| Warning | `USE_DATABASE` | `USE <db>`: later statements may change another database |
| Warning | `ALTER_DATABASE` | `ALTER DATABASE` |
| Warning | `DISABLE_CHECKS` | `NOCHECK CONSTRAINT`, `DISABLE TRIGGER` |
| Warning | `SECURITY` | `GRANT`/`DENY`/`REVOKE`, `CREATE`/`ALTER`/`DROP` of a login, user or role, `ALTER AUTHORIZATION` |
| Warning | `EXPLICIT_TRANSACTION` | `COMMIT`/`ROLLBACK`, requiring an explicit External transaction declaration |
| Warning | `NO_DOWN` | the migration has no Down script (cannot be rolled back or compensated) |
| Warning | `EMPTY_UP` | the Up script is empty |
| Info | `DROP_PROGRAMMABILITY` | dropping a view, procedure, function or trigger (usually recreated straight after) |

A `DELETE`/`UPDATE` is judged by whether a `WHERE` appears before the next statement, so
`ON DELETE CASCADE`, trigger event lists (`AFTER UPDATE`), `MERGE … THEN DELETE` and
`GRANT … DELETE` are not mistaken for statements. Findings from the Down script are prefixed
`(Down script)`, and their line numbers count from the start of that script.

## Immutable release bundles

New workspace deployment requests freeze selected migration SQL before approval.
Empty selections resolve to the concrete ordered library. Releases retain the
concrete selection and frozen library context for checking earlier applied
hashes; unselected migrations are not executed. A release contains Up
and Down text, hashes for both, transaction modes, ordering metadata, static
findings, parameter definitions, dependencies, assertions and optional source
revision. Draft edits or deletion do not change existing releases. Pipelines
promote one artifact through all stages.

Deploy and History offer **View release artifact** and **Export release artifact**.
The export contains the canonical JSON bytes covered by the displayed SHA-256.
Approval previews show the frozen SQL and artifact hash. Workers verify the
artifact hash again before loading SQL. Releases are append-only in the app;
create another release with `parentReleaseId` to record a new revision.

The release API supports `POST /api/releases`, `GET /api/releases`,
`GET /api/releases/{id}`, and `GET /api/releases/{id}/export`. Create accepts
`name`, optional `versions`, `sourceRevision`, `parentReleaseId`, `parameters`,
`dependencies`, and `assertions`. Deployment and pipeline requests accept
`releaseId` to reuse a visible artifact. Reads require Query, Deploy, or Approve;
creation requires Deploy. Workspace access applies to every artifact.

Parameter definitions are resolved through reviewed plans. Data values bind
as SQL parameters; identifiers use separately quoted `{{Name}}` placeholders.
Assertion definitions remain frozen for validation gates. Requests predating immutable releases must be
recreated before a scoped worker can execute them. SQL history and old completed
runs remain available. Hashes detect inconsistency, but are not a substitute for
an independently controlled audit store.

## Reviewed deployment plans

The API plans new workspace requests before approval. Each immutable plan records
the release hash, concrete selection, target database identities, expected ordered
migration history, pending or rollback steps and SQL hashes, static findings,
selected profile revisions, typed nonsecret values, and policy version. Execution
checks the same database identity and history after acquiring the database write
lock. Changes require a new plan and approval; no stale plan silently replans.

Deploy and History provide **View deployment plan** and **Export deployment plan**.
Approval previews include each target's steps and expected history. Plan exports
contain the canonical bytes covered by the displayed SHA-256.

`POST /api/plans` accepts `releaseId`, `mode`, `targetIds`, optional `toVersion`,
`profileSelections`, and `parameters`. `GET /api/plans/{id}` and
`GET /api/plans/{id}/export` return authorized evidence. New deployment requests
accept `planId` to reuse a plan; submit its target set, mode, kept version and
credential selections unchanged. Omit replacement parameters: the plan already
freezes them. Plans are append-only and scoped to their workspace.

Parameter definitions support Int, BigInt, Decimal, Bit, NVarChar (up to 4000
characters), UniqueIdentifier and DateTime2. Values are SQL command parameters;
SQL identifiers must be declared separately with `identifier: true`, use one
identifier component per value, and are bracket quoted. Decimals and dates have
[one accepted form](workspaces.md#typed-query-parameters-and-comparison-presets). Missing, undeclared,
invalid or unresolved values block planning. Plans store reviewed nonsecret
values: never submit credentials or secrets as plan parameters.

Pipelines share a release and freeze a separate plan for each stage. A stage can
supply `planId` or parameter values in `parameters`. Each connection participates
in one stage per reviewed pipeline; later changes to that connection require a
new reviewed pipeline. Requests predating reviewed plans must be recreated.
Real SQL Server and IIS/AD qualification remain separate release evidence.

## Deployment preflight

Planning opens each chosen database and checks VIEW DEFINITION, history reads,
required history/journal writes, and CREATE TABLE plus ALTER on dbo when internal
history tables must be created. It verifies the configured catalog and records
rollback availability. Missing Down SQL is advisory for Apply and mandatory for
Rollback. Declare migration-specific permissions and prerequisites in the release;
the app does not infer every permission needed by stored procedures or dynamic SQL.

Release `prerequisites` accept unique `id`, `kind`, `name`, optional `permission`,
and `scope`. Supported kinds are Permission (DATABASE, SCHEMA or OBJECT),
ObjectExists, and DatabaseName. Required failures block planning and execution.
The worker rechecks permission and prerequisite grants inside the database lock.

Optional release `schemaPreconditionKeys` names explicit `Type|Schema|Name` keys.
Plans capture existence and hashes for only those objects using exact exported SQL
with normalized line endings and trimmed surrounding whitespace. Execution reads
that scope on the locked SQL connection. Changes to selected objects require a
new plan and approval; unrelated catalog changes do not invalidate the plan.
These preconditions qualify a chosen scope and do not replace a database backup.


## SQL validation gates

Release `assertions` freeze prechecks (`phase: "Pre"`) and postchecks (`phase:
"Post"`). Each check has a unique `id`, a single read-only SELECT in `sql`, and
`kind: "Scalar"` or `"ZeroRows"`. Scalar checks declare `type` from the supported
parameter types, `operator` (Equal, NotEqual, Greater, Less), and an `expected`
string parsed as that type. Omit `expected` for SQL NULL; NULL supports Equal and
NotEqual. Text comparison is ordinal. Cast SQL expressions to the declared type.
For example, a scalar Int check can require `SELECT COUNT(*) FROM dbo.Settings`
to be Greater than `"0"`. A ZeroRows check can select invalid records and requires
one result set containing no rows. Definitions accept a timeout of 1–300 seconds
(default 30), typed plan parameters, and separately quoted identifier placeholders.

Workers run prechecks on the locked target connection before creating internal
history tables or executing migration SQL. Apply and Rollback postchecks run
after committed steps. Transaction simulations run postchecks inside their
transaction before confirmed rollback. Compile-only runs record postchecks as
Skipped because they do not execute changes. A failed gate stops that target;
other already-active targets can finish. Later pipeline stages are cancelled.

Evidence distinguishes Passed, Failed, Timeout, SqlError, UnexpectedType,
UnexpectedShape, Cancelled, Skipped, and TruncatedEvidence. A scalar must contain
exactly one row, one column, and one result set. SQL errors store a generic
message. String comparison reads at most 4097 characters and rejects results
over 4096; displayed scalar evidence is limited to 256 characters with a
truncation marker. Assertions must not select secrets. Evidence is append-only,
scoped to the deployment, and links its release, plan, target, assertion and
worker attempt. Query, Deploy or Approve permission permits
`GET /api/deployments/{id}/validation`; Deploy and History also provide **View
validation evidence**. Reviewed plan previews include the frozen definitions.

Reviewed deployments do not implicitly compensate after an Apply or postcheck
failure. Committed changes remain PartiallyApplied, with their step journal and
validation evidence available for inspection. Reconcile the partial run and
submit a fresh reviewed rollback or remediation release. Automatic compensation
needs an explicit reviewed reversible-release policy; no such policy is enabled
by default. Real SQL boundaries, timeout behavior and host termination still
require the disposable SQL Server qualification described in the roadmap.


## Environment policies

Project administrators configure **Settings → Projects and sharing → Environment
policies**, or use `GET`/`PUT /api/environment-policies`. Names match trimmed,
case-insensitive connection environments; a blank name covers unassigned
connections. Save with the current `revision` to avoid overwriting a colleague's
edit. Saving a changed policy invalidates plans using its previous revision.
Policy changes are audited. Unconfigured environments default to one project
approver and a 24-hour approval expiry, with optional SQL checks and no time or
static-risk restrictions.

Rules support 1–5 distinct approvers, expiry of 1–10080 minutes, Windows approver
groups, an independent approver requirement, mandatory pre/post SQL checks, and
static-risk thresholds Any, NoHigh, or NoWarnings. `requiredAssertions` can also
require specific assertion IDs. Required SQL checks cannot be
satisfied by a compile-only postcheck. Static findings for a future Down script
do not block an Up operation under a risk threshold. Windows group membership
is checked against the signed-in identity when approving, in addition to the
existing Windows approval policy and project role. For requests spanning multiple
environments, an approval counts only in the environments where that person is
eligible. Project administrators can still self-approve under project defaults;
IndependentApprover explicitly prevents their vote in that environment.

Maintenance windows and freezes are explicit UTC intervals, inclusive at the
start and exclusive at the end. An empty maintenance list permits any time.
Approving a scheduled request checks its requested start against these rules;
the worker checks the actual start again. Approval is rejected if the scheduled
start would occur after the new vote expires. A freeze or window that takes
effect during execution stops further migration steps after active SQL returns.
Pause and cancellation remain available.

Release exceptions specify an ID, exact release ID, expiry, reason, and explicit
Window, Freeze, or Risk waivers for one environment. Only one active exception
may match a release/environment. Its reason, scope and expiry are frozen into
the plan and displayed for approval. Exceptions cannot waive required approvals
or SQL checks. Expiry or a policy change requires a new plan and approval.
Automatic compensation remains disabled for reviewed requests.

Each vote is append-only and bound to the plan hash, policy version, eligible
environments, and expiry. Until every environment reaches its quorum, requests
remain PendingApproval and the UI reports the outstanding counts. Approval
previews provide **View recorded approvals**; authorized readers can also use
`GET /api/deployments/{id}/approvals`. Workers recheck policy revisions, time
rules, expiry, enabled accounts, project approval grants, requester access and
credential bindings before further SQL. Expired votes require a new request.
Windows group claims are verified at approval time; actual AD/token refresh and
Negotiate behavior must be qualified on the intended Windows host.
