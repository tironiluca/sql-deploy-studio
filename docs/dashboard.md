# Personal and project dashboards

Dashboard reads stored metadata for the selected workspace. All my workspaces
consolidates personal/project scopes the current account can still access, with
the selected scope first and a limit of 20 per response. Each scope rechecks
membership and current permissions. Loading or refreshing never probes SQL Server.

The view includes pending approvals the Windows/workspace/environment approver
can review, recent run status and immutable hashes, failed validation metadata,
stale polling tasks, saved captures older than 48 hours, observed out-of-band
drift signals, credential expiry/disabled state, maintenance windows/freezes and
sandbox quarantine. Open the detailed pages for SQL, validation results, review
or operational actions. Dashboard records omit SQL text, result values, errors,
connection strings and credential ciphertext.

Checks, captures, drift and credentials honor environment visibility; personal
credential metadata and health observations remain private to their owner.
Polling/drift summaries also honor the Git Sync Windows approver policy.
Skipped/cancelled assertions do not count as failed checks. A polling task is
stale when no successful/retained capture exists within twice its polling
interval (at least 30 minutes). Saved captures are historical artifacts; their
age alone does not establish that a baseline needs replacement.

## Optional connection health

Expand Optional connection health probe, choose a connection and an explicit
authorized profile, then run the probe. Query permission for that environment
and a compatible credential are required. Probes run `SELECT 1`, bound by a
15-second operation timeout and 10-second connect/command limits. There is no
automatic or background health probing.

Stored results identify Healthy, AuthenticationFailed, PermissionDenied,
DatabaseOrPermissionUnavailable, TimedOut, Unreachable, CredentialUnavailable or
ProbeFailed. A failed login, missing permission, unavailable catalog or timeout
does not by itself prove a database outage. The view shows when each probe ran;
results become Stale after 15 minutes or a profile/target revision change.
Disabled and expired credentials are identified separately. Health records are
scoped to the requesting account, even for a shared service profile.

API: `GET /api/dashboard?allWorkspaces=false` returns bounded `workspaces` and an
outer `truncated` flag. Each workspace identifies bounded collections with its
own flags. Recent runs/checks/drift lists are summaries, not complete fleet
metrics. `POST /api/dashboard/probes` requires explicit `targetId` and `profileId`.
It stores status/timing and binding revisions without native SQL diagnostics or
data payloads. Expiry, role changes and quarantine are checked again at probe time.

Local tests verify that dashboard reads succeed with deliberately unusable SQL
credentials, proving no implicit database connections; they also cover role and
environment isolation, personal profile/health privacy, revocation, probe failure
classification and explicit browser selection. Real endpoint health/authentication
behavior remains part of deployment-environment qualification.
