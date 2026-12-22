# Scheduled schema polling

SQL Deploy can capture registered SQL Server, PostgreSQL, or MySQL targets on a recurring schedule
and publish deterministic per-object files under
`schemas/<connection-name>/<object-type>/<schema>.<object-name>.sql` in a
Git repository. It never applies SQL to the target database. Initial capture
creates the baseline commit; unchanged captures produce `NoChange` runs.

The connection folder uses the registered target's display name. Object-type
folders use names such as `Table`, `View`, `StoredProcedure`, and `Function`.
Filenames have no hash suffix and stay the same when an object's SQL changes.
Names containing characters unsafe for paths are escaped without truncation.
Schema objects without a schema use `<object-name>.sql`.

The next successful poll migrates an existing GUID folder and its hashed
filenames, or the previous `schema__object.sql` filenames, to this layout,
including captures already queued before the upgrade.
The migration preserves SQL and object counts; subsequent identical captures
produce no commit. Renaming a connection moves the task's tracked export on
the next poll. The manifest records folder ownership, so two polling tasks
cannot overwrite the same connection folder in the same repository branch.

## Task selection and bulk settings

Choose **Clone** on an existing Git Sync task to create an independent task for
another registered database connection and a new alias. The form copies the
repository selection, branch, interval, schedule setting, and SQL export and
comparison options. Choose a different connection and alias before saving.
The source task is unchanged; history, pending runs, and the baseline are not
copied. The first capture records a new baseline.

The task form's **SQL credential profile** selector can override the operation
credential selected in the header. Profiles without background use enabled
remain selectable. In the clone form, if there is exactly one eligible profile
and no automatic background profile, the **Force update the selected SQL
credential to allow background use for Git Sync** checkbox names that profile
and selects it when checked. Otherwise, select an available profile first.
Confirm the checkbox before saving to grant background use on the saved
profile. If no profile exists, create one under **Available Connections** >
**Credentials and sharing**. Repository credential profiles support a similar
confirmation; branch discovery also saves a confirmed repository grant. These grants apply
to the credential, not only to the new task, and remain saved if a later task
save fails. Existing secrets and other profile settings are retained. The
normal credential-edit permissions and revision checks still apply; disabled,
expired, or unauthorized SQL profiles cannot be forced. Automatic selection
continues to require an already-compatible background profile.
If none is available for the selected connection, the task form explains that
you need to choose a profile and grant background use, or create an authorized
profile.

Git Sync tiles are sorted by their displayed name (task alias, or connection
name when no alias is set), ignoring case and using numeric order.
Select tasks individually or use **Select visible tasks** after searching.
Selections remain selected when hidden by a filter; the selection bar shows
how many hidden tasks will also receive changes. **Deselect visible tasks**
only clears visible selections; **Clear selection** clears every selection.

Choose **Run selected now** to start a manual sync for each selected task,
including tasks with paused schedules. The page reports tasks that could not
start and leaves them selected for retry. Successful requests enter the
**Job queue**, which refreshes every five seconds and shows active captures,
Git publication, and retries across the workspace. Select a task in the queue
to open its run history.

In **Job queue** or **Run history**, choose **Cancel run** and confirm to
stop a queued or active capture, a waiting retry, or Git preparation. This
discards any unpublished capture for that run and leaves the schedule and
other runs intact. Once **Pushing to Git** starts, cancellation is unavailable.
Cancelling never removes commits already on the remote.

Choose **Retry now** to skip the wait after a capture or Git failure. The
worker keeps the same run, settings, attempt counts and any captured SQL.
Git retries still publish in capture order. For a **Failed** or **Cancelled**
run, **Retry now** starts a new capture with current task settings and keeps
the original history entry. This also works with a paused schedule.

Choose **Edit selected settings**, then check the settings to apply: capture
interval, automatic scheduling, included object types, comparison ignore rules,
or DEFAULT constraint name handling. Initial values come from the first
selected task in name order. Unchecked settings retain each task's own values.
**Use Schema Compare settings** copies only the checked object scope and/or
comparison settings from your browser profile.

**Save selected settings** updates all selected tasks in one transaction.
An invalid setting or an unavailable task rejects the whole update. Repository
details, task aliases, credentials, existing due times, and queued captures are
preserved. Capture intervals must be whole numbers of at least 15 minutes.

The API accepts `PUT /api/schema-polling/tasks/bulk` with a `taskIds` array and
any of `pollIntervalMinutes`, `enabled`, `objectTypes`, `comparison`, and
`ignoreDefaultConstraintNames`. Omitted or null settings are preserved;
an empty `objectTypes` array is invalid. The endpoint uses the same approval,
workspace, and environment permissions as individual task updates.

