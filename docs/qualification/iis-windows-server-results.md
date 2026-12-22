# Issue #16 Windows Server IIS qualification

The six cases passed on the disposable Windows Server 2025 Datacenter runner
at application and harness commit `e1f1e83`. Full IIS hosted the application
inside `w3wp.exe` through ASP.NET Core Module V2. The worker's owner SID matched
the named `ApplicationPoolIdentity` virtual account. Anonymous sign-in
received HTTP 401, and distinct Windows requester and reviewer accounts were
verified. The requester could not approve the control runs.
[GitHub Actions run 50812096719](https://github.com/tironiluca/sql-deploy-studio/actions/runs/50812096719)

The fixture used two SQL Server 2022 Express instances at engine version
`16.0.1000.6`, each bound to its own loopback TCP port on the runner. The
test verified TCP in the SQL sessions and within the deployed migrations.
The synthetic workload used one IIS process, private SQLite metadata, and
disposable databases. The runner is a single machine with local Windows
accounts, so its timings describe this fixture. It does not measure AD,
cross-machine network latency, or production workload.

## Control cases

Each case used two databases, one on each SQL instance. Times include API and
polling latency.

| Case | Observed app outcome | Durable SQL evidence per database | Observed time |
| --- | --- | --- | --- |
| Pause and resume | `Paused`, then `Succeeded` | One committed migration at pause. Two committed migrations after resume. | Both paused in 220 ms after opening the gates. Resume settled in 564 ms. |
| Cancel between migrations | `PartiallyApplied` | One committed migration and receipt. The second migration did not run. | 367 ms to pause, then 360 ms from cancellation to terminal status. |
| Cancel in flight | `NeedsReconciliation` | Zero applied migrations and one unresolved `Running` receipt. | 1,014 ms from cancellation to terminal status. |

Both cancellation outcomes blocked a fresh Apply plan pending reconciliation.
[Execution-control procedure](iis-execution-controls.md)

## Forced termination

Both cases restarted the IIS worker, expired the original execution lease, and
kept one attempt in `NeedsReconciliation` until review. Fresh write plans
were rejected during the hold.

| Termination point | Durable target evidence after exit | Review and fresh Apply outcome | Recovery time |
| --- | --- | --- | --- |
| Before commit | Zero marker and history rows. One unresolved receipt. | Receipt-only review returned 409. Manual acknowledgement recorded `Reviewed`. The fresh reviewed request applied exactly one migration. | 30.404 s |
| After commit, before app journal completion | One marker and history row, with one matching `Committed` receipt. The app step remained `Running` on disk. | Receipt-only reconciliation restored the step to `Committed`. The fresh reviewed request created zero migration steps. | 30.113 s |

The fixture lease was 30 seconds. Recovery time measures from termination
request through observation of `NeedsReconciliation` after restart.
[Commit recovery procedure](iis-commit-recovery.md)

## Fleet burst and bounded output

Six reviewed deployments across 24 databases finished with one attempt
each. All 144 SQL receipts matched migration history. Four deployments stayed
queued while both workers were occupied. Live gates and persisted intervals
verified a peak of two slots per instance and four SQL windows together.
The first approval to observed completion took 22.251 seconds.

| Measure | Minimum | Median | Maximum |
| --- | ---: | ---: | ---: |
| Worker enqueue-to-claim | 2.2 ms | 6,414.2 ms | 15,886.0 ms |
| Target start to first SQL | 62.3 ms | 1,249.0 ms | 5,010.2 ms |

Each target retained 20 row-probe rows, three character-probe rows and 2,028
probe characters excluding the suffix. Each recorded two step truncation notices,
exactly 100 persisted SQL lines, and one persisted output-limit notice.
[Fleet-load procedure](iis-fleet-load.md)

The workflow asserts these cases before recording a pass. Its redacted artifact
includes host and fixture evidence, SQL receipt states, and timing summaries.
[Qualification workflow](../../.github/workflows/iis-execution-qualification.yml)
