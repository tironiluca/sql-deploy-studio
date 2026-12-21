# API Reference

Base path in Docker Compose: nginx proxies `/api/*` and `/hubs/*` from the
web container to `api:8080`. Direct API base URL is `http://localhost:8080`
(Swagger UI at `/swagger` when `ASPNETCORE_ENVIRONMENT=Development`). A
generated spec is also checked in at [openapi.json](openapi.json). That snapshot
predates workspace support; the current workspace and account additions are
documented in [workspaces.md](workspaces.md#api-additions).

Send `X-SqlDeploy-Workspace` with a workspace ID returned by
`GET /api/workspace/session`. Omitting the header selects the signed-in user's
personal workspace. Resource IDs are filtered by scope and each operation also
requires the selected workspace's capability. Target updates and deletes require
the current target revision.

Interactive endpoints require an authenticated Windows identity in `RequiredGroup`;
approve/reject additionally require `ApproverGroup` — see
[security.md](security.md).

Scoped Bearer service identities support the release, plan and deployment CI
workflow described in [automation.md](automation.md), including required
idempotency keys, status polling and evidence downloads.

## Auth

### `GET /api/auth/me`
Returns the current user and whether they can approve/reject deployments:

```json
{ "name": "EXAMPLE\\alex", "canApprove": true, "canApproveOwnRequests": true }
```

`canApprove` reflects `ApproverGroup` membership and the selected workspace's
approval permission. `canApproveOwnRequests` is true when the user also has the
Administrator role in the selected project. The response also includes `userId`
and `workspaces`. A request can still fail with `409`/`403` for other reasons
(not `PendingApproval`, or self-approval without the project Administrator role).
The web UI uses these capabilities to enable approval actions.

## Targets

### `GET /api/targets`
List all registered targets. Connection strings are always returned masked
(`"********"`); the API never sends the real value back out.

```json
[{ "id": "...", "engine": "sqlserver", "name": "APP_EU_PROD", "tags": ["APP","EU","PROD"], "connectionStringMasked": "********" }]
```

### `POST /api/targets`

The optional `engine` is `sqlserver` (default, including Azure SQL), `postgresql` or `mysql`. Target responses include this stable identifier. Updates retain the engine. Profiles use the target engine. Background access requires an explicit grant on that profile. Bulk import accepts legacy string-valued SQL Server entries or an object containing `engine` and `connectionString`, and rejects name collisions with other engines.

For PostgreSQL and MySQL the API accepts only the following ADO.NET options. Use one TCP host, an explicit username and a nonempty password. Connection timeouts are 1–120 seconds. TLS defaults to `VerifyFull`. Other supported TLS values are `Require` (encrypted without verification) and `Disable` (unencrypted), also spelled `Required` and `Disabled` for MySQL.

```json
{"engine":"postgresql","name":"Inventory","connectionString":"Host=db.example;Port=5432;Database=inventory;Username=operator;Password=REPLACE_ME;SSL Mode=VerifyFull;Timeout=15","tags":[]}
```

```json
{"engine":"mysql","name":"Orders","connectionString":"Server=db.example;Port=3306;Database=orders;User ID=operator;Password=REPLACE_ME;SSL Mode=VerifyFull;Connection Timeout=15","tags":[]}
```

The server encrypts the connection string (AES-256-GCM) before storage. Omitting `engine` preserves the existing SQL Server request format.

```json
// request
{ "name": "APP_EU_PROD", "connectionString": "Server=...;Database=...;...", "tags": ["APP","EU"] }
```
Returns the created `TargetView` (masked, as above).

### `POST /api/targets/discover-databases`

Send `connectionString` and the optional `engine` with the same values as target creation. The discovery response uses a display name for `engine`, including Azure SQL editions. The caller needs Query and Manage Connections permissions. The API returns `engine`, `currentDatabase`, `currentDatabaseOnly`, `truncated`, and `databases`, with up to 250 names and any visible Azure SQL service metadata. The operation reads the database catalog and does not persist or return the credential.

### `PATCH /api/targets/header-colors`

Sets the header colors of selected personal credential entries in one operation.
Send an array of objects with `targetId`, the current target `revision`,
`entryId` from `editableConnectionContext`, and a six-digit hex `headerColor`.
The caller needs Manage Connections permission for each selected target.
A changed or unavailable connection or credential returns `409`.
Returns the updated masked target views. Credential revisions are preserved.

### `POST /api/targets/bulkJson`
Bulk-register targets from a connection-strings JSON blob. Accepts either
shape:

```json
{ "ConnectionStrings": { "APP_EU_PROD": "Server=...;...", "APP_US_PROD": "Server=...;..." } }
```
or a flat object of `name → connectionString` at the top level. For each
entry, **tags are auto-derived** by splitting the name on `_`/`-` and
upper-casing each segment (`APP_EU_PROD` → tags `APP`, `EU`, `PROD`).
Entries with an empty name or connection string are silently skipped.
Re-importing an existing name updates the current workspace credential and tags.
Returns {created, updated} with masked connection strings.

### `POST /api/targets/{id}/query`
Runs SQL against a target. PostgreSQL and MySQL always require Query and Deploy permissions with a ReadWrite profile. Their native SQL executes as one command with a 30-second timeout, normal database transaction behavior and no GO splitting.

On SQL Server, a single guarded read-only `SELECT`/`WITH …`
returns all result rows with a 30-second timeout and an always-rolled-back
transaction. Scripts require deployment permission and write-capable credentials;
see [security.md](security.md#ad-hoc-queries-and-scripts).

```json
// request
{ "sql": "SELECT * FROM dbo.Orders WHERE Status = 'Open'" }
// response
{ "columns": ["Id","Status"], "rows": [[1,"Open"],[2,"Open"]], "rowCount": 2, "truncated": false }
```

### `POST /api/queries`
Runs the same query or script against multiple connections of a single engine in
parallel, with the same permissions and execution rules as the single-target
endpoint. SELECT results have no row cap. A failure on one connection does not
discard results from the others.

Mixed-engine runs are rejected before execution. Typed values and identifier parameters are supported for all three engines. Native Compare accepts a guarded single SELECT and returns at most 1,000 rows per result set. PostgreSQL and MySQL return one batch outcome per target. SQL Server supports multiple GO batches and additional diagnostic details.

Both query endpoints include `batches` in each query result, with `batchNumber`, `startLine`,
`endLine`, `succeeded`, `elapsedMilliseconds`, and optional `recordsAffected`,
`error`, `errorLine`, `procedure`, `procedureLine`, and `messages`. Each batch's
`messages` contains its captured SQL messages, including output before a failure,
and is available in live batch events. The result's top-level `messages` still
contains all captured output, including connection cleanup and truncation notices.
The Query Messages view groups batches by connection in compact expandable rows;
successful batches start collapsed and failed batches start expanded.
Lines are one-based within
the submitted SQL. Parameter declarations inserted by the executor are excluded
from error positions. Procedure lines refer to the named procedure rather than
the submitted script. A failed batch stops later batches on that connection.

Send `Accept: application/x-ndjson` to `POST /api/queries` for live events.
Each newline-delimited JSON event has a `type`: `batch` includes `targetId`,
`targetName`, and `batch`; `target` includes the completed connection's `result`
(the same target object shown below); `complete` marks the end of execution and
history recording. Results are sent once per connection. An `error` event has a
`message` and means completion could not be confirmed. A disconnected stream
without `complete` is incomplete and must not be retried automatically. Request
validation and permission failures still return ordinary HTTP error responses
before the stream starts. JSON clients continue to receive the result array.

```json
// request
{ "targetIds": ["<guid>", "<guid>"], "sql": "SELECT * FROM dbo.Orders" }
// response
[{ "targetId": "<guid>", "targetName": "APP_EU_PROD", "result": { "columns": ["Id"], "rows": [[1]], "rowCount": 1, "truncated": false }, "error": null }]
```

### Typed parameters and saved assets

`POST /api/queries` also supports typed parameters:

```json
{
  "targetIds": ["<guid>"],
  "sql": "SELECT * FROM {{schema}}.{{table}} WHERE Id = @id",
  "parameterDefinitions": [
    { "name": "schema", "type": "NVarChar", "required": true, "identifier": true },
    { "name": "table", "type": "NVarChar", "required": true, "identifier": true },
    { "name": "id", "type": "Int", "required": true, "identifier": false }
  ],
  "parameters": { "schema": "dbo", "table": "Orders", "id": "42" },
  "recordHistory": true
}
```

Invalid definitions, values, undeclared parameters or unresolved placeholders
return `400` before target credentials are resolved. Data values are SQL command
parameters; identifiers are quoted name components. Optional missing values bind
as SQL NULL. Required values cannot be NULL. History retains the SQL template and
definitions without values. See the [parameter guide](workspaces.md#typed-query-parameters-and-comparison-presets)
for types and limits. This parameterized request shape is supported on
`/api/queries`; the single-target explorer and MCP query shapes are unchanged.

`PUT /api/account/queries` accepts `{name, sql, kind, parameters, id?, revision?}`.
Here `parameters` contains definitions, and `kind` is `Query` (default) or
`Snippet`. `GET` returns these fields with the resource ID and revision.
Saving/deleting requires Query permission; project members can read the shared
library. Updates and deletes require the current revision and return `409` for
a stale revision. Snippets may be SQL fragments; execution still requires a
single guarded SELECT. Comparison presets use the current user's
`schema-compare-presets` account preference, with the existing revision checks.

## Read-only database explorer

The explorer is a deterministic, application-hosted interface over the
registered database targets. It does not require, call, or ship an LLM.
Every endpoint has the normal API authentication policy and obtains the target
connection string only from the encrypted target store.
To explore a database dump, first restore/import that dump into an isolated database and register that database as a target; the explorer never
executes dump files or opens a connection string supplied by a caller.

### `GET /api/explorer/targets/{targetId}/catalog`

Returns user tables (with column counts), views, `routines` (stored procedures, and
scalar and table-valued functions, told apart by `type`), `userDefinedTypes`
(alias data types and table types, with the base type and nullability of alias
types), and `synonyms` (with their `baseObjectName`).

### `GET /api/explorer/targets/{targetId}/relationships`

Returns the explicit foreign-key relationships, one entry per participating
column. Relationships inferred from conventions are deliberately not invented.

### `GET /api/explorer/targets/{targetId}/objects/{schema}/{name}`

Returns an object's type, columns, routine parameters, and definition when SQL
Server exposes one. Definitions above 100,000 characters are marked
`definitionTruncated: true`. Each column carries `isIdentity`, `isComputed` and
`isGeneratedAlways` flags for values the database fills in itself.

### `GET /api/explorer/targets/{targetId}/types/{schema}/{name}`

Returns a user-defined type in the same shape as an object: `type` is
`userDefinedType` or `tableType`, and a table type carries its columns. A type is
looked up on its own, so a table type that shares a name with a table is not
confused with it. `404` when the type does not exist.

### `GET /api/explorer/targets/{targetId}/objects/{schema}/{name}/script?action=`

Returns `{ schema, name, type, script }`: text for a stored procedure, function, or
view, for review in an editor. `action` is `create`, `alter`, `createOrAlter`
(default), or `drop`; anything else is a `400`. The text is not executed. `create`,
`alter`, and `createOrAlter` rewrite the stored definition by token position, so the
body, comments, and formatting are untouched; the current schema and name replace
the one stored in the definition (which `sp_rename` leaves stale), and the script is
preceded by `SET ANSI_NULLS` and `SET QUOTED_IDENTIFIER` batches matching the
module. An unavailable, truncated, or unparseable definition, or an object that is
not a procedure, function, or view, is refused with a `400` message rather than
scripted partially.

### `POST /api/explorer/targets/{targetId}/query`

Uses the same guarded `SELECT`-only path as `POST /api/targets/{id}/query`.
The query runs in a transaction which is always rolled back, times out after 30
seconds, and returns all result rows.

## MCP endpoint — `POST /mcp`

`/mcp` is a stateless JSON-RPC MCP endpoint exposed by this application; it is
an alternative client interface, not a chatbot. It implements `initialize`,
`ping`, `tools/list`, and `tools/call` and advertises protocol version
`2025-03-26`. It uses the same Windows/AD authorization as the REST API.

Available tools are `database.list_targets`, `database.list_catalog`,
`database.list_relationships`, `database.describe_object`, and
`database.query_readonly`. All target-specific tools require the `targetId`
from `database.list_targets`; `database.query_readonly` accepts a single SQL
statement and is subject to the same query guard, timeout, and
rollback as the REST endpoint.

Two read-only troubleshooting tools take an empty argument object.

- `operations.schema_polling` shows counts by run status, the last published
  commit in the last 24 hours, and up to 25 active or recently failed runs with
  retry times and issue codes. Active runs are included regardless of age.
  Select the workspace with `X-SqlDeploy-Workspace`. Access requires Windows
  approver membership and Query permission for the workspace, the current
  target environment, and the captured environment. The report checks up to
  500 tasks and flags truncated results.
- `operations.checkout_storage` reports the deployed API build and file sizes
  in bytes for legacy, managed, and incomplete checkout folders on the host.
  It requires platform administrator access. The scan is limited to the
  configured schema-polling checkout directory, skips filesystem links, and
  reports partial results if it encounters inaccessible entries or reaches
  its entry limit.

On Windows, send MCP requests over HTTPS with the signed-in account by using
`Invoke-RestMethod -UseDefaultCredentials`. For example, send this JSON body in
a `POST /mcp` request with `Content-Type: application/json` to inspect Git Sync.

```json
{ "jsonrpc": "2.0", "id": 2, "method": "tools/call", "params": { "name": "operations.schema_polling", "arguments": {} } }
```

Example initialization request:

```json
{ "jsonrpc": "2.0", "id": 1, "method": "initialize", "params": { "protocolVersion": "2025-03-26", "capabilities": {}, "clientInfo": { "name": "my-app", "version": "1.0" } } }
```

## Database clone

### `POST /api/clone-jobs`

Creates a scoped durable sandbox job with explicit data tables, optional `excludedTables`, typed filters,
column masks, expiry and isolated-disposable confirmation. Jobs support
idempotency keys, status/progress polling, cancellation and ownership-checked
cleanup. See [sandboxes.md](sandboxes.md) for request fields, supported SQL scope,
quarantine guarantees and qualification requirements.

`POST /api/database-clone/preview` accepts a source target and an optional
destination target. It returns catalog row estimates. `POST /api/database-clone/script`
takes `sourceTargetId`, `dataTables`, `filters`, `masks` and optional
`excludedTables`. Table keys have `schema` and `name` fields. It returns a
downloadable SQL file with embedded data. An empty `dataTables` array requests
schema only. Both `POST /api/clone-jobs` and `POST /api/database-clone/script`
accept `useReadCommitted: true` to copy rows without source snapshot isolation.
Snapshot isolation is the default for row copies. The former synchronous
`POST /api/database-clone` rejects writes and directs clients to durable jobs.

## Schema snapshots

A snapshot is a stored, point-in-time capture of a target's schema (tables,
views, procedures, etc. — the same catalog read `schema-compare` uses),
tagged with an environment and optional description. Once captured, a
snapshot can stand in for either side of a schema compare/update-script
request instead of a live connection — see `SchemaEndpointRequest` below.

### `POST /api/schema-snapshots`
```json
// request
{ "targetId": "<guid>", "environment": "Prod", "description": "Before release 4.2", "objectTypes": null }
// response
{ "id": "<guid>", "sourceTargetName": "APP_EU_PROD", "environment": "Prod", "description": "Before release 4.2", "objectTypes": ["Schema","Table", "..."], "objectCount": 214, "capturedBy": "EXAMPLE\\alex", "createdAt": "2026-..." }
```
`objectTypes: null` (or omitted) captures every supported type.

### `GET /api/schema-snapshots`
Lists stored snapshots, newest first (same shape as the `POST` response).

### `GET /api/schema-snapshots/{id}`
Snapshot metadata plus the captured objects' `key`/`schema`/`name`/`type`
(not full definitions — use it to browse a snapshot's contents).

### `DELETE /api/schema-snapshots/{id}`
Removes a stored snapshot.

### Using a snapshot in `POST /api/schema-compare` and `/api/schema-compare/script`
`sourceTargetId`/`destinationTargetId` were replaced by `source`/
`destination`, each a `SchemaEndpointRequest` naming exactly one of
`targetId` (a live connection) or `snapshotId` (a stored snapshot):

```json
// request
{ "source": { "snapshotId": "<guid>" }, "destination": { "targetId": "<guid>" }, "objectTypes": null, "options": null }
// response
{ "sourceLabel": "APP_EU_PROD · Prod (Before release 4.2)", "destinationLabel": "APP_EU_TEST", "objects": [ ... ] }
```
Comparing a snapshot against an empty destination target and using
`POST /api/schema-compare/script` produces a full create script — the
snapshot-as-deploy-source path.

### Order and content of the update script

`POST /api/schema-compare/script` (and the Up and Down blocks of
`POST /api/schema-compare/migration`) order statements by the dependencies
between the objects in the script, so it can run top to bottom:

1. Creates and changes, each object after the objects it uses: schemas, alias
   types and sequences, table types, then tables, functions, views, synonyms,
   procedures and triggers. A table that uses a function in a default, check or
   computed column follows that function; a view follows its tables.
2. Indexes of new tables, after every table exists. A standalone unique index
   can be the target of a foreign key.
3. Primary, unique and foreign key changes. The transaction removes foreign
   keys scheduled for removal or replacement before changing the keys they
   reference, then adds or validates foreign keys.
4. With `includeDrops`, the drops, dependents first. Before a table is dropped,
   every foreign key that points at it is dropped: the keys the captured schema
   lists are dropped by name (guarded with `OBJECT_ID`, so a second run does not
   stop there), followed by a short run-time sweep of `sys.foreign_keys` that
   removes any other key still pointing at the table. The sweep covers a key
   added after the schema was read, or on a database that was never read (a
   stored snapshot standing in for it); without it that key would make
   `DROP TABLE` fail.

References are read from the SQL text of each object (comments and string
literals are skipped; an unqualified name means the object's own schema, then
`dbo`), so a stored snapshot is ordered the same way as a live database. Two
objects that use each other cannot be ordered; the script keeps going and puts a
`-- Warning: Circular dependency ...` line under its header.

#### Dependency check

Ordering only helps when every dependency is visible to it. After ordering, the
script is checked for what still depends on an object it drops, in the objects
that stay behind, and the result comes back as `issues` next to `script` (and
`ObjectCount`) in the response of `POST /api/schema-compare/script`:

```json
{ "script": "...", "objectCount": 3, "issues": [
  { "severity": "Blocked", "code": "default-depends", "subject": "Table [dbo].[Orders]",
    "message": "Default constraint [DF_Orders_Tax] on Table [dbo].[Orders] ([Tax]) uses Function [dbo].[fnTax], so the DROP will fail. ..." } ] }
```

- `Blocked`: the script will fail at that DROP. `schema-bound-dependent` (a view,
  function or procedure created `WITH SCHEMABINDING` that the script does not
  change), `default-depends`, `check-depends` and `computed-column-depends` (a
  constraint or computed column of a table that stays, using a dropped function
  or sequence), `column-uses-type` (a column declared with a dropped alias type)
  and `schema-not-empty` (a dropped schema that still holds objects).
- `Warning`: the script runs but leaves something broken. `dependent-left-behind`
  (a view, procedure, function, synonym or trigger that still mentions a dropped
  object, as a schema-qualified name), `circular-dependency` and `column-renamed`
  (see below).
- `Info`: what the script already handles, such as `foreign-key-dropped` or
  `data-loss-check`.

Dependents that the script itself rewrites first (a view changed to its source
definition, a CHECK or computed column replaced or dropped) do not count. A
trigger goes with its table and is never reported for it. `Blocked` and
`Warning` issues are also written as `-- Blocked:` / `-- Warning:` comment lines
under the script's header, and the migration draft lists them in its `warnings`.
Only schema-qualified names count as references (a bare name could be a column
or an alias), which is also how SQL Server requires bound references to be
written.

#### Update script options

Two members of `options` (all optional, default `false`) shape the script:

- `blockOnPossibleDataLoss`: with `includeDrops`, the script opens with a batch
  that throws before any changes if a table affected by a table or stored column
  drop holds rows. Drops on empty tables proceed. The application's runner stops at the first
  failing batch; in a tool that carries on after an error, run the script with
  stop on error turned on. It applies to the Down block of a migration draft too.
- `matchSourceColumnOrder`: a different column order counts as a difference
  (without it only the set of columns matters), and an existing table whose order
  differs, or that gains a column anywhere but the end, is rebuilt through a
  temporary table after its other column changes. Available source columns are
  placed in source order. If drops are disabled, destination-only columns keep
  their relative order at the end. The rebuild uses the same mechanism as `reorder-columns-script`
  produces and refuses the same unsupported features, with a SQL error that
  leaves the original table intact. New tables are created in source order and
  are not rebuilt.

Views, procedures, functions and triggers are scripted as `CREATE OR ALTER`,
including definitions that start with a header comment (the comment is kept).

For existing tables, structurally identical constraints with different names are
renamed on the destination to the source names using guarded `sp_rename`
statements. This includes primary keys, unique, check, foreign-key and default
constraints, with explicit or generated names. Only unambiguous matches are
renamed; pairs whose names are both ignored remain unchanged. Renames preserve
data and indexes, skip constraints already renamed, and stop if the new name is
taken. Migration drafts
include the matching renames in Up and their reversals in Down.

Columns that were renamed are renamed, not added. A column the destination lacks
that carries a **named default constraint** which the destination has on a
differently named column of an otherwise identical definition is one column
(SQL Server keeps a default's name when the column is renamed, and the name is
unique, so adding the "new" column would fail with *There is already an object
named ...*). The script runs a guarded `sp_rename ... 'COLUMN'` (skipped when it
was already done), keeps the data, and compares everything after it with the
column under its new name; the change is reported as a `column-renamed` warning
because views, procedures and application code that use the old name must change
with it. A CHECK constraint that uses the column is dropped and added again
around the rename in one transaction, because `sp_rename` refuses such a column;
a computed column that uses it makes the rename a commented review step. Columns
are never paired by shape alone, only by the shared constraint name. The Down
block of a migration draft renames the column back.

A new column whose named default would still clash with another object's name in
the schema (and is not a rename) is added with SQL Server choosing the name, with
a comment saying so. A column declared with an alias type is scripted without the
`COLLATE` clause the catalog reports for it, which SQL Server rejects.

Views, procedures, functions and triggers are scripted under the name the object
has now. `sp_rename` leaves the old name in the stored definition (`CREATE
PROCEDURE <old name>`), which would otherwise create a second object; comparing
two such definitions ignores how the header spells the object's name.

Existing tables also support these changes:

- With `includeDrops`, remove destination-only stored columns by copying retained
  columns into a replacement table and verifying the row count before the swap.
  The rebuild preserves identity values and recreates the retained metadata.
  Defaults on removed columns and destination-only rowstore indexes that use
  them are omitted. Other dependencies that prevent the rebuild cause a rollback.
- Add defaults using `ALTER TABLE ... ADD ... DEFAULT ... FOR` and drop defaults
  removed from a retained column. Replacing a default drops the old constraint
  and adds the new one in a transaction. Existing row values are preserved.
- Add computed columns using `ADD ... AS ...`. Changes between computed
  expressions use a guarded, transactional DROP/ADD; ordinary stored-column
  conversions remain commented data-migration steps. With `includeDrops`, an
  extra computed column can be removed; the script verifies that it is still
  computed before dropping it. Existing dependent indexes, schema-bound objects
  or constraints can block replacement/removal; SQL errors roll back that change.
  Column-level extended properties or explicit permissions require a dedicated
  migration so that they can be preserved.
- Add or replace CHECK constraints transactionally. Existing rows must satisfy
  a trusted replacement. A CHECK that depends on a deferred column change is
  emitted as a commented review step. Constraint extended properties require a
  dedicated migration so they can be preserved.
- Synchronize CHECK and foreign-key trust/disabled state without recreating an
  otherwise matching constraint. Trusting a constraint validates existing rows
  with `WITH CHECK CHECK CONSTRAINT`. Trust ignore options retain the destination
  trust state; disabled state is compared separately. Captures and CREATE scripts
  preserve `NOT FOR REPLICATION` and translate display markers such as
  `NOT TRUSTED` and `DISABLED` into valid SQL commands. See Microsoft's
  [constraint syntax](https://learn.microsoft.com/en-us/sql/t-sql/statements/alter-table-table-constraint-transact-sql?view=sql-server-ver17).

The optional `ignoreCheckConstraintValueOrder` comparison rule (default `false`)
treats reordered string allowed-value lists for one column as equivalent, including
`CHECK ([Type]='bool' OR [Type]='text')` and
`CHECK ([Type] IN ('text','bool'))`. Enable **Ignore order of CHECK allowed values
(OR / IN)** in comparison options. The diff retains the original SQL. Literal
contents stay significant; mixed columns, mixed Unicode/non-Unicode literals,
functions and complex predicates are compared normally. This rule is independent
of the CHECK/FK trust ignore options and is retained in comparison presets.

The update script adds and replaces primary, unique and foreign key constraints.
With `includeDrops`, it also removes destination-only keys. Existing rows must
satisfy trusted foreign keys and new primary or unique keys. A failure rolls
back the key changes in that transaction. A key on a column awaiting review
is emitted as a commented step. Additional foreign keys that still reference
a changed primary or unique key, constraint metadata, and custom backing index
settings can require a dedicated migration. Destination-only CHECK constraint
removals still require review.

Resolve missing/extra columns with an update script before generating a reorder;
the column-order explanation lists which columns exist only on each side.

For existing tables with captured catalog parts, indexes present only in the
source are scripted as `CREATE INDEX`, after column additions. Existing index
names (including primary-key and unique-constraint backing indexes) are never
created again. An index that depends on a column change requiring review, or
would add a second clustered index, is emitted as a commented review step.

An index that exists on both sides under one name but is defined differently (other
key columns or sort directions, included columns, uniqueness or filter) is rebuilt in
place with `CREATE INDEX ... WITH (DROP_EXISTING = ON)`, which replaces it in one
statement inside a transaction. The key columns, `INCLUDE` columns, uniqueness and
filter come from the source. The catalog text carries nothing else, so the
destination index's fill factor, padding, duplicate-key, statistics and lock options
and filegroup are read from it when the script runs and kept. An index that is partitioned, compressed or uses sequential-key optimisation
stops the script with an explanation rather than being reset, and a build that fails
(for example a new unique key that existing rows break, or a foreign key that
needs the old index) rolls back and leaves the old index. A change between
clustered and nonclustered, and columnstore, XML and spatial indexes, remain
commented review steps. Snapshots captured before included columns were recorded
have no `INCLUDE` clause, so when only the destination index has included columns
the rebuild is a commented review step rather than a removal of those columns.

With `includeDrops`, the script removes destination-only rowstore indexes on
selected tables, including filtered unique indexes. These drops run after planned
foreign-key removals. An index whose captured definition has changed, still
supports a foreign key, or has extended properties causes a rollback. Special
index types and a standalone clustered index whose replacement needs review
remain commented steps. Migration drafts apply the same rules to index removals.

When the `ignoreColumnCollation` option is set, column `COLLATE` clauses are
also left out of the SQL that is written (new tables and added columns), so
columns take the destination database's default collation. A `COLLATE` inside
a computed column or a `DEFAULT` expression is part of that expression and stays.

## Ignored constraint names (schema compare)

SQL Server names an unnamed constraint `<PK|UQ|FK|CK|DF>__<table>[__<column>]__<hash>`
(for example `PK__Orders__3213E83F1A2B3C4D`), so the same constraint carries a
different name in every database and always shows up as a difference. An
override tells schema compare to ignore one such name on one table. Overrides
are stored on the server, shared by all users, and apply to every compare and
update script, whichever connections or snapshots are involved.

Only tables are affected. An ignored constraint is shown as
`CONSTRAINT [<ignored name>] ...` in both definitions, so its type, columns,
references and options are still compared - only the name is disregarded.
Snapshots captured before table constraints were stored in them are compared
exactly as captured.

When a table differs only because two constraints have different
auto-generated looking names (same kind and same definition otherwise), the
`SchemaObjectView` returned by `POST /api/schema-compare` carries them:

```json
{ "key": "Table|dbo|Orders", "status": "Different", "...": "...",
  "nameMismatches": [ { "kind": "PRIMARY KEY", "sourceName": "PK__Orders__3213E83F1A2B3C4D", "destinationName": "PK__Orders__3213E83F9F8E7D6C", "suggestedName": "PK_Orders" } ] }
```
`kind` is `PRIMARY KEY`, `UNIQUE`, `CHECK` or `FOREIGN KEY`. `suggestedName`
follows `PK_<table>`, `UQ_<table>_<columns>`, `FK_<table>_<columns>`,
`CK_<table>_<column>`. Explicit names that differ (`PK_Orders` vs `PK_Order`)
are real differences and are not offered.

### `GET /api/schema-compare/name-overrides`
```json
[ { "id": "<guid>", "objectKey": "Table|dbo|Orders", "schema": "dbo", "table": "Orders", "constraintName": "PK__Orders__3213E83F1A2B3C4D", "createdBy": "EXAMPLE\alex", "createdAt": "2026-..." } ]
```

### `POST /api/schema-compare/name-overrides`
```json
// request
{ "objectKey": "Table|dbo|Orders", "constraintNames": ["PK__Orders__3213E83F1A2B3C4D", "PK__Orders__3213E83F9F8E7D6C"] }
```
Ignore both names of a mismatch pair. Idempotent: a name that is already
ignored for the table is left as it is. The response lists the override for
each requested name (same shape as the `GET`). `objectKey` must be a table
(`Table|<schema>|<name>`); 1-100 names of at most 128 characters.

### `DELETE /api/schema-compare/name-overrides/{id}`
Stops ignoring a name. `204` on success, `404` if it does not exist.

### `POST /api/schema-compare/rename-script`
The alternative to ignoring a mismatch: give each pair one chosen name on both
databases, so they match for real. Returns a script per database; **nothing is
executed** - review them and run each on its own database through the approved
deployment process.

```json
// request
{ "source": { "targetId": "<guid>" }, "destination": { "targetId": "<guid>" },
  "objectKey": "Table|dbo|Orders",
  "renames": [ { "sourceName": "PK__Orders__3213E83F1A2B3C4D", "destinationName": "PK__Orders__3213E83F9F8E7D6C", "newName": "PK_Orders" } ] }
// response
{ "sourceLabel": "APP_EU_DEV", "destinationLabel": "APP_EU_TEST", "sourceScript": "...", "destinationScript": "..." }
```
Each statement uses `sp_rename` (metadata only: no data or index is rebuilt, and
foreign keys that reference a renamed primary key are untouched) and is guarded:
it is skipped when the constraint no longer exists under its old name, so the
script can be re-run, and it stops with an error if an object with the new name
already exists in the schema. A side that already has the chosen name gets only
a comment. Compare again after running both scripts and the pair is gone.

The constraints are looked up in freshly read schemas, so a script only names
constraints that exist on the side it is for; `400` otherwise (constraint not
found, kinds differ, invalid or duplicate new name, or a name another
constraint on the table already uses). A snapshot can stand in for either
side, but its script is for the live database it was captured from, so check
that database still matches.

## Match keys and column order (schema compare)

Schema Compare offers actions for one table or all eligible selected tables.

Table comparison ignores column order: the same column definitions, constraints,
and indexes compare as `Identical` even when column ordinals differ. Column order
within a key or index remains significant. The comparison and update-script
endpoints apply the supplied ignore rules, including delimiters, collations and
check/foreign-key trust state; SQL literal contents remain significant.
Case and whitespace inside SQL literals and whitespace inside quoted identifiers
remain significant. Comment ignoring handles nested block comments independently
of whitespace ignoring. After changing comparison rules or object scope in the
browser, compare again to refresh statuses and enable script generation.

Choose **Destination** or **Source**, edit the proposed constraint names if
needed, then generate and review the SQL. These endpoints read metadata and return scripts;
they never execute changes. A snapshot can supply either side; run a generated
script against the corresponding live database, not the snapshot itself.

Compare objects now also contain `renameMismatches` (the same shape as
`nameMismatches`, including explicitly named constraints and captured default
constraints) and `columnOrderMismatch`.
The latter is informational and remains available for explicit reorder scripts,
including when the table compares as `Identical`:

```json
{ "sourceColumns": ["Id", "Code"], "destinationColumns": ["Code", "Id"],
  "canReorder": true, "reason": null }
```

### `POST /api/schema-compare/rename-keys-script`

```json
{ "source": { "targetId": "<guid>" }, "destination": { "snapshotId": "<guid>" },
  "objectKeys": ["Table|dbo|Orders"], "targetSide": "Source",
  "renames": [{ "objectKey": "Table|dbo|Orders", "sourceName": "PK_Orders_Dev",
    "destinationName": "PK_Orders_Test", "newName": "PK_Orders" }] }
```

Renames all unambiguous primary, unique, foreign, check and default constraints
whose definitions match and whose names differ within the selected tables.
The chosen side uses editable proposed names such as `PK_Orders` and
`FK_Orders_UserId`, following the existing naming convention. Omit `renames`
to use the suggested names; provide an entry to override a pair's suggestion.
Names must be 1–128 characters without control characters. Proposals are
validated against freshly read schemas; stale, duplicate and conflicting
proposals are rejected. Generate a script for each side using the same proposals
to give both databases matching names. A constraint already using its proposed
name is skipped and excluded from `changeCount`. Display ignore options and
stored name overrides do not hide structural differences from this operation.
Missing keys and structurally different keys need an update migration; renaming
does not change their definitions. Default constraint names are available for
live connections and newly captured snapshots; older snapshots omit them.
The generated `sp_rename` statements check table ownership and name collisions
and run together in a transaction. `400` covers invalid endpoints, side,
selection, collisions, or no eligible renames.

### `POST /api/schema-compare/reorder-columns-script`

Uses the same request shape. Both tables must contain the same column names.
The chosen side adopts the other side's order while retaining its own current
definitions and rows. Each table is rebuilt in a separate transaction, with an
exclusive lock, explicit column lists, row count verification and rollback on
failure. The script preserves ordinary columns (including computed columns and
identity counters), named defaults, primary/unique/check constraints, inbound
and outbound foreign keys, their trust/disabled states, and conventional
indexes including filters, included columns, filegroups and supported options.
DML triggers (with their enabled/disabled state), table and column extended
properties, and explicit table/column permissions are read from the database
being changed, dropped with the old table and put back on the rebuilt one.
Rerunning a script whose column order already matches does not rebuild the table.

Requires SQL Server 2017+ and database `VIEW DEFINITION` permission. Plan a
maintenance window and enough transaction log space. Scripts stop before
changing tables with unsupported metadata: encrypted or CLR triggers and
triggers with a set firing order, permissions granted by a principal other than
`dbo`, extended properties on indexes or constraints, owner overrides,
schema-bound dependencies, security policies,
full text, user-created statistics, partitioning, compression, special indexes,
temporal/ledger/graph/replicated/CDC/change-tracked tables, sparse/masked/encrypted
columns, rowversion, typed XML, CLR types and other advanced settings. An empty
but previously used identity table also requires a dedicated reseed migration.
`400` covers different column sets, missing structured snapshot columns and
invalid selections. Unsupported runtime metadata raises a SQL error when the
reviewed script runs; the transaction leaves the original table intact.

Both endpoints return:

```json
{ "targetSide": "Source", "targetLabel": "Development", "script": "...",
  "objectCount": 2, "changeCount": 3 }
```

`changeCount` counts renamed constraints or reordered tables, respectively.
The SQL integration test can be enabled with `SQLDEPLOY_TEST_SQL_CONNECTION`.
It creates and removes only its own uniquely named test database.

### `POST /api/schema-compare/export`

A file for understanding a compare away from the databases, for example to
diagnose why a generated script fails. It takes the request of
`POST /api/schema-compare/script` (`source`, `destination`, `objectKeys`,
`includeDrops`, `objectTypes`, `options`; leave `objectKeys` out to cover every
change) and returns `application/json` as an attachment named
`schema-compare-<source>-to-<destination>-<yyyyMMdd-HHmmss>.json`. It reads the
databases like a compare does and never changes anything. `400` covers the same
endpoint problems as the other schema compare requests.

| Property | Content |
| --- | --- |
| `format`, `version`, `generatedAtUtc`, `generatedBy`, `application`, `notice` | What the file is and who produced it. |
| `request` | Both sides' label and kind (`connection` or `snapshot`), the object types, selected keys, `includeDrops` and `options`. |
| `summary` | Object counts by status, and how many `Blocked` and `Warning` issues the script has. |
| `updateScript` | `text`, the script's `issues` (see [Dependency check](#dependency-check)), `createOrder` and `dropOrder`, or an `error` if it could not be built. |
| `diagnostics` | For a live side: the foreign keys the database has that the compare did not capture (`destinationForeignKeysNotCaptured`, `sourceForeignKeysNotCaptured`). |
| `comparison` | Every object's key, type, status and name/column-order mismatches (no definitions). |
| `liveCatalog` | For a connection: server version, compatibility level, collation, every foreign key, schema-dependency rows (`sys.sql_expression_dependencies`, up to 20 000) and table features that block or change a `DROP`/rebuild (system-versioned, memory-optimized, CDC, replication, change tracking, full-text, row-level security). Read-only system-view queries; a failure is reported in `error` instead of failing the export. |
| `source`, `destination` | `label`, `kind` and `objects`: every captured object, in the shape of a stored snapshot. |

`source.objects` and `destination.objects` load back with the code that reads a
stored schema snapshot, so a reported problem can be replayed offline by feeding
them to the compare and script builders. The file holds object definitions
(tables, views, procedures, functions...) but no connection strings and no table
data; connection errors are redacted. Share it only where those definitions may
be seen.

## Schema compare → migration draft

### `POST /api/schema-compare/migration`
Drafts the text of a migration file from a comparison. Same `source`, `destination`,
`objectKeys`, `includeDrops`, `objectTypes` and `options` as `POST /api/schema-compare/script`,
plus optional `version` (letters, digits, `.` and `-` only; default a UTC timestamp
`yyyyMMddHHmmss`) and `name` (a free-text label turned into the file name's slug).

The **Up** block is the update script (it makes the destination match the source). The
**Down** block is the same comparison run backwards, always with drops enabled so that
whatever Up created is removed again; objects that exist only on the destination are left
out of both blocks unless `includeDrops` is true. Nothing is saved or run.

```json
// response
{
  "fileName": "20261015093000_schema_sync.sql",
  "version": "20261015093000",
  "content": "-- +migrate Up\n…\n-- +migrate Down\n…",
  "objectCount": 3,
  "warnings": ["2 change(s) in the Up script are only comments for you to review …"]
}
```

`warnings` identify changes that need manual SQL. Schema Compare can widen an `int`
identity column to `bigint` in place when its dependencies allow it. Narrowing it in the
Down block requires review. Recover any rows removed by Up separately. Save the draft with
`POST /api/migrations`, then test it with a transaction dry run and **Verify migration**
([fleet.md](fleet.md)). A bad `version` returns `400`.

## Migrations

### `GET /api/migrations/lint`
Advisory static checks over the migration files. Pass the optional `engine` (defaults to `sqlserver`) and repeated `versions` query parameters: `[{ "version", "file", "worst", "findings": [{ "severity", "code", "message", "line" }] }]`.
`severity` is `High` (data loss or effects beyond the database), `Warning` or `Info`; `worst`
is the highest present or `null`. `line` is 1-based within the Up or Down script, not the
file; findings from the Down script start with `(Down script)`. See
[migrations.md](migrations.md#static-checks). The same findings are included, per script, in
the approval preview. They never block a request. Native checks report transaction-policy violations, missing rollback and external mode; they do not parse native SQL or guarantee safety. Frozen release findings remain the SQL Server advisory artifact; approval checks native SQL for a native deployment.

### `POST /api/migrations/adapt`
Rewrites script text that manages its own transactions (or switches database) so it
passes the migration transaction policy: `{ "content": "...", "fileName": "0003_x.sql", "engine": "sqlserver" }`. PostgreSQL and MySQL perform a transaction-policy check without rewriting the text.
(`fileName` is optional and only names the migration in messages). Nothing is saved.
Returns `{ "sql", "mode", "deployable", "changed", "changes": [...], "warnings": [...] }`:
an outer `BEGIN TRAN`/`COMMIT` pair is commented out and the script stays `Atomic`; other
transaction control, or statements that cannot run in a transaction, get
`-- +migrate Transaction External`; a leading `USE` is commented out. `deployable` is
`false` when the policy would still reject the result. Empty content or more than 10 MB
returns `400`. See [migrations.md](migrations.md#adapting-a-script-that-manages-its-own-transactions).

### `POST /api/migrations`
Saves migration text as a new file: `{ "fileName", "content", "overwrite": false }`. The name
is stripped of any path, `.sql` is appended if missing, and a leading dot is refused. Unlike
`/upload` it returns `409 Conflict` if a file with that name exists **or another file already
uses the same version** (text before the first underscore), unless `overwrite` is `true`.
Max 10 MB. Optional `metadata: {"topic":"Orders", "releaseVersion":"1.0", "step":2}`
sets grouping and execution order. Returns `{ "file", "version" }`.

### `GET /api/migrations`
Lists every `.sql` file in the selected workspace, ordered by topic, version group,
numeric step, migration ID and filename:
`[{ "file", "version", "hasDown", "modifiedAt", "topic", "releaseVersion", "step", "revision" }]`. Files remain available until
explicitly deleted. Deploy and Pipelines use this list to select versions.

### `GET /api/migrations/{fileName}`
Returns the full file as `{ "file", "version", "content", "revision", "topic", "releaseVersion", "step" }`.
`revision` is a SHA-256 digest covering the complete text and grouping metadata, including Up/Down markers,
used to detect changes made after a script was opened. The file name must be a
single `.sql` name without path components or a leading dot. Missing file: `404`;
invalid name: `400`. URL-encode the file name.

### `PUT /api/migrations/{fileName}`
Updates the SQL in an existing file without renaming it or changing its version:
`{ "content": "...", "revision": "<revision returned by GET>" }`.
Optional `metadata: {topic, releaseVersion, step}` replaces the grouping fields;
omitting metadata preserves them. Topic and version group permit 100 characters,
and step is an integer from 0 to 2147483647. Metadata changes preserve SQL hashes.
Content must be nonempty and at most 10 MB in UTF-8. Returns the updated script
in the same shape as `GET`, with a new revision. Missing file: `404`; invalid
name, missing revision or invalid content: `400`; changed file: `409`. Preserve
your edits and reopen the latest file after a conflict. Writes replace the file
atomically so readers do not see partially written SQL.

### `PUT /api/migrations/metadata`
Update metadata for 1–100 distinct scripts with
`{scripts:[{file, revision, metadata:{topic, releaseVersion, step}}]}`.
Every item must pass validation and revision checks before any metadata changes.
Missing file: `404`; invalid input: `400`; stale revision: `409`.
Returns the updated migration list. Requires workspace Deploy permission.

### Personal scripts in a project
Project members with Deploy permission can use `GET /api/migrations/personal`
to list their own personal scripts, and `GET /api/migrations/personal/{fileName}`
to preview SQL. These endpoints never accept another user's workspace ID.
`POST /api/migrations/from-personal` accepts 1–100 distinct `{scripts:[{file, revision}]}`
and copies SQL plus metadata to the current project, returning `{versions:[...]}`.
Existing identical copies are reused. Conflicting project names/IDs or changed
personal sources return `409` before copying; missing personal scripts return `404`.
Personal originals and histories stay private. Deployment is requested separately.

### `DELETE /api/migrations/{fileName}?revision={revision}`
Deletes the saved file after checking the revision from `GET`. Returns `204`;
missing file: `404`; invalid name or missing revision: `400`; changed file: `409`.
No database changes are reversed. The Down script is removed with the file,
while persisted deployment history and captured SQL remain available. Editing
or deleting does not check pending deployment dependencies; changing an already
applied Up script causes drift. See [migration management](migrations.md#managing-migration-scripts).

### `POST /api/migrations/upload`
`multipart/form-data`, field name `file`. Must end in `.sql`, max 10 MB.
Saved as-is (with filename sanitized) into the migrations folder, where it
stays available to later deployments. Returns
`{ "file": "<saved-filename>", "version": "<parsed-version>" }`.

## Deployments

### `GET /api/deployments`
Lists the most recent 200 deployments (newest first): id, mode, status
(`PendingApproval`/`Scheduled`/`Queued`/`Running`/`Succeeded`/`Failed`/`RolledBack`/`Rejected`/`Blocked`/`Cancelled`),
requester, target count, `toVersion`, approver and `scheduledForUtc` (when set).

### `GET /api/deployments/{id}/preview`
What an approver reviews for a `PendingApproval` deployment (approver group only; `409`
otherwise): its connections, and for each migration the exact script (Up for Apply, Down for
Rollback) with its static-check `findings` (see
[`GET /api/migrations/lint`](#get-apimigrationslint)), plus `scheduledForUtc`.

### `GET /api/deployments/{id}/scripts`
Returns the saved migration SQL for each execution attempt, ordered by capture
time: `[{ id, targetId, targetName, version, fileName, direction, sql, capturedAt }]`.
`direction` is `Up` or `Down`; automatic compensating rollbacks are included.
The stored SQL is the text handed to the executor, independent of subsequent
migration file edits/deletions or connection renames/deletions. Already-applied
migrations skipped on a target are not captured. Dry-run and failed attempts
are captured too; use deployment mode, target status, and logs for the outcome.
Existing deployments without captured scripts return `[]`; a missing deployment
returns `404`. Uses the same authentication as deployment history.

### `GET /api/deployments/{id}`
Full detail for one deployment: its fields plus `targets` (per-target
status, `startedAt`/`finishedAt`, and the last message/error for that
target) and `logs` (every log line recorded for it, in order, with the
target's saved server name). SQL `PRINT` messages, affected-row counts, and
every `SELECT` result set produced while applying or rolling back migrations
are included in those logs. This is the
persisted record — it's available after the SignalR stream for a run has
ended or after an API restart, not just while a run is in flight.

### `POST /api/deployments`
Requests a deployment across the given targets.

- `Apply` and `Rollback` have real side effects and require approval:
  the request is persisted with `status: "PendingApproval"` and **does
  not run** until a subsequent `POST /api/deployments/{id}/approve`.
- `DryRunCompile` and `DryRunTransaction` have no lasting side effects
  (the latter runs inside a transaction it always rolls back) and start
  immediately (`status: "Queued"`), same as before this endpoint existed.

Once running (immediately for dry-runs, or after approval for
Apply/Rollback), use the SignalR hub below to watch live progress, or poll
`GET /api/deployments/{id}` for the persisted record (both are populated
from the same events).

```json
// request
{
  "mode": "Apply",              // "Apply" | "DryRunCompile" | "DryRunTransaction" | "Rollback"
  "targetIds": ["<guid>", "..."],
  "versions": null,             // optional: restrict Apply/dry-run to these migration versions; null/empty = every script in the migrations folder not yet applied to a target (the UI always sends an explicit list)
  "toVersion": null,            // required for "Rollback": roll back everything applied after this version
  "scheduledForUtc": null       // optional, Apply/Rollback only: start no earlier than this instant (see below)
}
```

**Scheduling.** `scheduledForUtc` is an ISO-8601 instant (a value without a zone is read as
UTC). It must be in the future (a minute of clock skew is tolerated) and at most 60 days
ahead, and only `Apply`/`Rollback` accept it (`400` otherwise). Scheduling does not skip
approval: the request is still `PendingApproval`. When an approver approves it before the time,
it becomes `Scheduled` instead of starting; `DeploymentSchedulerWorker` (checks every 15
seconds, `Deployment:SchedulerIntervalSeconds`) then starts it once the time arrives. If the
time has just passed (within `Deployment:ScheduleGraceMinutes`, default 30) it starts
immediately on approval; approving it later than that returns `409`. A scheduled deployment
that is more than the grace period late, because the service was not running, is
**cancelled rather than run late** (`cancelledBy` is `scheduler`).

```json
// response
{ "deploymentId": "<guid>", "status": "PendingApproval" }   // Apply/Rollback
{ "deploymentId": "<guid>", "status": "Queued" }             // DryRunCompile/DryRunTransaction
```

### `POST /api/deployments/{id}/approve`
Approves a `PendingApproval` deployment and starts it running. Requires
`ApproverGroup` membership (`403` otherwise) and rejects self-approval (`403`
if the caller is the deployment's `requestedBy`) — see
[security.md](security.md). Records `approvedBy`/`approvedAt`. Returns
`409 Conflict` if the deployment isn't currently `PendingApproval`.

### `POST /api/deployments/{id}/reject`
Rejects a `PendingApproval` deployment; it never runs. Requires
`ApproverGroup` membership (`403` otherwise). Optional body
`{ "reason": "..." }`. Returns `409 Conflict` if the deployment isn't
currently `PendingApproval`.

### `POST /api/deployments/{id}/cancel`
Cancels a deployment. The requester can cancel their own; an approver (`ApproverGroup`) can
cancel anyone's; anyone else gets `403`. Optional body `{ "reason": "..." }` (at most 4000
characters).

- `PendingApproval`, `Scheduled` or `Queued`: sets the status to `Cancelled` immediately and
  records `cancelledBy`, `cancelledAt` and `cancelReason`; the `Blocked` stages after it are
  cancelled too. The change is a conditional update, so it cannot overwrite the scheduler's or
  a worker's claim on a deployment that is just starting (`409`: refresh and retry).
- `Running`: records the request (`cancellationRequestedAtUtc`, `cancellationRequestedBy`,
  `cancelReason`) and answers `202 Accepted`. The status stays `Running` until the worker
  stops the active command and settles the outcome from the step journal: `Cancelled` (nothing
  committed), `PartiallyApplied` (earlier migrations committed) or `NeedsReconciliation` (a
  command was interrupted, so its outcome is unproven; reconcile before another request). A
  repeated request is accepted and keeps the first request's time.
- Finished deployments return `409 Conflict`.

### `POST /api/deployments/{id}/pause` and `POST /api/deployments/{id}/resume`
Pause or resume a `Queued` or `Running` deployment (same permission as cancel; `409` for any
other status or once a cancellation was requested). Pause is persisted and survives a restart.
Each connection stops *before its next migration* and shows the status `Paused`; SQL already
running continues, and a paused connection keeps its database write lock and server slot until
the run is resumed or cancelled. A deployment that is paused while `Queued` pauses before its
first migration. Both calls are audited (`PauseDeployment`, `ResumeDeployment`).

`GET /api/deployments/{id}` also returns `scheduledForUtc`, `cancelledBy`, `cancelledAt`,
`cancelReason`, `cancellationRequestedAtUtc`, `cancellationRequestedBy`, `pauseRequestedAtUtc`,
`pauseRequestedBy`, `canControl` (whether the caller may pause, resume or cancel it now) and
`logsTruncated` (the response holds the newest 5000 log entries; older ones remain stored).

## Pipelines (staged rollout)

A pipeline is an ordered sequence of stages — e.g. Dev → QA → Prod — where
each stage is an ordinary deployment (same `Mode`/`Versions`/`ToVersion`,
its own `TargetIds`) and stage N+1 only unblocks once stage N's deployment
**succeeds**. If a stage fails, is rolled back, or is rejected, every later
stage still `Blocked` is automatically marked `Cancelled` — a pipeline never
leaves a dangling stage that will never run.

### `POST /api/pipelines`
```json
// request
{
  "label": "Migration 0007 rollout",   // optional, for display only
  "mode": "Apply",
  "versions": [],
  "toVersion": null,
  "stages": [
    { "name": "Dev",  "targetIds": ["<guid>"] },
    { "name": "QA",   "targetIds": ["<guid>", "<guid>"] },
    { "name": "Prod", "targetIds": ["<guid>", "<guid>"] }
  ]
}
```
Creates one `Deployment` per stage. Stage 0 starts exactly like
`POST /api/deployments` would (`PendingApproval` for Apply/Rollback,
`Queued`/running immediately for DryRun*); every later stage starts
`Blocked`. Approve/reject a pending stage with the same
`POST /api/deployments/{id}/approve` / `.../reject` endpoints used for a
standalone deployment — there's no separate pipeline-level approve.
Returns `{ "pipelineId": "<guid>", "stageDeploymentIds": ["<guid>", ...] }`.

### `GET /api/pipelines`
Lists pipelines with an `overallStatus` rolled up from their stages
(`Failed` if any stage failed/rolled back/was rejected; `Succeeded` if
every stage succeeded; otherwise the status of the first stage that isn't
already done).

### `GET /api/pipelines/{id}`
Full detail: each stage's index, name, linked `deploymentId`, `status`,
and target count. Fetch `GET /api/deployments/{deploymentId}` for a
stage's own per-target status and logs.

## Fleet

Cross-connection views and the sandbox round-trip check. Behaviour and safety rules are in
[fleet.md](fleet.md).

### `POST /api/fleet/status`
Body `{ "targetIds": [...], "tags": [...] }` (both optional; explicit ids win, then tags
matched case-insensitively, else every connection). Read-only. `400` if nothing matches.

```json
{
  "generatedAt": "…Z",
  "migrations": [ { "version": "0001", "file": "0001_orders.sql", "hasDown": true, "duplicate": false, "missingFile": false } ],
  "targets": [ {
    "targetId": "<guid>", "targetName": "QA", "tags": ["QA"], "error": null, "hasHistoryTable": true,
    "cells": { "0001": { "state": "Applied", "appliedAt": "…Z", "appliedBy": "CORP\\alice" } },
    "applied": 1, "pending": 0, "drifted": 0, "orphaned": 0
  } ]
}
```

`state` is `Applied`, `Pending`, `Drifted` or `Orphaned`. A connection that cannot be reached
has `error` set and no `cells`.

### Orphaned migration history cleanup

`GET /api/fleet/orphaned-history/{targetId}` returns
`{targetId,targetName,entries:[{version,revision,appliedAt,appliedBy}]}` for missing
workspace scripts. It reads history without creating internal tables.

`POST /api/fleet/orphaned-history/delete` accepts
`{targetId,entries:[{version,revision}],confirmed:true}`. Select 1–1000 distinct
entries using the current preview revisions. Both endpoints require Query and
Deploy permission; deletion requires a write-capable connection credential.
Unconfirmed, stale, or restored-script entries return `400`; unavailable targets
return `404`, and unresolved deployment history returns `409`. The target migration
lock and SQL transaction cover revalidation and deletion. Only selected history
rows are removed; migration SQL and deployment logs are retained. Success returns
`{targetId,deletedVersions}`. Refresh Fleet before retrying an uncertain outcome.

### `POST /api/fleet/drift`
Body `{ "snapshotId", "targetIds"?, "tags"?, "objectTypes"?, "options"? }`. Compares a stored
snapshot with each connection. Returns `{ snapshotId, snapshotLabel, objectTypes,
baselineObjectCount, generatedAt, targets: [{ targetId, targetName, tags, error, identical,
different, missing, extra, inSync, objects: [{ key, type, status }], objectsTruncated }] }`
with `status` `Different`, `Missing` or `Extra`. `400` for an unknown snapshot or no matching
connection.

### `GET /api/fleet/verify-settings`
`{ "allowedTags": ["SCRATCH", "SANDBOX", "VERIFY"] }`

### `POST /api/fleet/verify`
Body `{ "scratchTargetId", "versions": ["0001"] }`. **Changes the scratch database** (applies
then rolls back the migrations). `400` unless the connection carries an allowed tag or if
`versions` is empty; `409` if a verification is already running on it. A migration problem
(missing file, no Down script, already applied on the scratch database, a failing Up or Down)
is returned as a `200` result with `passed: false`, not an error status.

```json
{ "passed": false, "scratchTargetName": "Sandbox", "versions": ["0001"], "upChangedObjects": 1,
  "steps": [ { "name": "Apply Down", "status": "Passed", "detail": "Rolled back 0001." },
             { "name": "Compare schema", "status": "Failed", "detail": "1 object(s) differ after Down." } ],
  "differences": [ { "key": "Table|dbo|Orders", "type": "Table", "status": "Left behind by Down (it did not exist before Up)" } ],
  "log": ["Applying migration 0001.", "…"] }
```

## Notifications

### `GET /api/notifications/status`
`{ webhook, webhookFormat, email, events, baseUrl }` — which channels are configured. Never
returns the webhook address or mail settings. See [notifications.md](notifications.md).

### `POST /api/notifications/test`
Approver group only. Sends a test message to every configured channel; returns
`{ sent, channels, errors }`.

## Live logs — SignalR hub `/hubs/logs`

No auth, no groups — every connected client receives every event from every
deployment. Connect and filter client-side by `deploymentId` (as the Deploy
page does).

Event name: `"log"`, payload:

```json
{ "deploymentId": "<guid>", "targetId": "<guid|empty>", "level": "info|success|warn|error", "message": "...", "ts": "2026-...Z" }
```

`targetId` is `Guid.Empty` for deployment-wide messages (e.g. the
compensating-rollback notice), and a real target ID for per-target progress.

## Explicit credential selection

Workspace API calls accept `X-SqlDeploy-Profiles`, a JSON object mapping target
UUIDs to saved profile UUIDs. All selections remain subject to the operation's
workspace permissions, ownership, purpose and background grants. Invalid,
expired or disabled explicit selections fail without falling back.

`POST /api/queries`, `POST /api/deployments`, and `POST /api/pipelines` also accept
`profileSelections` with the same mapping. A body selection overrides the header
for that target. Single-target query bodies accept `profileId`; connection tests
accept `?profileId=<uuid>`. Git Sync create/update bodies accept `profileId`.
Background bindings retain the actual selected entry and are revalidated before
work starts. Never send connection strings or secrets in these selection fields.