## SQL export options

Expand **SQL export and comparison options** when creating or editing a Git
Sync task. The object scope and all Schema Compare rules are saved with the
task, so scheduled and manual runs use the same settings. **Use Schema Compare
settings** copies your current browser comparison profile into the task.
Excluding an object type removes its tracked files on the next capture.

By default, exports omit column `COLLATE` clauses and `DEFAULT` constraint
names, retaining the default expressions. Clear **Ignore COLLATE clauses** or
**Omit DEFAULT constraint names** to include that metadata. Included collations
use bracketed identifiers. Computed expressions and programmable SQL retain
their authored collations. These options change only column definitions: table
and table-type exports keep their primary key, unique and check constraints and
indexes, including `INCLUDE` columns and filters. Compare, snapshots, and
database clones still retain complete catalog metadata.

The other ignore rules affect change detection. An ignored-only edit keeps the
previous Git SQL and manifest and produces no commit; scripts retain their
original casing, formatting, and identity values. Changing an export omission
setting can produce a one-time commit to update existing files. Queued captures
keep their captured SQL, object scope, and comparison rules when a task is edited.

## Deployment setup

The API host needs Git (resolvable by the API process: on the system PATH, or
via `SchemaPolling:GitExecutable`) and write access to
`SchemaPolling:CheckoutDirectory` for temporary Git checkouts. For IIS hosting see
[iis-hosting.md](iis-hosting.md#prerequisites-on-the-windows-server).
The remote repository must already contain the configured branch. HTTPS
remotes are required (Azure DevOps PAT authentication); SSH remotes are
rejected. Do not put credentials in a repository URL.

Configure the Git executable and a checkout directory in `appsettings.json` or
environment variables, for example:

```text
SchemaPolling__CheckoutDirectory=/var/lib/sqldeploy/schema-checkouts
```

When creating a Git Sync task, choose **Saved Git repository** to reuse a
repository credential already visible in the current workspace. Supply a fresh
PAT to create a personal encrypted repository credential, or select an existing
personal or project service credential with an explicit background-use grant.
The task stores a credential reference. Reusing a saved task keeps that reference;
it does not copy the token. Rotation or revocation therefore affects every task
using that credential. Changing repositories requires a matching credential.

Database capture also requires an authorized personal or service SQL profile
with background use enabled. The selected profile ID and revision are bound to
the task. Membership, account status, profile purpose, expiry, disabled state,
and background grants are rechecked at execution. Repository tokens and SQL
connection strings remain encrypted and never return to the browser.

Task administration and run-now require the configured Windows approver-group
policy plus workspace connection-management and query permissions. Personal
credentials remain personal; project service credentials follow project roles.
Use a PAT limited to Code (Read & Write) for the intended repository.

On SQL Server, the login needs `VIEW DEFINITION` on the database. SQL Server leaves
out objects that a login may not see, without an error, and an incomplete capture
would be recorded as dropped objects. A capture without this permission therefore
fails and commits nothing. The check covers the database permission: an explicit
`DENY VIEW DEFINITION` on a single object still hides that object. MySQL also hides
objects without an error and has no such check, so give that account privileges on
the whole database.

Git does not follow redirects, because it would send the token to the other host. If
a repository was renamed or moved, save the task with its new URL and a credential
for that URL.

## API

All endpoints require Windows authentication and the configured administrator
group:

- `POST /api/schema-polling/tasks` creates a task with `targetId`,
  `pollIntervalMinutes` (minimum 15), `repositoryUrl` (HTTPS), `branch`,
  `personalAccessToken`, `enabled`, and a stable `alias` for commit subjects.
  The alias is 1 to 48 letters, digits, hyphens, or underscores and starts
  with a letter or digit. Existing tasks without an alias use a short task ID.
  The creating user's Windows identity is recorded as `createdBy`; the token
  itself is never returned by any endpoint.
  Alternatively, send `credentialSourceTaskId` with the ID of an existing
  task and omit or leave `personalAccessToken` blank to reuse its encrypted
  PAT. `repositoryUrl` must match that task's saved URL (or be blank to use
  the saved URL). The new task references the same repository credential; rotating or disabling
  that credential affects all referring tasks. Deleting a task does not delete
  the credential. `repositoryCredentialId` can select a visible credential directly.
  Optional `options` accepts `objectTypes` (a nonempty array of supported type
  names), `comparison` (the same options object as Schema Compare), and
  `ignoreDefaultConstraintNames` (defaults to true). Omitted options use all
  supported types and ignore column collations. Task responses include resolved
  options; updates that omit `options` preserve the saved settings.
