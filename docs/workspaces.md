# Users workspaces and credentials

SQL Deploy separates personal work from project work. Each authenticated Windows identity has an internal user ID and a private workspace. Connections, migration files, snapshots, comparison overrides, deployments, pipelines, saved queries, Git tasks, audit records, and their derived history are scoped to the selected workspace.

Use the workspace selector in the header to switch context. Switching clears page state and target selections. Choose a **Default workspace** in **Settings → General** to open it after sign-in instead of **My workspace**; a workspace you can no longer reach is ignored. New connections in **My workspace** are private. Create projects and manage membership in **Settings**. A colleague must sign in once before their account can be added.

## Connections and credential profiles

A target describes a saved database connection. Its credential profiles contain the encrypted connection strings. A deployment refers to the target and a reviewed credential binding rather than owning a connection string.

When editing a connection or credential profile, paste a replacement string or choose **Build from connection details**. **Use connection details** replaces the current draft. Leave the replacement blank to retain the stored credential. Password fields clear when the editor closes or the authentication mode changes.

**Credentials and sharing** on a connection lets you add or rotate personal credentials, configure a project service profile, classify it as ReadOnly or ReadWrite, disable it, and grant background use. Personal profiles are visible and usable only by their owner. A project service profile permits use by authorized project members without revealing its secret. ReadOnly is an application classification; configure the SQL login with the actual database permissions it should have.

The resolver prefers personal credentials to service credentials and chooses a compatible purpose. Profiles of the same kind are ordered by ID. Explicit selection between multiple compatible profiles is a later enhancement. Query-only members cannot use a project's ReadWrite service profile. A profile marked ReadOnly cannot be used for writes.

Background deployments and Git Sync need **Allow background deployment and scheduled use** on the database profile. Git profiles have a separate unattended publishing grant. These grants are off for newly imported connections and migrated legacy profiles. A connection's create form can grant background use explicitly.

Before a deployment starts, the server rechecks its requester's account, project permissions, target revision, bound profile revision, and background grant. An edit or revoked grant makes the request fail before SQL execution. Currently running SQL is allowed to finish using the already established identity; interruption and recovery controls belong to the execution reliability milestone.

Use a project workspace for Apply and Rollback. Members with the project Administrator role can approve their own deployment requests; other requesters need a different authorized approver, including after an account display-name change. Approval still requires membership in the configured Windows approver group. Platform administrator status alone does not grant this project exception. Personal workspaces support queries, schema tools, and dry runs. Windows sign-in to the application does not automatically delegate that user's Windows token to SQL Server; Integrated Security in a saved profile uses the server process's available identity.

## Server setup and database discovery

In **Available Connections**, choose **Add connection**, select **Database engine** and enter the server and credentials. Switching engines clears the draft credentials. If you leave **Name** blank, the form uses the database or server address. Existing connections are upgraded to SQL Server. A saved connection and its profiles share one engine. To change engines, create a new connection.

| Engine | Address | Blank database | Discovery |
| --- | --- | --- | --- |
| SQL Server or Azure SQL | Server, optionally with an instance or comma and port | Login default | Online user databases |
| PostgreSQL | TCP host and port, default 5432 | Connects to `postgres` | Non-template databases that allow connections and grant CONNECT |
| MySQL | TCP host and port, default 3306 | No database selected | Visible schemas excluding system schemas |

