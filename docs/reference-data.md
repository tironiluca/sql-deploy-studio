# Reference data comparison

Use **Reference Data** to select one or more lookup/configuration tables from a
single source and generate inserts and updates for a destination on the same
engine (SQL Server, PostgreSQL, or MySQL). Select up to
20 tables using the searchable source catalog. Tables without primary keys are
unavailable. Primary keys (including composite key order) must match on both
connections. Identity primary keys are preserved automatically. Native engines use exact
metadata names. For MySQL, use the logical schema `current` on both connections;
each connection reads its selected database and only InnoDB tables are supported.

The preview lists tables in dependency order, derived from enabled foreign keys
on both databases. Parent tables are written before children; rollback uses the
reverse order. Destination-only rows are retained. Cyclic dependencies and
self-referencing tables require a dedicated migration. Referenced tables outside
the selection must already contain the required keys. Constraints and triggers
remain active, so changes to referenced unique values may need a dedicated
migration too. Row selections must include any prerequisite inserts.

Generate a reviewed data migration, then choose **Open update script in Query**
to open its current, edited forward SQL in a new query tab with only the
destination connection enabled (and selected for autocomplete). The Query script
has its own transaction and omits the migration's
Down SQL. Run the entire native script and roll back on error; the application
closes the native query session on failure. Opening a script does not execute it.
Alternatively, save it as a
migration and use Deploy for release approval and SQL validation.
The selection, comparison and edited draft are retained when switching between
Reference Data and Query; changing workspaces or reloading clears them.

Enable **Manual single-table comparison** for custom keys, ignored columns,
explicit identity behavior and selected deletes. Exclude secret or unsupported
columns through this mode before capturing data.

The schema, table, key and ignored-column fields suggest names as you type. The
suggestions come from the **source** connection's catalog (the same read-only
metadata as the Query page's object explorer) and need the Query permission.
Choosing a known table loads its columns; computed, generated and rowversion
columns are not offered, and a column chosen as a key is not offered as ignored
(or the reverse). Suggestions never restrict input: if metadata cannot be
loaded, or the table exists only on the destination, type the names by hand.
Source and destination must have compatible column metadata. Declare unique,
non-NULL keys and explicitly select ordinal string comparison (`Ordinal` or
`OrdinalIgnoreCase`); these rules do not inherit a server's default collation.
NULL and empty text differ. Ignored columns are outside comparison and recovery
guarantees. Exclude secrets before capturing config data.

Supported values: integer types, decimal/numeric with precision at most 28,
money/smallmoney, bit, bounded char/varchar/nchar/nvarchar, GUID, date/time and
datetime types, and bounded binary/varbinary. Floating point, XML, specialized
types, unbounded/max columns and larger decimals require dedicated migrations.
Computed, generated and rowversion columns are excluded and cannot be keys.
PostgreSQL and MySQL support bounded text and binary values, integral types,
declared decimals (precision up to 28), and date/datetime values without time
zones. PostgreSQL also supports booleans and UUIDs. Unsupported types such as
arrays, JSON, floating-point, timezone-aware timestamps, and custom types must
be explicitly ignored (when not keys) or migrated separately.
Captures allow at most 64 columns and 2,000 rows (the UI uses 1,000), with bounded
cell and total payload sizes. Comparison rejects truncated captures.

Choose identity behavior explicitly: **Reject**, **Preserve** (identity columns
must be keys and the script uses SQL Server `IDENTITY_INSERT`, PostgreSQL
`OVERRIDING SYSTEM VALUE`, or ordinary explicit MySQL identity inserts), or
**Ignore** (use other
declared keys and let the destination allocate identities). Ignored identity
values and identity counters are outside Up/Down restoration guarantees.
PostgreSQL identity/serial sequences are not advanced by explicit key inserts;
review sequence maintenance before any subsequent ordinary insert.
Ignored required columns must have suitable destination defaults, or inserts
will fail and roll back. Relationships, triggers and constraints remain active;
test the migration in a disposable database before approval.

Previews belong to the creating account within the workspace and expire after
30 minutes. Captured row payloads are encrypted at rest. Generation rechecks
target and profile revisions, current authorization and both data fingerprints.
Changing data, credential selections or connection bindings requires a fresh
comparison. Deletes require both explicit enablement and selected row IDs.

Generated Up and Down scripts require an atomic migration transaction. They
lock the destination table (MySQL: InnoDB locking read in an atomic
repeatable-read or serializable transaction), check the compared column metadata and every
compared row plus row count before writing, and check the resulting state.
Changed rows block execution after approval as well as before generation.
The lock can block other clients; use small reference tables and maintenance
windows. String values are emitted as Unicode binary conversions so SQL quotes
or migration markers in data cannot become commands or parser directives.

Save the draft through **Migration Scripts**, freeze a release, create the
reviewed target plan and use the normal approval and SQL validation gates.
Neither comparison nor draft generation runs data writes. SQL in a saved draft
and immutable release contains the reviewed data payload and follows normal
artifact access/retention rules.

API: `GET /api/reference-data/targets/{targetId}/tables` reads table names,
ordered primary keys and enabled foreign-key column mappings from the catalog.
`POST /api/reference-data/compare-tables` accepts `sourceTargetId`,
`destinationTargetId`, `tables: [{schema, table}]`, `stringComparison` and
`maxRows`. The preview contains ordered per-table columns and changes with
table-specific row IDs. Captures have a combined 4-million-character limit.
Generation rechecks primary keys and relationships as well as data.

`POST /api/reference-data/compare` accepts `sourceTargetId`,
`destinationTargetId`, and `table` with `schema`, `table`, `keys`,
`ignoredColumns`, `stringComparison`, `identityMode`, and `maxRows`.
`POST /api/reference-data/{id}/migration` requires Query and Deploy permissions
and accepts `{fingerprint, changeIds, includeDeletes}`. It returns the same
migration draft shape as Schema Compare, plus `querySql` containing only the
forward script wrapped in a transaction. Capture errors do not echo row values
or credential strings. Real SQL Server Up/Down and stale-execution tests require
`SQLDEPLOY_TEST_SQL_CONNECTION`; passing local tests without it is not database
qualification evidence. See the [SQL Server 2022 results](qualification/sql-server-2022.md).
