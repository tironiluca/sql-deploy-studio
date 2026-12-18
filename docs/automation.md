# Scoped CI and API automation

Project administrators create service identities in Settings → CI automation.
Select explicit target IDs, View/Query/Deploy permissions and an expiry (5 minutes
to 365 days). The token is returned once; only its SHA-256 hash is stored. Put the
token in a CI secret store. Rotation invalidates the previous token immediately.
Disabling an identity cancels waiting work and requests running cancellation.
Offboarding the issuing administrator also disables delegated identities.

Each identity belongs to one project and a separate service account. Its issuer
must remain an active project administrator. Every request and background
execution rechecks the issuer, service membership, expiry, target scope and
environment grants. Windows group grants do not expand service permissions.
Where environment policies restrict actions, grant the displayed service user ID
the required actions and ensure the issuing administrator retains those actions.
Use an authorized service profile with background use enabled for execution.
The token does not contain or replace database credentials.

Send `Authorization: Bearer <token>` and optionally
`X-SqlDeploy-Workspace: project:<id>`. Omitting the workspace selects the token's
project. A different workspace is forbidden. Service identities can freeze or
import releases, create plans and deployments, and read their own plans, runs,
status and evidence. They cannot approve, change policies, manage credentials,
run arbitrary queries, publish Git branches, use MCP or connect to live hubs.
Release artifacts follow project release visibility; plans and deployments are
restricted to the submitting service account. Human reviewers use the normal UI.

## Submission and retry contract

1. `POST /api/releases` freezes selected migration versions, or
   `POST /api/git-releases/import` imports a full pinned commit and manifest.
2. `POST /api/plans` binds that release to the selected targets and profiles.
3. `POST /api/deployments` references both IDs with matching mode and target set.
4. Poll `GET /api/deployments/{id}/status`. Pending approval, observation and
   release waits require the usual authorized human decisions. CI cannot bypass
   approval or validation policies.
5. Download `GET /api/deployments/{id}/evidence` with Query permission. The JSON
   joins verified release and plan hashes, approvals, attempts, validation and
   step outcomes. It identifies any bounded/truncated collections. It includes
   release SQL and reviewed nonsecret parameters; restrict artifact access.

Every service submission requires a distinct `Idempotency-Key` (1–128 ASCII
letters/digits, `.`, `:`, `_`, `-`). Reuse the same key and identical inputs after
a timeout. Keys are scoped by workspace, actor and operation; changed inputs
return 409. Successful concurrent submissions persist one artifact or deployment
atomically with the key mapping. Failed validation does not consume the key.
Object property order is ignored; array order is significant. Explicit profile
selections are part of the request identity. Do not change or discard keys to
retry an uncertain deployment. New plans for changed inputs require new keys and
review. Interactive clients can use the same contract optionally.

## Examples and hosting

[PowerShell submission](../examples/ci/submit-release.ps1),
[Azure Pipelines](../examples/ci/azure-pipelines.yml), and the
[Postman collection](../examples/ci/automation.postman_collection.json) contain
placeholders only. Configure the target/profile IDs and migration versions.
Use a stable run key across retries, never a secret. The examples poll until a
terminal state and retain evidence even for failures. A polling timeout does not
cancel a deployment. To promote an existing immutable release, reuse its release
ID when creating a new environment plan instead of refreezing edited drafts.

Require HTTPS and disable request-header/body logging for credentials. A proxy
must forward Bearer authorization unchanged. When IIS enforces Windows
authentication before ASP.NET Core, it can reject CI clients before the token
handler runs: qualify the intended host configuration and network access before
enabling CI. Invalid Bearer tokens cannot fall back to Windows authentication in
the application. Existing interactive Windows authorization remains required.

Local tests cover token expiry/rotation/revocation, workspace/target isolation,
approval denial, atomic concurrent idempotency and status/evidence access. Real
IIS/Negotiate and SQL Server qualification remain in the feature roadmap.
