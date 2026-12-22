# Best Practices & Gotchas

Practical guidance for using SQL Deploy day to day, based on how the
implementation actually behaves (see [overview.md](overview.md) and
[migrations.md](migrations.md) for the mechanics behind each point).

## Migrations

- **Zero-pad version numbers** (`0001`, `0002`, … `0042`) — ordering is a
  plain ordinal string compare, not numeric, so `10` sorts before `2`.
- **`GO` is fine inside an Up/Down block** — the executor splits on it and
  sends each batch separately — but the batches are not atomic with each
  other, so make multi-batch migrations idempotent (see
  [migrations.md](migrations.md#go-batch-separators)).
- **Don't edit an Up script after it's been applied anywhere.** `MigrationRunner`
  hashes the Up script and will throw `Drift detected for {version}` on any
  target that already has a different hash recorded for that version — and
  it aborts that target's whole run when it hits this, mid-deployment, on
  whichever migration triggers it. If you need to fix a mistake, ship a new
  migration that corrects it; don't rewrite history.
- **Always write a working Down script**, even for changes you don't expect
  to roll back. Compensating rollback (below) depends on it being correct —
  an untested Down script is a latent failure waiting for your first bad
  Apply. A migration with no Down script (including any plain uploaded
  `.sql` file) can't be compensated: on a partial-failure Apply, every
  target that took it is marked `Failed` with "Compensating rollback
  failed … has no Down script … still applied", and the change stays in
  place.
- Make Up/Down scripts idempotent where practical (`IF OBJECT_ID(...) IS
  NULL BEGIN ... END`, as in the shipped example) — cheap insurance if a
  script needs to be re-run.
- A plain uploaded `.sql` file is treated as a one-way Up migration. Include
  both `-- +migrate Up` / `-- +migrate Down` markers when the change needs to
  be rollback-capable; a migration without a Down script cannot be rolled
  back. Verify every new migration with `DryRunTransaction` before trusting
  it.

- **Prove a Down script before you need it.** On the Fleet tab, **Verify
  migration** applies a migration and its Down script on a connection tagged
  `SCRATCH`/`SANDBOX`/`VERIFY` and checks the schema came back exactly. It is
  schema-only: a Down script that cannot restore deleted rows still passes
  (see [fleet.md](fleet.md)). Keep a disposable copy for this (Clone Database).
- **Read the static checks, but do not rely on them.** The Deploy page and the
  approval preview flag `DROP`, `TRUNCATE`, `DELETE`/`UPDATE` without `WHERE`,
  `ALTER COLUMN`, a missing Down script and similar
  ([migrations.md](migrations.md#static-checks)). They are a text heuristic that
  points a reviewer at lines worth reading; a clean result is not a safety proof.
- **Check the Fleet matrix before and after a rollout.** *Pending* tells you what a
  connection still lacks, *Drifted* that an applied script was edited afterwards
  (the next Apply there would stop), and *Orphaned* that a script file was
  deleted while its migration is still applied.

## Scheduled deployments

- Schedule an Apply/Rollback for a maintenance window with **Start at** on the
  Deploy page. It still needs approval, so request it early enough for someone
  to approve before the time. Approval within `Deployment:ScheduleGraceMinutes`
  (default 30) after the time starts it straight away; approval later than that is
  refused (`409`) so a change meant for a quiet window never starts in business
  hours. Cancel it and request again with a new time.
- A scheduled deployment waits as `Scheduled`; cancel it from **Approvals**
  (`POST /api/deployments/{id}/cancel`) before it starts. A `Queued` deployment is
  withdrawn the same way before a worker claims it.
- A `Running` deployment can be paused, resumed or cancelled from **History** or
  the Deploy page (requester or approver). **Pause** holds each connection before
  its *next* migration; SQL already running continues, and the paused run keeps
  its database write lock and server slot, so resume or cancel it rather than
  leaving it paused. **Cancel** stops the active command. If SQL was running, the
  run is held as `NeedsReconciliation` (the outcome cannot be proven) and must be
  reconciled before another request; if it stopped between migrations it ends
  `Cancelled` (nothing committed) or `PartiallyApplied` (earlier migrations
  committed, see the step journal). Cancelling during a compensating rollback
  leaves the run `PartiallyApplied`.
- If the service is down at the start time and stays down for more than
  `Deployment:ScheduleGraceMinutes` (default 30), the deployment is cancelled
  instead of starting late in business hours, and a notification says so.
  Re-request it.
- Times are chosen in your browser's local time and stored as UTC.

## Staged rollout (Pipelines)

- **Use the Pipelines tab (`POST /api/pipelines`) instead of separate
  one-off deployments when you want a Dev → QA → Prod style rollout** —
  each stage only unblocks once the previous stage's deployment succeeds,
  and a failed/rejected/rolled-back stage automatically cancels every
  later stage instead of leaving them dangling.
- Each stage is its own independent `Deployment` with its own compensating
  rollback — **compensating rollback never crosses stages.** If Prod fails
  partway through, only Prod's connections get rolled back; Dev and QA, which
  already finished as separate deployments, are untouched (this is
  intentional — a completed earlier stage isn't "in flight" anymore, so
  there is nothing for that stage's rollback to react to).
- A pipeline's stages all share one `Mode`/`Versions`/`ToVersion` — you
  can't mix, say, `DryRunTransaction` for Dev and `Apply` for Prod in the
  same pipeline. Verify with a standalone dry run first, then create the
  `Apply` pipeline once you're confident.

## Deploying

- **Pick the migrations to deploy.** Uploaded scripts stay in the migrations
  folder permanently, and a deployment that names no versions runs *every*
  script a target hasn't applied yet — including old one-off scripts meant for
  other servers. The Deploy and Pipelines pages therefore require you to tick
  the migrations to run (a script you just uploaded is ticked for you), and the
  approval preview shows exactly those. The same **Select all** / **Select
  filtered** / **Clear** controls work on the migration list.
- **`Apply` and `Rollback` require approval before they run.** Submitting
  one from the Deploy page (or `POST /api/deployments`) creates a
  `PendingApproval` record and does nothing else — go to the Approvals tab,
  open it, and **Approve & run** (or **Reject**) it. `DryRunCompile` and
  `DryRunTransaction` skip this and run immediately, since they have no
  lasting side effects. **Project administrators can approve their own
  requests**, provided they also belong to the configured Windows approver
  group. Other requesters need a different authorized approver; the server
  returns `403` for self-approval without that project role.
- **Always dry-run before Apply**, especially against production targets:
  - `DryRunCompile` is fast but only validates that the batch parses (`SET
    NOEXEC ON`) — it will not catch a constraint violation or a statement
    that references data.
  - `DryRunTransaction` actually executes the batch and rolls it back —
    use this as the real pre-flight check; it catches genuine runtime
    errors that `DryRunCompile` misses.
- **Compensating rollback only fires when Apply is *partially* successful**
  (some targets fail, at least one succeeds) — on every successful target
  it undoes exactly the migrations the run applied there (their Down
  scripts, newest first). If *all* targets fail, nothing needed rolling
  back. If *all* targets succeed, nothing rolls back either (that's the
  intended outcome). Compensating rollback itself can fail per-target
  (logged as `error`, not retried) — the target is marked `Failed` and its
  message lists which versions are still applied, so check the History tab
  or the live log for `Compensating rollback failed` after a
  partial-failure Apply, since that leaves a target in a half-migrated
  state with no automatic recovery.
- A target that took part in a failed deployment but already had the
  migration (nothing applied this run) is not touched and stays
  `Succeeded`; only what the run itself applied is ever undone.
- Deployments run **concurrently across all selected targets, capped at
  `Deployment:MaxConcurrentTargets` (default 10)** — a deployment against
  more targets than that runs in batches of that size rather than opening
  that many simultaneous connections/executions at once. Raise or lower it
  in `api/appsettings.json` (or an env var override,
  `Deployment__MaxConcurrentTargets`) to match what the target servers and
  network can absorb.
- **`Deployment:MaxConcurrentTargetsPerServer` (default 2)** separately caps how
  many migration sessions run on one SQL Server at once, across *all*
  simultaneous deployments and across connection aliases (the server is
  identified by `SERVERPROPERTY('ServerName')`, not the connection string). A
  fleet of databases on one server therefore runs two at a time even when
  `MaxConcurrentTargets` is higher. The limit is per API process unless
  [`Coordination:SharedStore`](deployment.md#running-more-than-one-api-process)
  is enabled; the database write lock guards each database either way. Raise
  the limit for large servers.
- SQL output is bounded so a large result set cannot exhaust memory or the
  history database: each migration step keeps at most
  `Deployment:MaxOutputRowsPerStep` rows (default 1000, max 10000) and
  `Deployment:MaxOutputCharactersPerStep` characters (default 65536, max
  1048576), long values are shortened, and the log says when output was
  truncated. `Deployment:MaxSqlLogEntries` (default 5000, range 100-50000)
  limits the stored SQL log lines per connection. Truncation never affects
  execution, the step journal or migration history.
- The Deploy page's live view only shows logs from the moment you click
  Start — if you refresh mid-run you lose that view — but the run itself
  and its outcome are persisted: use the **History** tab (or
  `GET /api/deployments/{id}`) to see per-target status and the full log
  after the fact, or after an API restart.

## Available connections

- **Tag consistently.** Both the Available Connections page filter and the Deploy page's
  tag filter do a case-insensitive substring match against each
  target's tags — there's no tag registry or validation, so a typo silently
  produces an empty filter result rather than an error.
- On the Deploy page, **Select all** ticks every connection, while **Select
  filtered** ticks only the connections the current tag filter shows (added to
  what is already ticked, so you can combine several filters). **Clear** unticks
  everything.
- Bulk import (`Import JSON` tab / `POST /api/targets/bulkJson`) derives
  tags automatically from the name by splitting on `_`/`-` and
  upper-casing. Name your targets with that in mind
  (`APP_EU_PROD` → tags `APP`, `EU`, `PROD`) if you want the auto-tagging
  to be useful for filtering later, rather than naming them something that
  produces one giant meaningless tag.
- Fix a wrong or rotated connection string by editing the connection in
  **Available Connections** (leave the connection string blank to keep the saved
  one). Deleting a connection is refused while a Git Sync task or an unfinished
  (pending, scheduled, queued, running or blocked) deployment uses it; deployment
  history and snapshots are kept.
- Registering a target doesn't verify connectivity — a typo'd connection
  string won't surface until the first deployment attempt against it.

## Operational

- Set `SQLDEPLOY_ENCRYPTION_KEY` explicitly and keep it stable — see
  [security.md](security.md) for why an unset key silently breaks target
  decryption on the next restart.
- `app.db` is volume-mounted (`./api/data:/app/data`) so registered targets
  and deployment history survive the `api` container being recreated.
- Every endpoint requires Windows authentication (see
  [security.md](security.md)), but that's an "are you a domain user" bar,
  not a "should you be deploying to Prod" bar — there's no group/role tier
  on top of it yet. Keep restricting network reachability to this app the
  way you would for anything holding the credentials of every registered
  target; authentication narrows *who on the intranet* can act, not *which
  of those people should*.
