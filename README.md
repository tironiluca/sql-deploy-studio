# SQL Deploy

## Quick start

For local use on Windows x64, extract the standalone ZIP and run `SqlDeploy.Api.exe`.
It opens the bundled app in your default browser. Standalone mode requires no
Active Directory, IIS, or separate frontend server. See [standalone hosting](docs/standalone.md)
to build the package and configure SQL Server connections.

For Android, use the [hosted browser setup](docs/android.md) with HTTPS and
OpenID Connect. The server runs the databases' client drivers. Phones use a
touch SQL editor with native selection and a compact toolbar.

Shared hosting defaults to Windows Integrated Authentication and configured
directory groups. For IIS setup, see [IIS hosting](docs/iis-hosting.md).

For local development with Docker Compose:

1. Copy `.env.example` to `.env`.
2. Set `MSSQL_SA_PASSWORD` to a strong local SQL Server password.
3. Set `SQLDEPLOY_ENCRYPTION_KEY` to a base64-encoded 32-byte key. Generate one with `openssl rand -base64 32` and keep it stable for the lifetime of the app database.
4. Set `SQLDEPLOY_REQUIRED_GROUP` and `SQLDEPLOY_ADMINISTRATOR_GROUP` to Windows groups from your environment. See the [authentication configuration](docs/security.md#authentication--authorization--windows-integrated-auth).

```bash
docker compose up --build
```
- Web UI: http://localhost:5173
- API: http://localhost:8080 (Swagger in dev)

## Features
- **Database engines**: SQL Server and Azure SQL support the full workflow. PostgreSQL and MySQL support saved connections, database discovery, connection tests, dashboard probes and interactive SQL. Native queries require Query and Deploy permissions plus a ReadWrite profile. See [engine setup and limits](docs/workspaces.md#server-setup-and-database-discovery).
- **User workspaces and projects**: private connections, optional project sharing, personal and service credential profiles, project roles, scoped history and live logs, account settings, saved queries, and opt-in query history. Existing resources move into a restricted Legacy workspace, and existing Git Sync tasks need their background grants reviewed. Read the [upgrade and workspace guide](docs/workspaces.md) before deploying this change.
- **Reusable query assets**: typed data parameters, separately quoted identifiers, personal/project snippets, and named account comparison presets. Saved assets and query history retain definitions without entered values; see [workspaces.md](docs/workspaces.md#typed-query-parameters-and-comparison-presets).
- Grouped sidebar navigation for Workspace, Deployments, Schema & data, and Administration. Collapse it for more workspace; on smaller screens, open the navigation drawer from the menu button. Every page supports a direct `#page` link and browser back/forward navigation.
- Local Windows sessions, shared Windows authentication and opt-in [OpenID Connect](docs/android.md). See [authentication](docs/security.md).
- AES-256-GCM encryption for stored target credentials. Standalone mode protects its key with Windows DPAPI. Shared hosting reads the key from `SQLDEPLOY_ENCRYPTION_KEY`.
- Add a SQL Server connection in **Available Connections** by entering its address and authentication details. Discover databases on SQL Server, Azure SQL Database, or Azure SQL Managed Instance, select a database, or leave it blank to use the login default. Pasting a connection string is also supported. Editing with a blank replacement keeps the stored credential. Deletion retains deployment history and schema snapshots; remove dependent Git Sync tasks and finish or reject unfinished deployments first. See [server setup and discovery](docs/workspaces.md#server-setup-and-database-discovery).
- Dry runs (compile-only / transaction) + Apply + Rollback
- Apply/Rollback require approval before they run (**Approvals** tab)
- Staged rollout across environments — e.g. Dev → QA → Prod — where each stage only unblocks once the previous one succeeds (**Pipelines** tab)
- Compensating rollback if any target fails during Apply
- Live logs via SignalR, plus persisted deployment history (History tab / `GET /api/deployments`). The execution panel keeps status and controls visible above **Connections**, **Logs**, **Review & evidence**, and **Recovery** tabs. Filter connection outcomes, open a connection's logs, search by message or level, and follow the latest entries. Choose **Review & evidence → View SQL scripts** to inspect saved SQL per connection, including rollback and dry-run attempts. Script text survives migration file changes; older deployments have no saved SQL. Interrupted runs link directly to the recovery journal; switching tabs preserves review drafts.
- Upload `.sql` files or paste and edit SQL from the clipboard before deployment (**Deploy** tab). Use **Adapt for deployment** to rewrite a leading `USE` and transaction handling, then review and save the result. `GO` batch separators are supported. See the [adaptation walkthrough](docs/migrations.md#adapting-a-script-that-manages-its-own-transactions).
- **Migration Scripts** tab: create or import SQL, use **Adapt for deployment** in the New/Edit popup, group scripts by topic and version group, order by numeric step, and edit metadata individually or in bulk. Projects can copy selected scripts from your personal workspace in Migration Scripts or Deploy. Search and preview scripts, open a selection in Deploy, and delete after confirmation. Stable migration IDs preserve history; concurrent SQL and metadata changes are detected. See [docs/migrations.md](docs/migrations.md#managing-migration-scripts).
- Duplicate one or many personal connections into a project while keeping the originals. Copies retain your personal credential profiles with background use off; project management permission is required. See [docs/workspaces.md](docs/workspaces.md#sharing-and-existing-history).
- Compare two SQL Server schemas with per-object line diffs and build a reviewable source-to-destination update script (**Schema Compare** tab). Include or exclude schemas, tables (columns, keys, checks, FKs, and conventional indexes), views, stored procedures, functions, triggers, sequences, synonyms, alias types, and table types; the selected object scope is saved in the user's browser preferences. Case, whitespace, comments, and a default-schema qualifier can be ignored independently. Auto-generated constraint names (`PK__Orders__3213E83F…`), which differ in every database, can be marked as ignored from a table's diff; the choice is saved for all users and applied to later compares and update scripts. Alternatively the same diff can generate a reviewable `sp_rename` script per database that gives each pair one chosen name, so the databases genuinely match (nothing is run from the page).
- Schedule unattended schema captures and publish object-level changes to Git; setup and API details are in [docs/schema-polling.md](docs/schema-polling.md).
- In **Schema Compare**, rename all matching keys with different names using editable suggested names (`PK_Orders`, `FK_Orders_UserId`, etc.), or reorder table columns to match the other side. Choose source or destination; generate a rename script for each side with the same proposals to align both databases. Actions work for one table or the selected tables and generate reviewable scripts. Column reordering rebuilds ordinary tables transactionally while preserving data and supported dependencies; unsupported metadata requires a dedicated migration. See [API details and limitations](docs/api-reference.md#match-keys-and-column-order-schema-compare).
- **Schema Compare** scripts computed-column additions, transactional expression replacements and optional extra-computed-column removal, CHECK additions/replacements, and CHECK/FK trust or disabled-state changes. Enable **Ignore order of CHECK allowed values (OR / IN)** to compare equivalent allowed-value lists without order noise. Column-set mismatches identify the missing/extra names before reordering.
- **Schema Compare** update scripts check dependencies before they run: foreign keys that point at a dropped table are dropped first (including keys the compare never saw, swept at run time), and anything that would still make a `DROP` fail or leave an object broken (schema-bound views, constraints or computed columns using a dropped function or sequence, columns of a dropped type, a schema that is not empty) is listed above the script and written into it as `-- Blocked:` / `-- Warning:` comments. Two optional script preferences: **Block the update if data loss might occur** (the script stops before changing anything when a table it drops holds rows) and **Match source column order** (column order becomes a difference and the script rebuilds the table through a temporary copy, keeping rows, keys, indexes, triggers, extended properties and permissions). **Export** saves a JSON file with both schemas, the comparison, the script and its problems, plus what a live database's system views say, to diagnose a compare away from the databases. See [docs/api-reference.md](docs/api-reference.md#dependency-check).
- **Fleet** tab: a connection-by-migration matrix (Applied / Pending / Drifted / Orphaned, read-only), a schema **drift report** that compares every connection with a baseline snapshot, and **Verify migration**, which applies a migration and its Down script on a connection tagged `SCRATCH`/`SANDBOX`/`VERIFY` and checks the schema comes back unchanged. See [docs/fleet.md](docs/fleet.md).
- **Scheduled apply**: give an Apply or Rollback a start time (for a maintenance window). It still needs approval, starts by itself once approved and due, and can be cancelled from **Approvals**. A deployment never starts more than 30 minutes late.
- **Static checks** flag risky statements (`DROP`, `TRUNCATE`, `DELETE`/`UPDATE` without `WHERE`, `ALTER COLUMN`, a missing Down script, …) on the Deploy page and in the approval preview. Advisory only; see [docs/migrations.md](docs/migrations.md#static-checks).
- **Save as migration** in Schema Compare turns the selected changes into a `-- +migrate Up` / `-- +migrate Down` draft you can edit, save and open in Deploy.
- **Notifications** to a Teams/Slack/generic webhook and/or email when approval is needed, an Apply/Rollback finishes, Git Sync fails, or the schema changes outside SQL Deploy (**out-of-band** runs are also badged in Git Sync history). Configured on the server; see [docs/notifications.md](docs/notifications.md).
- Bulk import JSON at **Import JSON** tab
- Dark, Light, and Forest palettes in **Settings → Appearance**, with account-saved color customization.

## Dev SQL Server
A local SQL Server container runs on port 14333.
Example target:
```
Server=sqlserver,1433;Database=master;User Id=sa;Password=<your-local-sql-password>;TrustServerCertificate=True;
```

## License

[MIT](LICENSE)
