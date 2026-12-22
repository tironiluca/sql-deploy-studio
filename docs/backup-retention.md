# Backup, recovery and retention

Settings → **Backup and retention** combines three separate controls:

| Control | Who can use it | Scope |
|---|---|---|
| Encrypted application backups and recovery rehearsal | Platform administrators (the configured Windows administrator group) | The whole application instance |
| Reviewed retention | Any member with Query access for their own query history; workspace administrators with Deploy access for shared artifacts | The current workspace |
| External SQL Server backup receipts | Members with Query and Deploy access to the connection's environment | One connection |

Project administrators are not platform administrators. A project role never grants
instance backup access.

## Encrypted application backups

**Create encrypted application backup** needs a recovery passphrase of 12–1024
characters. The passphrase is never stored, returned or written to the audit
trail, and the form clears it after a successful request. Keep it separately from
the archive.

An archive contains:

- a consistent copy of the SQLite metadata taken with SQLite's online backup API
  and then compacted, without unused pages (no sidecar files to collect);
- the application encryption key, as `recovered-key.b64`;
- `Migrations/` and `WorkspaceMigrations/` SQL files and their
  `.sql-deploy-metadata.json` files; and
- a manifest with the size and SHA-256 of every entry.

The archive is a zip encrypted with AES-256-GCM, using a key derived from the
passphrase with PBKDF2-SHA256 (600,000 iterations, random salt and nonce). Credentials,
SQL text and the key are not readable without the passphrase. Anyone who holds both
the archive and the passphrase can recover every stored credential, so treat the
two as a pair of separately controlled secrets.

Archives are written to `ManagedBackups/` under the content root as
`<id>.sdbak`. Set `Backups:Directory` (absolute, or relative to the content root)
to use another folder. The app pool identity needs Modify access to it. On IIS the
deployment script preserves `ManagedBackups/`; see [iis-hosting.md](iis-hosting.md).
Under Docker the container filesystem is replaced on rebuild, so mount a volume at
the archive folder or point `Backups:Directory` at one; the bundled
`docker-compose.yml` does not mount it. Archives taken from a developer checkout
are written to the git-ignored `api/ManagedBackups/`.

The bounds are 64 MiB compressed, 256 MiB expanded, 10,000 files and 10 MiB per
migration file. A larger store needs a separately qualified external backup
workflow. Linked (reparse-point) migration directories or files, and paths that
collide on a case-insensitive filesystem, fail the backup. Migration files with
unsupported names (Windows device names, reserved characters, anything other than
`.sql` and `.sql-deploy-metadata.json`) are left out of the archive. One backup or
rehearsal runs at a time per process.

The page lists each archive with its status, size and SHA-256. **Download
encrypted archive** verifies the stored length and hash first and returns `409` if
either changed. **Delete encrypted archive** removes the file and marks the record
Deleted; the record and its rehearsal evidence remain.

### Recovery rehearsal

**Rehearse metadata and key recovery** decrypts the stored archive with the
passphrase, checks every manifest hash, extracts into a temporary directory, runs
SQLite `PRAGMA integrity_check`, and decrypts every stored connection-profile and
repository-credential secret with the recovered key. It then deletes the temporary
directory and records append-only evidence: outcome, credentials decrypted,
migration files, and the archive hash. Failed rehearsals are recorded as Failed with
no counts.

A rehearsal does not touch live metadata, does not restore to SQL Server, and does
not prove that a database backup is restorable. The page says so after each run.

### Offline restore

Restore is a host operation. Run it with the application stopped:

```powershell
$env:SQLDEPLOY_BACKUP_PASSPHRASE = '<recovery passphrase>'
dotnet SqlDeploy.Api.dll maintenance restore <archive.sdbak> <new-or-empty-directory>
```

The destination must be new or empty. Existing files are never overwritten, and a
wrong passphrase, corrupt or tampered archive, or an unsupported path (including
`..` traversal) is rejected before anything is written. The directory receives `metadata.db`, the
migration directories and `recovered-key.b64`, whose access is restricted to the
operating-system account that ran the command. The command prints how many
credentials it decrypted and migration files it restored. Failure messages name
only the error type, never paths or secrets.

Before it finishes, the restore **quarantines the restored metadata** so a copy
cannot repeat work whose real outcome is unknown:

- Queued, running, pending-approval, scheduled, blocked, observing and awaiting-release
  deployments become `NeedsReconciliation`; running attempts are closed the same way.
- Schema polling tasks, connection-profile and repository-credential background
  use, and CI identities are disabled.
- Clone jobs holding a destination become Quarantined.
- Pending notification deliveries and legacy outbox entries are suppressed, and
  unrouted notifications are marked routed, so a restore sends no stale alerts.
- Backups still marked Preparing become Interrupted.
- A recovery hold is recorded.

The host refuses to start while any recovery hold is unreviewed. The operator then
reconciles accounts, grants, and database migration receipts against the real
servers (see [deployment.md](deployment.md) for reconciliation), writes the
completed review into a text file of at least 20 characters, and records it:

```powershell
dotnet SqlDeploy.Api.dll maintenance release-hold <metadata.db> <completed-review.txt>
```

The review file's SHA-256 and an audit event are recorded. Releasing the hold only
allows the host to start. Background grants, polling tasks and CI identities stay
disabled until their owners review and enable them.