PostgreSQL and MySQL use explicit usernames and passwords. The form defaults to TLS with certificate and host verification. Keep verification enabled for production. The API accepts a [limited set of connection options](api-reference.md#post-apitargets). Use a database login with only the required privileges.

All three engines support encrypted profiles, sharing, discovery, connection tests, dashboard probes and [interactive SQL](query-workspace.md#database-engines). Deployment, background access, schema tools and other workflows support native engines subject to the [engine compatibility matrix](multi-engine.md). Explicit database names are recommended for all deployment connections. Choose **Use a connection string** for additional supported connection options.

Select **Discover databases** to list up to 250 databases visible to the entered login. Choose a database from the result and select **Add** to save the connection. Discovery requires Query and Manage Connections permissions in the selected workspace. Discovery runs against the entered SQL endpoint and does not save credentials.

For Azure SQL Database or Managed Instance, enter the endpoint and port from your Azure configuration. Select **SQL Server login** or **Microsoft Entra service principal**. For Entra, enter the application client ID and client secret. The structured form uses encrypted connections with certificate validation for Entra. The SQL principal needs access to the target database, and the application host needs network access to the server. [Microsoft SqlClient authentication modes](https://learn.microsoft.com/en-us/sql/connect/ado-net/sql/azure-active-directory-authentication)

Azure SQL Database lists databases from the logical server's `master` catalog when the login can access it. With a database-scoped login, enter the database name so discovery can use that catalog. Service tier, service objective, and elastic pool appear when the login has access to that metadata. [Azure SQL database catalog](https://learn.microsoft.com/en-us/sql/relational-databases/system-catalog-views/sys-databases-transact-sql) · [Service objectives](https://learn.microsoft.com/en-us/sql/relational-databases/system-catalog-views/sys-database-service-objectives-azure-sql-database)

## Create a shared workspace

In shared Windows hosting, open **Settings → Projects and sharing**. Enter a project
name and use **Share at creation** to select a **Windows colleague** or an **AD security
group**. Enter the colleague's full Windows sign-in (`DOMAIN\username`) after they have
signed in once, or enter the group name or SID. Choose the initial role (Viewer by
default), then select **Create and share workspace**. The project and grant are created
together; an invalid recipient does not leave an empty project behind.

The creator remains a project administrator. Colleagues can select the project from
the workspace picker after sign-in or reload. Same-domain membership alone does not
grant access. For additional access, select the project and use **Project members**
or **Windows group membership** in the same Settings tab. Removing someone from AD
removes their group-based grant after membership is rechecked; any separate direct
grant remains. Standalone mode does not offer AD sharing.

The project starts empty. Personal credentials, history and files stay private. Use
the explicit connection/script copy or share controls to bring selected resources
into the project.

## Sharing and existing history

Sharing moves a personal connection into a project where the owner has connection-management permission. Personal credentials stay personal. Configure a service profile separately if colleagues should use a shared credential. Outstanding deployments and Git Sync tasks must be resolved before the move.

To keep a personal connection, use **Duplicate to project** on its row or select several
connections, choose the destination project, and click **Duplicate selected to project**.
This creates new connection and credential IDs in a project where you manage connections.
Names, tags, folders, environment, description, and your own personal credential profiles
are copied. Credentials remain personal to you and background use starts disabled;
configure a project service profile separately for colleagues. Original connections,
profiles, history, snapshots, and Git Sync tasks stay in My workspace. Up to 100 connections
can be copied per request. Each copy commits independently; changed or missing sources
are reported and remain selected. Repeating a successful copy creates another independent
connection. The source revision is required.

Project Deploy and Migration Scripts also offer **Choose from My workspace** to copy
your personal migration scripts, including topic, version group and step. See the
[migration guide](migrations.md#managing-migration-scripts) for selection and bulk editing.

To share several connections at once, tick them in **My workspace → Available Connections** (the header checkbox selects every connection currently shown), choose a project, and confirm **Share selected**. The project list offers only projects where you manage connections. Each connection moves on its own: any that changed since the list loaded, or still have outstanding deployments or Git Sync tasks, stay in your workspace and are listed with the reason, while the rest move. Those that stayed remain selected so you can retry after resolving them. Up to 100 connections can be shared in one request.

Earlier snapshots, scripts, deployment history, and audit records retain their original workspace. Sharing a connection does not publish earlier private history. Connection deletion removes credential profiles while retaining historical records and snapshots.

## Project roles

The application access AD group still governs entry. The configured approver AD group is also required on endpoints carrying the existing CanApprove policy, including approvals and Git Sync. Project permissions add another access check.

| Role | Project capabilities |
|---|---|
| Viewer | View connection metadata, migration source, snapshot summaries, and deployment status. SQL output is hidden. |
| QueryUser | Viewer capabilities plus read queries and live schema tools using an authorized profile. |
| Deployer | QueryUser capabilities plus migration changes, deployment submission, cloning, and sandbox verification. |
| Approver | View and review requests and approve or reject another user's request; this does not grant query access. |
| Administrator | All project capabilities, self-approval of deployment requests, connection management, service profile management, and membership management. |

Keep at least one project administrator. Removing membership takes effect on subsequent requests and live-log recipient selection. Disabling an account also disables its Git Sync schedules and cancels its pending, blocked, scheduled, and queued deployments. Already running SQL continues as described above. Platform administration does not grant membership in every project or access to another user's private workspace.

## Ownership transfers and offboarding

Use **Settings → Projects and sharing → Ownership and offboarding** to review
selected connection, query/snippet and snapshot transfers. The source must be
your personal workspace or a project you administer. Project destinations also
require administration and environment management grants in both scopes. An
active user's personal workspace can receive an explicit ownership transfer;
platform administrators can select recipient accounts in the UI. Transfer does
not give platform administrators read access to another user's personal SQL.

The review lists affected resource/job counts, blockers and credential effects.
It lasts 15 minutes, belongs to the reviewing actor and source workspace, and
is rejected if affected resources or jobs change. Transfers block unfinished
deployments, unreconciled executions and active/pending Git publishing. Credential
profiles arrive disabled with background use revoked; personal credential
ownership is retained. Git Sync tasks arrive paused with execution and repository
bindings cleared. Configure fresh authorized bindings before enabling them.
Deployment history, immutable releases/plans and existing audit records stay in
their original scope. Selected snapshots retain their provenance.

Member removal also requires review. A project administrator can select an
existing active member as successor and remove their own direct membership in
the same action. Keep another active direct administrator before offboarding a
sole administrator. Windows group grants are independent of direct membership;
remove directory grants separately when revoking all project access.

Platform administrators can review account disablement. The review exposes
counts rather than another user's private SQL or secrets. Applying it disables
the account and owned credentials, pauses Git Sync schedules, cancels waiting
deployments and requests cancellation of running SQL. Committed SQL and recovery
records remain; reconcile interrupted execution before rerunning. Personal
resources and historical identities are retained. Existing membership deletion
and account-disable API calls now require an ownership review ID/fingerprint;
unreviewed requests return `409`. Re-enabling an account does not restore old
credential or scheduling grants.

`POST /api/ownership/preview` accepts `action` (`Transfer`, `RemoveMember`, or
`OffboardUser`), optional `destinationWorkspace`, selected `targetIds`, `queryIds`
and `snapshotIds`, or the affected `userId` and optional `successorUserId`.
`POST /api/ownership/{id}/apply` accepts `{fingerprint}`. Applied review IDs are
safe to retry; each action appends audit events without rewriting old records.

## Personal preferences and queries

SQL formatting, highlighting, schema comparison preferences, Query defaults, appearance overrides, connection favorites, the start page, and the default workspace are saved under the user's account. They follow the user between browsers.

**Settings → General** sets the start page, which opens when the address names no page (a bookmarked page still opens as bookmarked), and the default workspace. **Settings → SQL editor → Query defaults** sets how a new Query session starts: the default connection, word wrap, and whether SQL history is kept. The default connection is remembered separately for each workspace because a connection belongs to one workspace; if it is removed or access is lost, the first connection is used. The Query page toolbar toggles change only the current session. The explicit **Import legacy browser SQL preferences** action copies old browser settings into the signed-in account; there is no automatic import from a potentially shared browser. Navigation collapse and query panel width remain browser layout settings.

The Query page includes a saved query and snippet library for the selected workspace. Project assets are shared with project members; saving or deleting requires the Query permission. Select **Save as → Snippet** to save a reusable fragment, then **Insert snippet** to insert it at the editor selection. Insertion merges compatible parameter definitions and rejects conflicting names or types. **Open saved query** opens either kind in a new tab.

### Typed query parameters and comparison presets

Open **Query parameters** to declare up to 100 parameters. Data values use `@name` in SQL. Supported types are `Int`, `BigInt`, `Decimal`, `Bit` (`true`/`false`), `NVarChar` (up to 4,000 characters), `UniqueIdentifier`, and `DateTime2`. Clear **Required** to allow NULL; **Use NULL** explicitly selects it. Required values must be supplied and cannot be NULL. Names are unique without regard to case and contain ASCII letters, digits or underscores, starting with a letter or underscore.

A value is refused unless the database can receive it exactly as entered:

- `Decimal` uses a point as the decimal separator, no thousands separators and no exponent, with at most 28 significant digits: `1234.5`, not `1,234.5` or `1234,5`.
- `DateTime2` is an ISO date with an optional time and up to seven decimals: `2026-12-31`, `2026-12-31T23:59` or `2026-12-31 23:59:59.1234567`. A closing `Z` is accepted and dropped. Other offsets are refused, because `datetime2` cannot store them.
- Text is stored as entered, including spaces, and an empty value is an empty string, not NULL.

The same rules apply to release parameters, validation expectations and clone filters. A release frozen by an earlier version with another form of expected value must be frozen again before it is planned. Existing plans and clone jobs keep the value they were approved with, so they can still run and be rolled back.

Identifiers are separate `NVarChar` definitions with **Identifier** selected. Use an unquoted `{{name}}` for each schema, table, column or other single name component, for example `SELECT @id FROM {{schema}}.{{table}}`. Each identifier is limited to 128 characters and quoted with SQL Server brackets, including escaped closing brackets. A dot inside a supplied value belongs to that one name; use two placeholders for a qualified name. Placeholders inside quoted SQL, quoted names or comments are rejected, as are undeclared data parameters and unresolved placeholders. Data values are bound as SQL parameters, never substituted into SQL. The existing read-only guard, selected credential profiles and timeout still apply. SELECT results have no row cap.

Definitions are saved with queries and snippets. Entered values remain in the current tab only: they are excluded from saved assets, history, account preferences and audit records. Opening a saved asset or history entry asks for values again. Keep credentials in credential profiles, and keep secrets out of SQL text, parameter names and preset names; SQL text itself is persisted when saved or when history is enabled.

In **Schema Compare → Options → Presets**, save up to 25 named combinations of object types and comparison rules. Presets belong to your account and follow you between workspaces and browsers. Apply a preset and compare again to refresh stale results. Presets do not select databases, enable destructive drops or change workspace ignored-name records. Names must be unique within your presets. Concurrent preference edits require a reload after a conflict.

Query history is personal within the workspace, is off by default, and retains at most 100 opted-in executions. It stores the original SQL template, parameter definitions, target/profile identifiers, time, and failure counts; it never stores result rows or entered parameter values. Users can load and clear their history.

Settings writes and query edits use revision checks. A conflicting save returns HTTP 409 and requires a reload rather than replacing newer content silently.

## Git credentials

Manage reusable repository credentials in Settings. A credential is restricted to its configured HTTPS repository URL, belongs to a user or project, and has its own background-use grant and disable switch. Tokens are never returned. Deleting a task leaves the credential available in the library.

New tasks can use `repositoryCredentialId`. The older `credentialSourceTaskId` request remains compatible: the server resolves the referenced task's credential and checks its ownership. Visibility of a task alone does not grant use of its owner's personal token. Branch discovery cannot send a saved token to a different repository URL.

## Legacy migration and rollout

Set `Authorization:AdministratorGroup` explicitly. The repository configuration initially uses the existing administration group; deployments can configure a narrower group. Its members can select **Legacy workspace**, manage existing resources, and assign legacy connections to registered users or projects from the connection's sharing panel.

On startup, EF migrations add the workspace tables and columns. The bootstrap then moves existing resources into Legacy workspace, copies encrypted database and Git credentials into profiles, clears the old secret columns, and initializes connection revisions. IDs, history, and the ciphertext are preserved. New encryption envelopes start with `v1:`; previous unprefixed AES-GCM ciphertext remains readable with the same key.

Existing Git Sync tasks are paused because they lack an explicit execution identity and grant. Enable the required database and repository background grants, then edit the task to bind an authorized requester before resuming. Legacy deployment requests without an execution identity cannot be approved or started; cancel and recreate them with valid bindings. The bootstrap is idempotent and does not duplicate profiles on another startup.

Set `Authorization:LegacyMigrationAccount` to the full Windows identity reported by `GET /api/workspace/session`, for example `EXAMPLE\migration-operator`. Only that authenticated account can import or destroy the Legacy workspace. Leave the setting empty to disable both operations. With **My workspace** selected, open **Settings → Projects and sharing** and choose **Import Legacy workspace**, then **Destroy Legacy workspace**. Administrator group membership does not grant these two actions. Import moves all workspace resources into that account's personal workspace, preserving IDs, encrypted secrets, and related history, and copies the SQL migration files without overwriting conflicting personal files. Imported credentials become personal credentials with background use disabled; edit Git Sync tasks to establish fresh execution bindings before resuming them. Outstanding deployments, unreconciled executions, enabled Git Sync tasks, and unfinished publishing must be resolved first.

After import, Legacy workspace closes to further access and changes. Destruction requires the completed import, an empty Legacy workspace, and matching personal copies of every remaining Legacy SQL file. It removes only the original SQL files and records permanent retirement; imported data remains in My workspace, and Legacy does not reappear after restart. Both operations can be retried safely.

On IIS, the app pool identity needs Modify access to both `Migrations` and `WorkspaceMigrations`, including permission to delete Legacy SQL files. Removal clears read-only attributes only after verifying matching imported copies and leaves the runtime `Migrations` directory and its ACLs in place. If a file is locked or access is denied, the error identifies the file and the API log records the exception; resolve the access issue and retry **Destroy Legacy workspace**. The IIS deployment script preserves `WorkspaceMigrations` so later deployments retain imported and newly saved SQL files.

Before deploying this upgrade:

1. Record outstanding deployments, schedules, Git tasks, and intended resource owners.
2. Back up app metadata using SQLite's backup API or while the application is stopped. Preserve any required SQLite sidecars as a consistent set. Include migration directories, including `WorkspaceMigrations`.
3. Preserve the current encryption key through a separately protected recovery process. An app metadata backup alone cannot recover encrypted credentials after losing that key. A platform administrator can create an encrypted application backup that includes metadata, migration files and the key, and rehearse recovery before the upgrade; see [backup-retention.md](backup-retention.md).
4. Deploy the upgrade, verify the configured administrator can open Legacy workspace, then assign resources and review background grants.

An application downgrade requires a matching metadata and artifact backup because the old application reads the old secret columns. Do not downgrade binaries alone after the bootstrap has moved credentials. The automated migration rehearsal tests upgrade an older database, run the bootstrap twice, back up the resulting SQLite database, and verify restored history and credential decryption.

Global webhook and email channels currently receive Legacy workspace events only. Personal and project activity is not forwarded to those global recipients. Project-specific routing and durable notification delivery remain in the operations milestone. Tests exercise application authorization with test identities; the deployed Windows group and Negotiate configuration still needs verification in its hosting environment.

## API additions

Send `X-SqlDeploy-Workspace` with a workspace ID returned by the session endpoint. Omit it to select the signed-in user's personal workspace. The server validates membership for every request; knowing a workspace ID grants no access.

| Endpoint | Purpose |
|---|---|
| `GET /api/workspace/session` | Current internal user ID, selected workspace, available workspaces, and capabilities |
| `POST /api/workspace/projects` | Create a project and its first administrator; optionally provide `initialAccess: {kind, principal, role}` (`account` or `group`) |
| `GET /api/workspace/members` | Project membership for administrators |
| `PUT /api/workspace/members` | Add or change a registered user's role using `userName` and `role` |
| `DELETE /api/workspace/members/{userId}` | Remove a member while preserving an administrator |
| `GET /api/workspace/profiles/{targetId}` | Authorized credential metadata, without secrets |
| `PUT /api/workspace/profiles/{targetId}` | Create, rotate, grant background use, or disable a profile |
| `POST /api/targets/{id}/test` | Test an authorized credential and return safe endpoint details |
| `POST /api/workspace/connections/{targetId}/share` | Move a personal connection into an authorized project |
| `POST /api/workspace/connections/{targetId}/duplicate` | Copy a personal connection with `{projectId, revision}`; returns `targetId`, `copyId`, `message` |
| `POST /api/workspace/connections/duplicate` | Copy 1–100 personal connections with `{projectId, connections:[{targetId, revision}]}`; returns per-source `results` with `copyId` or a failure `message` |
| `POST /api/workspace/connections/share` | Move up to 100 personal connections into an authorized project. Send `projectId` and `connections` (`targetId` and `revision` each). Returns a `results` entry per connection with `shared` and, when it stayed, a `message` |
| `POST /api/workspace/legacy/connections/{targetId}/assign` | Platform administrator assignment of a legacy connection |
| `POST /api/workspace/legacy/import` | Configured migration account only: import Legacy into the current user's personal workspace |
| `DELETE /api/workspace/legacy` | Configured migration account only: destroy empty Legacy after a completed import |
| `GET /api/workspace/repository-credentials` | Authorized reusable repository credential metadata |
| `PUT /api/workspace/repository-credentials` | Create, rotate, grant background use, or disable a repository credential |
| `GET /api/workspace/audit` | Recent events in the current authorized scope |
| `GET /api/workspace/users` and `GET /api/workspace/projects` | Platform administrator ownership-mapping metadata |
| `PUT /api/workspace/users/{id}/state` | Platform administrator account disable or enable action |
| `GET /api/account/preferences/{key}` | Current user's preference value and revision |
| `PUT /api/account/preferences/{key}` | Save a value with its current revision |
| `GET /api/account/queries` and `PUT /api/account/queries` | Workspace query/snippet library with `kind`, typed `parameters` and revision checks |
| `DELETE /api/account/queries/{id}?revision=...` | Delete an unchanged saved query |
| `GET /api/account/query-history` and `DELETE /api/account/query-history` | Read or clear the current user's workspace query history |

Target updates and deletes require the current connection revision. Multi-target query requests may include `recordHistory: true`. Credential usage, sharing, membership changes, and resource mutations produce audit events containing identifiers and action names rather than secret values or query results.

## Connection groups and header colors

Available Connections, Query, and Deploy offer **Group by server**, saved under
your account. Expand a heading to select individual connections. Search and
favorites keep the same individual entries. Two databases on one server share a
group; named instances and explicit ports remain separate. Endpoint labels use
SQL Server connection-string parsing without opening a database connection.
Unpopulated or unreadable entries appear under **Unknown server**.

Give a server a friendly name with **Server name** on a connection (or on a
credential profile). Groups, search and the Query explorer then use that name
instead of the raw server, for example **Production SQL** rather than
`db-east.example.test\sql2019`. Name a server once: other connections on the same server
without their own name take it. Connections that share a name group together
even when they are on different servers, such as a primary and its failover
partner, and names compare without regard to case. Like the header color, the
name belongs to each profile, is limited to 100 characters, and is display text
only; clearing it returns the group to the server name. Changing the name revises
the credential profile, as changing its header color does; saving a connection
without touching the field leaves it alone.

Set **Header color** on a connection or credential profile; **Reset header color**
restores the theme. Each profile owns its own color, even for the same target.
Query context and result headers, including failed results, use the actual
resolved entry. Deploy and History retain per-entry labels and colors with their
execution records and live logs. Foreground colors are chosen for contrast in
light and dark themes. These views never expose saved connection strings.

To color a set of connections, select them in **Available Connections** and
open **Header color palette**. Search for an environment such as Production
and use **Select all shown connections** to select the matching entries. The
preview assigns shades from **From color** to **To color** by connection name.
A single connection uses **From color**. The palette includes selected entries
hidden by the current filter. **Apply palette** saves the preview to your
personal credential headers without revising the credentials.

Validation: API metadata, ownership, rename, replacement, server name and
migration tests; web grouping and contrast unit tests; browser grouping/reload,
server name editing, selection, contrast and failed-result color tests. `ConnectionEntryTests`
runs two credentials of one connection against each engine. Real Windows/AD hosting
verification remains open.

## Explicit operation credentials

Open **Credentials** beside the workspace selector in the header, select a
connection, and choose a personal or service entry. This applies to operations in the current workspace,
including Query and its explorer, comparisons, snapshots, Fleet, clones, and new
deployments, pipelines, or Git Sync task bindings. Reset selections to restore
automatic compatible selection. Choices last for the current workspace session.
An unavailable explicit entry fails; it does not silently switch to another.

Background work freezes the entry ID, target and profile revisions, and safe
header labels. The worker rechecks current ownership, membership, purpose,
expiry, disabled state, and background grants before executing queued work.
Credential changes require new reviewed deployment requests. Query history
records the actual entry context without credentials or result rows.

The credential editor displays the last recorded rotation and successful test.
Use **Test selected credential** to test that entry. A disabled or expired entry is
reported as unavailable without contacting the server. Optional expiry is declared
metadata, enforced by SQL Deploy; it does not discover SQL Server password
expiry. Replacing a secret clears its successful-test timestamp.


## Windows groups and environment action grants

Project administrators manage **Settings → Projects and sharing → Windows group
membership**. Map a Windows security-group name or SID to Viewer, QueryUser,
Deployer, Approver or Administrator. Direct and mapped roles combine, but group
roles are not copied into permanent direct memberships. Removing a mapping
removes that source of access; independent direct grants remain. Group mappings
use revisions and are audited. The API is `GET`/`PUT /api/project-groups` and
`DELETE /api/project-groups/{sid}?revision=...` within the selected project.

Windows hosts read transitive security groups through the app service identity
using [Microsoft's directory API](https://learn.microsoft.com/en-us/dotnet/api/system.directoryservices.accountmanagement.userprincipal.getauthorizationgroups).
No directory password is accepted or stored. Configure
`Authorization:DirectoryDomain` when domain discovery does not identify the
intended directory. `Authorization:GroupCacheSeconds` defaults to 5 (0–30), so AD
membership changes may take that cache interval plus lookup time to be observed.
`Authorization:DirectoryTimeoutSeconds` defaults to 15 (1–60). Native directory
lookups have four concurrent slots and bounded caller/admission waits. Failure
returns no group-derived grant and no native diagnostic. Direct grants remain
available. The Windows host, service identity, trusted domains and nested groups
must be qualified in the intended AD environment; local role fixtures do not
establish that qualification. Group mapping fails closed on unsupported hosts.

In the environment-policy editor, **Restrict actions in this environment**
enables an explicit list of accounts and group SIDs for Query, Deploy, Approve
and ManageConnections. Project roles remain the upper limit. With restrictions
off, project roles apply. With restrictions on and an empty list, these actions
are denied to everyone. Project administrators retain access to edit the policy.
Administrator membership does not bypass environment actions. Grants cover the
registered connection's environment; SQL Server permissions remain required.

The policy API accepts nullable `rules.actionGrants`: null means unrestricted;
`[]` denies actions; entries contain exactly one `userId` or `groupSid` plus a
`permissions` flag list. Referenced accounts must already have signed in. Changes
to action grants change the reviewed policy revision. Required approvers count
only for environments where they currently have approval access. Workers check
current project/group rights and environment actions before further SQL.

Connection creation, edits and deletion require environment management rights.
Moving a connection between environments checks both its original and proposed
environment. Shared credentials and polling settings require their management
grants as well. Personal credentials remain owned by their user; SQL use still
checks the target action and the profile's grants. Polling publication checks
current access to the environment frozen when the capture was claimed, while
retaining its immutable pending payload.

New plans, schema snapshots and polling captures retain the source environment.
Stored output, validation evidence, schema comparisons/exports and replayed
history honor current grants against that source even if connection metadata
later changes. Old evidence without a determinable source is withheld once its
workspace has restricted policies. Metadata summaries remain available under
project viewing permissions. Live SQL log recipients are checked from connected,
enabled users against current project and environment query grants; removing
explicit membership or mappings takes effect on subsequent delivery. AD group
revocation follows the bounded directory cache above.
