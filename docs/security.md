# Security Notes

Read [workspaces.md](workspaces.md) for the user and project access model, credential profiles, live-log filtering, and the upgrade procedure. Saved secrets now live in scoped `ConnectionProfiles` and `RepositoryCredentials`; the old target and task secret columns are retained only for compatibility and cleared by the bootstrap. Host administrators with the metadata database and encryption key remain able to decrypt stored secrets.

This document describes what the app actually does today (from reading
`api/Services/CryptoService.cs`, `Program.cs`, and the controllers), not an
aspirational target. Treat it as a checklist before running this anywhere
more exposed than a trusted internal dev environment.

## Connection string encryption

`CryptoService` encrypts every target's connection string with **AES-256-GCM**
before storing it in credential profiles in the SQLite `app.db`:

- Key comes from the env var named by `Crypto:KeyEnvVar` (default
  `SQLDEPLOY_ENCRYPTION_KEY`), base64-encoded, must decode to exactly 32 bytes.
- **If the env var isn't set (or doesn't decode to exactly 32 bytes), the
  API refuses to start** (`CryptoService` throws in its constructor, and
  `Program.cs` eagerly resolves it at startup specifically to surface this
  immediately rather than on the first deploy attempt). This used to
  silently generate a random in-memory key instead — any target saved
  under that key became permanently undecryptable the moment the process
  restarted, with no error until the next deploy. **Always set
  `SQLDEPLOY_ENCRYPTION_KEY` explicitly**, including in dev, and keep it
  stable across restarts/redeploys — verified live: an unset/invalid key
  now crashes the container on startup instead of looking healthy.
- Each encryption uses a fresh random 12-byte nonce, stored alongside the
  ciphertext and 16-byte auth tag (`nonce || tag || ciphertext`, base64 with a
  `v1:` envelope prefix; previous unprefixed values remain readable). This
  is the standard, safe way to use AES-GCM — nonces are never reused with the
  same key.
- The API never returns a stored connection string in plaintext over the
  API — `GET`/`POST /api/targets` always mask it as `"********"`. There is
  no endpoint that returns the decrypted value; decryption only happens
  server-side at the point a deployment actually connects.

Generate a valid key:

```bash
# 32 random bytes, base64-encoded
openssl rand -base64 32
```

**Key recovery.** Losing the key makes every stored credential permanently
unreadable, so a metadata backup alone is not a recovery plan. A platform
administrator can create an encrypted application backup that includes the key
(protected by a recovery passphrase) and rehearse that its stored credentials
still decrypt from the archive; see [backup-retention.md](backup-retention.md).
Anyone holding both the archive and its passphrase can recover all credentials, so
keep the two apart. A restore writes the key to `recovered-key.b64`, readable only
by the operating-system account that ran it. Move it into the key store you use
for `SQLDEPLOY_ENCRYPTION_KEY` and delete the file.

## Hosted browser sign-in

[Android and hosted browser setup](android.md) describes the optional
`Authorization:Mode=OpenIdConnect` mode, its role claims, single HTTPS origin,
cookie lifetime and account isolation. Browser accounts use the issuer and
subject from a validated ID token. Sign-out clears the local cookie. It does
not revoke an already issued cookie elsewhere or end the provider session.

## Authentication & authorization — Windows Integrated Auth

This section covers the default Windows mode for shared hosting. The [standalone Windows package](standalone.md)
listens on loopback and uses a private session link that expires when the process
stops. Its stored credential key is protected by Windows DPAPI for the current
Windows user.

Every endpoint (controllers and the `/hubs/logs` SignalR hub) requires an
authenticated Windows identity by default, via `Microsoft.AspNetCore
.Authentication.Negotiate` and an `AuthorizationOptions.FallbackPolicy` of
`RequireAuthenticatedUser()` in `Program.cs` — there's no per-controller
opt-in and nothing marked `[AllowAnonymous]`. An anonymous request gets a
`401` with `WWW-Authenticate: Negotiate`, same as any Windows-Authentication
intranet site; a domain-joined browser/client passes the current user's
credentials automatically.

- The authenticated Windows identity is recorded as the requester, approver, or rejecter.
- **Project administrators can approve their own requests**:
  `POST /api/deployments/{id}/approve` permits self-approval for members with
  the project Administrator role who also satisfy the configured Windows
  approver-group policy. Other workspace requesters receive `403` when their
  internal user ID or name matches the request. Platform administrator status
  alone does not grant self-approval in a project.
- **Access is restricted to the configured AD group**. Set `Authorization:RequiredGroup` before starting the API.
  An authenticated user outside the group receives 403. An unauthenticated request receives 401.