To bring a restored instance online, stop the app pool, place the restored
`metadata.db` (as the configured `ConnectionStrings:AppDb` database) and migration
directories where the host expects them, set `SQLDEPLOY_ENCRYPTION_KEY` from
`recovered-key.b64` using the [security.md](security.md) key procedure, run
`release-hold` against the placed database, then start the app pool.
The restore reads the metadata with the running build's schema, so use the build
that created the archive for the restore step and deploy newer builds afterwards.
Cross-version restores are not yet exercised.

## Reviewed retention

Retention is a separate saved policy, per account and workspace, with a day count
for each category. Blank means keep indefinitely. Valid counts are 1–36500.

| Setting | Effect when applied |
|---|---|
| Captured SQL | Blanks the SQL text captured for a finished run. The run, journal and outcome remain. |
| Logs | Deletes log lines of a finished run. |
| Your query history | Deletes your own entries only. Other users' history is never included. |
| Snapshots | Deletes unreferenced schema snapshots. |
| Unused release artifacts | Deletes unreferenced plans and unreferenced release bundles. |

Only workspace administrators with Deploy access can set the shared categories.
Any member with Query access can set their own query-history retention. Another
member's saved policy and reviews are not visible to you.

A save needs the current revision, so a stale form cannot overwrite a newer policy.
**Preview retention batch** then records a review with the exact candidate IDs,
a SHA-256 over them, and a 15-minute expiry. **Apply this retention batch** sends that
hash. The server recomputes the candidates as of the review time and applies only if
they match, in one transaction. A changed policy, expired review, new reference or
a run that became active returns `409` and the page asks you to preview again.
Applying the same review twice is safe.

Only `Succeeded`, `RolledBack`, `Rejected` and `Cancelled` runs are eligible for
captured-SQL and log cleanup. What is always kept:

- Every other run, including `Failed`, `NeedsReconciliation`, queued, running and
  awaiting-approval runs; runs with a running attempt or an unreconciled step; and
  runs in environments you cannot deploy to.
- Execution journal, attempts, target outcomes, validation evidence, release
  review records, API idempotency keys, pending Git delivery payloads and audit
  events. Audit events are never deleted by retention.
- Snapshots used as a drift baseline or observation, and any snapshot or release
  named in a personal preference, environment policy, rollout template or
  frozen release.
- Plans referenced by deployments, validation evidence, review records or
  idempotent submissions, and releases referenced by any of those, by a plan or by
  a child release.
- Frozen releases keep their own copy of SQL, so clearing captured SQL does not
  change what a release would execute.

Each review covers at most 500 entries per category and states when more remain.
A long history needs many batches: 5,000 runs with three captured scripts and ten
log lines each took 60. Applying a batch blocks other writes to the metadata store
for as long as it runs, about half a second at that size
([measurements](qualification/sql-server-2022.md#retention-on-a-long-history)).

Retention does not make the metadata file smaller. SQLite keeps the space and uses
it for new records, and removed text stays in the file until it is overwritten. To
remove it at once, stop the application and run `VACUUM` on the metadata file.
Archives created after the cleanup do not contain removed text; older archives do.

The reference scan is capped at 20 MiB of stored references; above that, preview
returns `422` and asks you to keep snapshot and release artifacts or plan a
separately reviewed offline cleanup. The audit API remains append-only; stronger
tamper evidence needs a separately controlled store.

## External database backup receipts

SQL Deploy does not run SQL Server backups. If a DBA or scheduler runs one, record
it: choose the connection, whether it was a Backup or Restore, the outcome, a job ID
of up to 200 characters, the artifact's SHA-256, and the completion time. The time
cannot be more than five minutes ahead. Records are append-only and are listed
with their connection, newest first, up to 100 at a time.

This is **operator-reported evidence**. The API states that no external backup or
restore was executed or independently verified. Reading it rechecks Query and
Deploy access to the connection's current environment; a later environment-policy
change can hide earlier records.

## Endpoints

| Method and path | Access | Result |
|---|---|---|
| `GET /api/backups` | Platform administrator | Up to 200 archives and 200 rehearsal evidence rows |
| `POST /api/backups` | Platform administrator | Creates an archive from `{passphrase}` |
| `POST /api/backups/{id}/exercise` | Platform administrator | Rehearses recovery from `{passphrase}` and records evidence |
| `GET /api/backups/{id}/archive` | Platform administrator | Downloads the verified encrypted archive |
| `DELETE /api/backups/{id}` | Platform administrator | Deletes the archive file and keeps its record |
| `GET /api/retention` | Query | Returns your saved rules and revision |
| `PUT /api/retention` | Query for query history; Deploy and member management for shared categories | Saves rules with the current `revision` |
| `POST /api/retention/preview` | Same as above | Records a review of exact candidates |
| `POST /api/retention/{id}/apply` | The review's author | Applies it after the candidate hash is checked |
| `GET /api/external-backups?targetId=` | Query and Deploy on the environment | Lists reported receipts |
| `POST /api/external-backups` | Query and Deploy on the environment | Records one receipt |

Creating, rehearsing and deleting a backup and applying retention write audit
events. Backup creation, rehearsal and download failures return generic messages
so paths and secrets are not disclosed.

## Qualification

Automated tests cover the archive format, wrong-passphrase, tamper, traversal and
non-empty-destination cases, key and migration recovery, restore quarantine, the
hold release, authorization, and retention protection of recoverable runs,
references, idempotency keys and other users' history. Still needed on the
intended host: an offline restore on the IIS server with the real app pool
identity, ACLs and key handling; a restore from an archive taken by an earlier
build; archive size against the real metadata store; and a retention run against
production-sized history. See [feature-roadmap.md](feature-roadmap.md).
