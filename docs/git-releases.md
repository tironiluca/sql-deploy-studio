# Executable releases from Git

Observed-schema **Git Sync** remains a capture/history feature. Executable release
sources use **Migration Scripts → Git release sources and review branches**.
Choose an authorized repository credential and a full 40-character (SHA-1) or
64-character (SHA-256) commit. Branches, tags and abbreviated hashes are rejected.
HTTPS repository URLs cannot include password, query or fragment credentials.

The pinned commit contains a UTF-8 JSON manifest, for example `release.json`:

```json
{
  "formatVersion": 1,
  "files": [{"path": "migrations/0001_lookup.sql", "sha256": "<SHA-256 of the exact UTF-8 SQL text>"}],
  "release": {
    "name": "Lookup release",
    "versions": ["0001"],
    "parameters": [],
    "dependencies": [],
    "assertions": []
  }
}
```

The `release` section follows `FreezeReleaseRequest`, including typed parameters,
dependencies, SQL assertions and schema prerequisites. All referenced SQL is
verified against the commit and manifest hash before normal release freezing.
Only regular blobs are accepted; symlinks, submodules, traversal, Git internals,
duplicate file names and oversized payloads are rejected. Bounds: 200 files,
1 MB per input and 8 MB of SQL. File names supply migration IDs/order; the
manifest's reviewed definitions supply execution selection and dependencies.

The immutable artifact records repository, commit and manifest provenance in
`sourceRevision`. Import does not overwrite workspace SQL or enqueue deployment.
In **Deploy → Migrations → Use an immutable release**, select the imported
artifact and enter its nonsecret typed values. Planning, profile grants,
environment policy, approval, validation and promotion use the same release
services as interactive requests. Later repository or draft changes cannot alter
the frozen SQL. Reimport is a new immutable artifact.

## Generated migration review branches

Select unchanged workspace migrations, a pinned base commit, PR target branch
and title. **Freeze selected files for Git review** records the exact file
revisions and an encrypted payload. An explicit **Publish review branch and
draft PR** action creates `sql-deploy/review/{delivery-id}`, SQL files under
`migrations/` and a generated `sql-deploy/release.json` manifest. Review/edit
manifest parameters, dependencies and assertions before merging a typed release.
These paths are separate from observed `schemas/` captures.

Publishing requires Deploy and ManageConnections. Initial publication checks
that the target branch still equals the pinned base. The branch is never forced
or overwritten with a different commit. Git index/object commands construct the
commit without checking out repository files, invoking repository hooks or
executing build scripts. The draft PR supports Azure DevOps Services
(`dev.azure.com`) and GitHub (`github.com`). Each provider's PR API is used with
its documented source/target fields: [Azure DevOps create](https://learn.microsoft.com/en-us/rest/api/azure/devops/git/pull-requests/create?view=azure-devops-rest-7.1)
and [GitHub pull requests](https://docs.github.com/en/rest/pulls/pulls).

Delivery records retain the frozen base, SQL payload hash, review branch, commit,
status and PR link. Retry the same delivery ID after an interruption: its commit
is deterministic, the remote branch is verified and an existing PR is reused.
Concurrent requests claim one delivery. A delivery that failed is `RetryRequired`
and can be retried at once; a claim whose process stopped can be retried after five
minutes. If the host still completes the push or pull request of an earlier
attempt, the attempt that owns the delivery uses that branch and pull request. A push may succeed before the API records success, so do
not create a fresh delivery just to retry. Closed/merged PRs are also recognized.
Merging is a separate repository review action and never deploys a database.

Repository tokens use encrypted credential storage and Git environment headers,
never process arguments or checked-out configuration. Credential helpers,
global Git configuration and HTTP redirects are disabled for release delivery,
because Git would send the token to the host it is redirected to. If a repository
was renamed or moved, create a credential for its new URL;
authorization and credential revisions are rechecked before pushing. Temporary
Git directories are removed, including Windows read-only objects. Provider errors
do not echo response bodies or tokens. Git operations have a bounded request
timeout and cancelled child processes are terminated.

API: `POST /api/git-releases/import` takes `{credentialId,commit,manifestPath}`;
`POST /api/git-releases/reviews` takes `{credentialId,baseCommit,targetBranch,title,files:[{file,revision}]}`;
`GET /api/git-releases/reviews` lists the caller's delivery records;
`POST /api/git-releases/reviews/{id}/publish` takes `{fingerprint}`.

`GitDeliveryHttpTests` runs these steps against a local Git server that speaks HTTPS,
checks tokens and fails on request, with the GitHub and Azure DevOps pull request
calls. The [recorded results](qualification/sql-server-2022.md) do not qualify a real
repository's credentials, permissions, network policy or pull request settings.

### Permissions for the repository token

Use a token for the one repository, with an expiry date.

| Provider | Import | Publish |
|---|---|---|
| GitHub (`github.com`), fine-grained token | Contents: read | Contents: read and write; Pull requests: read and write |
| Azure DevOps Services (`dev.azure.com`), personal access token | Code: read | Code: read and write |

Azure DevOps answers an invalid token with a sign-in page instead of an error. The
delivery then says that the pull request API did not return the expected data.