- `POST /api/schema-polling/tasks/discover-branches` accepts `repositoryUrl`
  and either `personalAccessToken` or `credentialSourceTaskId` to list remote
  branches, including before a new task is saved. Saved PATs can only be used
  with their original repository URL.
- `GET /api/schema-polling/tasks` lists tasks. `PUT /{id}` updates polling and
  Git settings, including enable/disable; omit `personalAccessToken` (or send
  it blank) to keep the task's current token, or supply a new one to rotate
  it. `DELETE /{id}` removes an idle task.
- `POST /{id}/run-now` queues an immediate capture without moving its schedule. In a
  workspace it answers `409` when the task's execution account is missing or disabled
  (for example a task from before workspaces existed): edit and save the task, which
  binds your account and its credentials, then run it again. A scheduled run in that
  state is recorded as `Failed` with the same instruction.
- `GET /{id}/runs` lists sanitized run status, object counts, retry time, and
  published commit hash.
- `POST /{id}/runs/{runId}/cancel` returns `204` after marking the run
  `Cancelled` and clearing its retry time and saved capture. It accepts
  `Capturing`, `CaptureRetry`, `Pending` and `Publishing` runs.
- `POST /{id}/runs/{runId}/retry` returns `202` with the queued `runId`.
  It resumes a `CaptureRetry` or a previously attempted `Pending` publication,
  or returns a new run ID for a `Failed` or `Cancelled` run. Both actions
  return `409` if the run's state prevents the requested action.
- `GET /api/schema-polling/tasks/queue` lists active jobs for the selected
  workspace and permitted environments.
- `POST /api/schema-polling/tasks/run-now` accepts a `taskIds` array and returns
  the run ID or error for each distinct task. Each task uses the same access
  checks as an individual manual run.

The worker checks due tasks once per minute. Missed intervals coalesce to one
capture. Pending captures retry after 5, 15, and 60 minutes, then every 60 minutes
until publication succeeds. The oldest pending capture blocks publication of
newer captures during its backoff; a prolonged Git outage never exhausts or
skips a captured state. On restart, interrupted publications and captures left
`Failed` with a payload by the earlier retry limit are returned to `Pending`,
and any pending capture waiting out a backoff is retried immediately, so a
host fix applied with a restart takes effect without waiting up to an hour.
With [shared claims](deployment.md#running-more-than-one-api-process) enabled, a
starting process leaves runs that another process still owns alone.
Transient database reads enter `CaptureRetry`, with backoff of 15 then 30
seconds (checked by the minute worker) and at most three capture attempts by
default. `SchemaPolling:MaxCaptureAttempts` accepts 1 through 10. Timeouts,
deadlocks, refused or broken connections, and known temporary SQL service failures
retry. A wrong password, a missing or offline database, an untrusted certificate, a
missing permission, invalid metadata, and other permanent errors fail at once.
One retrying capture excludes overlapping captures for that task. Failed reads
never create a Git commit. Exhausted or permanently failed reads remain `Failed`.

Each claimed run stores immutable task options and credential references before
reading. Retries preserve those settings, captured SQL, and any persisted commit
message across task edits. Manifests record the selected object scope and the
exporter ID. Scope and exporter baseline revisions are labelled separately and
are not treated as out-of-band database changes.

Capture diagnostics and Git stderr redact known raw, URL-encoded and Basic-auth
secrets, connection-string passwords and labelled tokens before truncation,
storage, logging, notification or API output. The upgrade removes earlier stored
error text because it predates redaction. Historical external log files are not
rewritten.

The default per-task pending limit is 10; reaching it pauses new captures.
Pending publications continue retrying while polling is paused, so the queue
can drain after Git access returns. Re-enable the task to resume scheduled
captures after a backlog pause. Adjust
`SchemaPolling:MaxConcurrentCaptures` and `SchemaPolling:MaxPendingRuns` for the
host's capacity. `SchemaPolling:LargeRemovalThreshold` controls a warning in
the API log when a capture removes an unusually large number of objects. The
Git adapter fetches the configured remote branch's tip into a temporary shallow
checkout and stages only that task's connection folder (and its prior folder
when migrating). Pushes are fast-forward updates. If a retry finds that the
branch has advanced since an attempted push, it checks for the run trailer and
fetches older commits only if needed to confirm publication. The worker removes
the checkout after each attempt and reaps abandoned leased checkouts at startup.