- **Approving/rejecting is further restricted to its own AD group**
  (`Authorization:ApproverGroup`), via a `"CanApprove"` policy (`Program.cs`)
  applied to `POST /api/deployments/{id}/approve` and `.../reject` with
  `[Authorize(Policy = "CanApprove")]`. This is the same `WindowsGroupRequirement`
  mechanism as `RequiredGroup`, just checked against a second, separately
  configurable group — so "who can request/view" and "who can approve" can be
  split later without touching code. **`ApproverGroup` defaults to
  the same group as `RequiredGroup`**, since there's no separate approver
  group provisioned in AD yet; set it to a narrower group in `appsettings.json`
  (or an environment-specific override) once one exists. A user not in
  `ApproverGroup` gets `403` on approve/reject; `GET /api/auth/me` tells the
  UI up front whether the current user `canApprove`, so the History/Pipelines
  pages can disable those buttons instead of letting the request round-trip
  into an opaque failure. Note a named `[Authorize(Policy=...)]` policy
  *replaces* `FallbackPolicy` for that endpoint rather than adding to it, so
  `"CanApprove"` re-checks `RequiredGroup` itself (not just `ApproverGroup`)
  to avoid accidentally dropping that check on the approve/reject actions.
  - **This only enforces on Windows/IIS hosting.** The check needs a real
    `WindowsIdentity` to call `WindowsPrincipal.IsInRole()` against the
    actual Windows access token — group membership isn't otherwise
    resolvable from the claims Negotiate produces (they're raw group-SID
    values, not role-name claims `RequireRole()` could match). The Linux
    container (`api/Dockerfile`) authenticates via NTLM without producing a
    `WindowsIdentity` at all, so on that hosting path the requirement can
    never succeed — **every request gets `403`, for every user, including
    members of the group.** Fixing that would mean configuring
    `NegotiateOptions.LdapSettings` to resolve group membership via LDAP on
    Linux (see Microsoft's Windows Authentication docs); not done here since
    this app is now deployed via IIS (see [iis-hosting.md](iis-hosting.md)).
- **NTLM vs Kerberos, and what that means for the Linux container**: the
  Negotiate handler works on the Linux image this API ships in (see
  `api/Dockerfile`) via NTLM out of the box — no domain-join or extra
  config needed, confirmed by the live handshake test above. Real Kerberos
  SSO (no NTLM fallback, works behind load balancers/proxies more cleanly)
  additionally requires joining the Linux container's host to the domain
  and provisioning a keytab with the right SPNs (`setspn`/`ktpass` on a DC,
  `KRB5_KTNAME` in the container) — see Microsoft's
  [Windows Authentication docs, "Linux and macOS environment configuration"](https://learn.microsoft.com/aspnet/core/security/authentication/windowsauth)
  if that's needed later. Until then, this only works for clients that can
  still negotiate NTLM (any domain-joined Windows client, by default).
  **This app can also be hosted directly on IIS/Windows Server** (see
  [iis-hosting.md](iis-hosting.md)) — the exact same `AddNegotiate()` code
  works unchanged there, and Kerberos is far simpler to get working under
  IIS than under the Linux container, since IIS's own Windows Authentication
  module handles the SSPI/Kerberos negotiation natively (just an SPN
  against the app pool identity, no keytab/domain-join dance).
- Negotiate authentication is connection-oriented (the handshake is bound
  to a single TCP connection) — **do not put a load balancer or reverse
  proxy in front of this API unless it maintains 1:1 connection affinity**
  (the shipped nginx-in-`web/Dockerfile` only proxies the frontend's static
  assets/API calls same-origin to a single `api` container, which is fine;
  a multi-replica API behind a round-robin LB would break auth mid-handshake).
- No CORS policy is configured. This is fine in the shipped topology (nginx
  reverse-proxies same-origin, and Windows-auth credential passthrough
  needs same-origin or a trusted-sites/intranet-zone browser setting
  anyway), but means adding a separately-hosted frontend won't work without
  adding one.
- **Browser-side, this needs no frontend code changes** (the `web/`
  `fetch()`/SignalR calls are unmodified) — but the browser itself only
  passes Windows credentials through automatically when it considers the
  site trusted for "Integrated Windows Authentication": in practice, the
  URL needs to be in the Local Intranet zone (the default for a plain
  hostname with no dots, e.g. `http://sqldeploy/`, or added explicitly) in
  Edge/Chrome/IE on a domain-joined machine. Accessing it as
  `http://localhost:5173` in dev works because `localhost` is intranet-zone
  by default; a real DNS name may need a Group Policy / zone-list entry.
  If a browser isn't configured this way, it prompts for credentials
  instead of passing them silently, or fails with 401 in front-end fetch
  errors that look like a bug in the app rather than a browser setting.

## Arbitrary SQL execution — by design, so control access to it

This tool's entire job is to run whatever SQL is in a migration file against
a real connection string you give it. That means:

- Any authenticated Windows user (the whole intranet population this
  auth setup admits, not just DBAs) who can upload a migration file or
  reach `POST /api/deployments` can run arbitrary SQL — including DDL and
  data changes — against every target you've registered, since there's no
  per-target/per-user access control beyond "authenticated or not."
- Anyone who can register a target via `POST /api/targets` or
  `/api/targets/bulkJson` determines what "targets" exist; there's no
  allow-list of hosts/databases.
- `SqlExecutor` runs `SET XACT_ABORT ON` before every batch so a failing
  statement aborts cleanly, but it does not sandbox or statically analyze
  the SQL in any way (nor should it — that's the point of the tool).

Treat network reachability to this app as equivalent to holding the
credentials of every target registered in it. Restrict who can reach it
accordingly (network segmentation, VPN, or the auth layer above).

## Ad-hoc queries and scripts

PostgreSQL and MySQL scripts always require Query and Deploy access and a ReadWrite profile. The T-SQL guard cannot classify their statements. Each native command uses an unpooled session with a 30-second timeout. Server autocommit rules apply. Avoid secrets in SQL text because users may enable query history.

### SQL Server

`POST /api/queries` and `POST /api/targets/{id}/query` support full T-SQL
scripts, including DDL, DML, procedures, explicit transactions and `GO` batches.
Single SELECT/WITH statements accepted by `ReadOnlySqlGuard` use Query access
and `SqlExecutor.ExecuteQueryAsync`, with a 30-second command timeout and a
transaction that is always rolled back. The guard is a conservative heuristic.

All other SQL uses write credential resolution, requiring deployment permission,
environment grants, and a compatible ReadWrite profile. Scripts execute normally
on one session per target, with the configured deployment command timeout per
batch. Autocommit statements and explicit COMMIT persist changes; transactions
still open when the request ends are rolled back. SQL Server permissions remain
authoritative. Earlier committed work is retained if a later batch fails.

SELECT results have no row cap. Scripts capture up to 100 result sets per target;
message output is bounded by the deployment output limits. Execution continues
after the result-set capture limit so subsequent statements and COMMIT/ROLLBACK execute.
Completed result sets and messages remain available when a later statement fails.

Explorer and MCP query endpoints retain their single-statement read-only guard
and rollback-only executor.

## Other things worth knowing

- The API's own bookkeeping database (`app.db`, SQLite) is created and updated
  via real EF Core migrations (`api/Persistence/Migrations/`), applied at
  startup by `DatabaseInitializer.EnsureMigratedAsync`. An `app.db` that
  predates this (no `__EFMigrationsHistory` table) is baselined automatically
  on first startup — the pre-migrations tables are marked as already applied
  without being re-created, then any newer migrations run normally. Adding a
  new entity/table going forward just needs `dotnet ef migrations add
  <Name> --project api --output-dir Persistence/Migrations`.
- `DeploymentLog` and `DeploymentTargetStatus` rows are written for every
  deployment (via a single-writer queue, `DeploymentWriteQueue`, so the
  parallel per-target tasks don't race on SQLite writes) and exposed via
  `GET /api/deployments`/`GET /api/deployments/{id}` — see
  [api-reference.md](api-reference.md).

## Notifications, scratch verification and scheduling

- **Notification secrets.** The chat webhook address (it is usually a bearer secret: anyone
  holding it can post to the channel) and any SMTP password are read only from server
  configuration, preferably environment variables. The API never returns them, the UI cannot
  set them, and they are kept out of logs. Alerts contain names and counts only, never SQL,
  connection strings or tokens ([notifications.md](notifications.md)). A webhook address that
  leaks must be rotated at the chat service.
- **Verify migration changes a real database.** It applies and rolls back migrations, so the
  server refuses to run it on any connection that is not tagged `SCRATCH`, `SANDBOX` or
  `VERIFY` (`Verification:AllowedTags`). The tag is the only guard: anyone in the app's access
  group can edit tags in Available Connections, so keep the group tight and tag only databases
  that are safe to modify. Verification is not an approval-gated operation.
- **Scheduling does not bypass approval.** A scheduled Apply or Rollback is approved like any
  other and the approved SQL is the same text the approver previewed. Cancelling, pausing or
  resuming a request, including a running one, is limited to its requester or an
  approver, and each action is audited.
- **Static checks are advisory.** They can miss dangerous SQL (dynamic SQL, code reached
  through `EXEC`) and can flag harmless SQL. They help a reviewer; they are not a control.
