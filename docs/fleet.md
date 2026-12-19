# Fleet: status, drift and verification

The **Fleet** tab answers three questions that a single deployment's log cannot:

1. *Which migrations has each connection actually applied?* — **Migration status**
2. *Which connections have wandered from the standard schema?* — **Schema drift**
3. *Will this migration's Down script really undo its Up script?* — **Verify migration**

Status and drift reports only read. Migration status also offers an explicit,
confirmed history cleanup. Verification really applies and rolls back migrations,
so it is restricted to connections you have tagged as disposable.

## Migration status

`POST /api/fleet/status` reads `dbo.__schema_migrations` (SQL Server), `public.__schema_migrations` (PostgreSQL), or `__schema_migrations` in the selected MySQL database on every connection (or the ones
named by `targetIds` / `tags`), in parallel and capped by `Deployment:MaxConcurrentTargets`,
and compares it with the migration files in the migrations folder.

| State | Meaning |
|---|---|
| **Applied** | Applied here, and the stored hash still matches the file's Up script. |
| **Pending** | A migration file this connection has not applied yet. |
| **Drifted** | Applied here, but the file's Up script was edited afterwards. The next Apply on this connection stops with `Drift detected for <version>`. Ship a new migration instead of editing an applied one. |
| **Orphaned** | Applied here, but no migration file with that version exists any more. Hidden by default; enable **Show orphaned scripts** to see its column marked "no file". |

Notes:

- It never creates the history table. A connection that has never been deployed to simply has
  everything Pending and is labelled "Never deployed to". The migration library has no dialect metadata: the matrix compares all workspace files, not just files applicable to a particular engine. Keep engine-specific migrations in separate workspaces or deliberately select only matching native scripts in a run.
- Orphaned scripts are hidden from the matrix, summary, and attention filter by default.
  **Show orphaned scripts** includes them again. Their database history stays intact.
  Missing historical files do not block Apply or dry runs; rollback still requires them.
- An unreachable connection is reported on its own row with the error and does not fail the
  whole report.
- Two files that share a version prefix are shown once, flagged "duplicate" (only one can ever
  be applied: the version is the table's primary key).
- **Deploy N pending migrations…** opens the Deploy page with those migrations ticked. It is a
  shortcut only; it replaces any earlier Deploy script selection and the usual approval flow still applies.
- Drift is detected on the **Up** script only, exactly as the runner does. See
  [migrations.md](migrations.md#versioning-hashing-and-drift-detection).

### Delete orphaned history entries

Choose **Clear orphaned history…** on a connection's row. This action is available
even when orphaned columns are hidden or the workspace has no SQL files. You need
both Query and Deploy permission and a write-capable credential for that connection.

Review the preview, select the exact versions to remove, acknowledge that restored
scripts could run again, then choose **Confirm delete history**. Cancel closes the
preview without deleting anything. This removes only the selected rows from
the engine’s `__schema_migrations` table; it does not execute Down SQL, change application tables
or data, or remove deployment logs and step receipts. Cleanup affects one connection
at a time, and Fleet refreshes after success.

Deletion rechecks the database identity, each selected row, and the current
workspace files under the same database write lock as migrations. A restored script
or changed history rejects the old preview before deletion. Refresh the preview
and review again. The selected rows are removed in one transaction, and unresolved
migration steps or deployments block cleanup. The workspace audit records the
requested connection and versions before the target write.

## Schema drift from a baseline

Capture a snapshot of the schema you consider the standard on the **Schema Snapshots** page,
then pick it as the baseline. `POST /api/fleet/drift` captures each connection's live schema
(only the object types the snapshot holds) and compares it with the snapshot using the same
engine as Schema Compare. Compare connections of the baseline snapshot’s engine. SQL Server uses your ignored constraint-name settings; PostgreSQL and MySQL compare exact visible catalog definitions.

For each connection you get counts and the object list:

- **Missing** — in the baseline but absent from the connection.
- **Extra** — on the connection but not in the baseline.
- **Different** — on both, with different definitions.

Connections that are out of sync sort first. The object list is capped at 500 per connection
(counts stay exact). `dbo.__schema_migrations` is excluded from both sides: it is
SQL Deploy's own bookkeeping, not part of your schema. To see and script a difference, open
Schema Compare with the snapshot as the source.

## Verify a migration round trip

Test your Down scripts before relying on them. **Verify migration** runs a schema round trip on a scratch database of the intended engine:

1. The migrations are applied (Up) on the scratch connection, and the schema is read before
   and after.
2. Their Down scripts are run, newest first.
3. The captured schema after Down must equal the captured schema before Up (SQL Server ignores whitespace and comments; native engines compare exact definitions). Migration bookkeeping is excluded. Anything in captured scope left behind, missing, or still changed is listed.

The result is a step-by-step report plus the execution log. The scratch database is left as
it started when Down is correct, so the check can be repeated. If Down is wrong, it keeps the
difference that the report lists. If Up fails part-way, confirmed applied migrations are rolled back when it is safe to do so. If the outcome is uncertain, especially after MySQL external statements, inspect and reconcile the target receipts before retrying.

**Safety rules**

- It applies and rolls back migrations *for real*, so it only runs on a connection carrying
  one of the tags in `Verification:AllowedTags` (default `SCRATCH`, `SANDBOX`, `VERIFY`,
  case-insensitive). Any other connection is refused with `400`. Tag only databases that are
  safe to modify. Use **Clone Database** to make a copy.
- The selected migrations must still be pending on the scratch database; otherwise the check
  refuses to run and changes nothing.
- Each migration needs both an Up and a Down script.
- One verification runs per scratch connection at a time (`409` otherwise).

**What it cannot prove.** It compares *schema only*. A migration that only changes data, or a
Down script that cannot bring back rows an Up script deleted, passes or is not covered. When
Up changes no schema object the report says so.

## API

| Endpoint | Purpose |
|---|---|
| `POST /api/fleet/status` | Body `{ targetIds?, tags? }` (omit both for every connection). Returns `{ migrations[], targets[], generatedAt }`. |
| `GET /api/fleet/orphaned-history/{targetId}` | Preview orphaned entries: `{ targetId, targetName, entries:[{version,revision,appliedAt,appliedBy}] }`. Requires Query and Deploy. |
| `POST /api/fleet/orphaned-history/delete` | Body `{targetId, entries:[{version,revision}], confirmed:true}` using the preview revisions. Deletes only selected orphaned rows; returns `{targetId,deletedVersions}`. Requires Query and Deploy. |
| `POST /api/fleet/drift` | Body `{ snapshotId, targetIds?, tags?, objectTypes?, options? }`. |
| `GET /api/fleet/verify-settings` | `{ allowedTags }` — which tags mark a connection as verifiable. |
| `POST /api/fleet/verify` | Body `{ scratchTargetId, versions[] }`. Returns `{ passed, steps[], differences[], upChangedObjects, log[] }`. |

See [api-reference.md](api-reference.md#fleet) for the response shapes.