Published commits use the alias in a subject of at most 72 characters.
The first capture says `record baseline`; a prior manifest format upgrade says
`revise exporter baseline`. Subsequent messages name a single object or
structural change when it fits, and otherwise summarize object types or use
the complete object counts. Table and table-type column changes, plus table
constraint and index changes, are described from versioned capture metadata.
Older manifests fall back to object-level descriptions. Bodies show removals
and potentially incompatible changes first, cap the full message at 4096
characters, and report omitted entries. Each message retains `Captured-At`,
`Capture-Task`, and `Capture-Run` trailers. Before pushing, the worker saves the
rendered message and the remote commit it is based on alongside the pending
capture. Retries reuse that message even if a task's alias changes. When the run
finishes, SQLite keeps its status, timestamps, counts, and published commit hash
for run history. Git holds the published SQL and commit messages.

By default, run one API worker for a task store. Within that worker, scheduled
claims, run-now requests, and publication share a per-task gate. Claims recheck
the current task and active run under that gate and save the run and scheduled
slot in one transaction. Set `Coordination:SharedStore=true` in every process
before running more than one on the same store. Tasks, runs, and each repository
branch are then claimed through the store, and a run cancelled in one process
stops in the process that owns it. See
[Running more than one API process](deployment.md#running-more-than-one-api-process)
for the limits.

Regression checks use temporary SQLite databases and local Git repositories:
`dotnet test tests/SqlDeploy.Api.Tests/SqlDeploy.Api.Tests.csproj`.

## Tool evaluation

VersionSQL's [documented automatic schedule](https://www.versionsql.com/help/documentation/features/automatic-scheduled-commits/)
requires SSMS to stay open and connected, which does not fit a service-hosted
worker. dbForge documents the [scripts-folder plus Task Scheduler pattern](https://docs.devart.com/schema-compare-for-sql-server/working-with-particular-cases/how-to-automatically-commit-schema-changes-to-git.html);
that can work on a dedicated Windows host, but requires a separately managed
scheduled script and linked scripts folder. The custom worker keeps task setup
and run history in SQL Deploy.

[SqlPackage can extract SQL project files grouped by schema object type](https://learn.microsoft.com/en-us/sql/tools/sql-database-projects/howto/compare-database-project?view=sql-server-ver17),
and its [authentication options](https://learn.microsoft.com/en-us/sql/tools/sqlpackage/sqlpackage?view=sql-server-ver17)
include connection-string and managed-identity flows. See
[Exporter decision](#exporter-decision) for why the in-process reader is used.

## Out-of-band changes

A published run whose objects changed is checked against SQL Deploy's own deployment history.
It is flagged **out of band** (`outOfBand: true` on `GET /{id}/runs`, an "Out of band" badge in
run history, and an `OutOfBandChange` [notification](notifications.md)) when **no Apply or
Rollback on that connection overlapped the stretch between the previous completed poll and this
one**, meaning someone changed the database by hand or through another tool.

- Only `Apply` and `Rollback` count. Dry runs never explain a change.
- The window is widened by two minutes on each side, and a deployment still running counts, so
  ordinary clock differences do not raise false alarms.
- The window starts at the last `Published`/`NoChange` poll; a failed poll in between does not
  move it.
- The first poll (the baseline) and polls with no changes are never flagged.
- It is a heuristic about *time*, not authorship: a manual change made while a deployment
  happens to be running against the same connection is not flagged.

Git Sync failures raise a `SchemaPollingFailed` notification: when the database cannot be read
(a permanent failure for that run), when publishing fails permanently (for example an
unreadable stored token), and once when a publish keeps failing and reaches its third attempt.

## Exporter decision

Polling uses the in-process catalog reader. Both exporters read the same synthetic
SQL Server 2022 database, were run twice without a change, and then once after each
of a series of schema changes. SqlPackage was 170.6.60.

| | In-process reader | SqlPackage |
|---|---|---|
| Time for one export of nine objects | 0.8 s | 9.5 s |
| Two exports without a change | Identical | Identical only without the login elements: each export writes a new random password for every SQL login that a database user maps to |
| Credentials | Stay in the process | The connection string is a process argument, so only integrated authentication is safe |
| Network | Only the database | Also sends telemetry to Microsoft unless `DACFX_TELEMETRY_OPTOUT=1` is set |
| Tables, columns, keys, constraints, ordinary indexes, temporal tables, views, procedures, functions, triggers, sequences, synonyms and types | Covered | Covered |
| Columnstore indexes, index compression, partitioning, disabled triggers, extended properties, permissions, roles, lock escalation | **Not detected** | Detected |

The reader stays because it is stable, about ten times faster, and keeps credentials
inside the application. The last row is its limit: a change of those kinds is not
published to Git and does not count as drift. If you depend on one of them, check it
separately, for example with a [SQL validation gate](migrations.md#sql-validation-gates).

On Windows, the `P1 SQL Server qualification` workflow repeats the coverage and
stability comparison with integrated authentication. Your own database may use other
features; [p1.md](qualification/p1.md) describes how to repeat the comparison on it.
