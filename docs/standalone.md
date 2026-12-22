# Standalone SQL Deploy Studio

## Run on Windows x64

1. Extract the entire `SqlDeployStudio-win-x64.zip` archive.
2. Double-click `SqlDeploy.Api.exe`. The app opens in your default browser. If the browser does not open, copy the private session link from the console window.
3. Add a SQL Server, PostgreSQL or MySQL target in **Available Connections**. Select the engine and enter the connection details. For SQL Server, use **SQL login** and enter a username and password if you do not want Windows Integrated Authentication. See the [compatibility matrix](multi-engine.md).

The package includes the .NET runtime and the built frontend. One process serves both the UI and the API on `127.0.0.1:5175`. Keep the console window open while you work. Press Ctrl+C to stop the server. Scheduled work runs while the server is running.

Use the private session link to open a new tab. Reloading a tab preserves its session. Restarting the process issues a fresh link. Treat the link as a credential.

If port 5175 is already in use, run the executable from PowerShell with another local port.

```powershell
.\SqlDeploy.Api.exe --Standalone:Port=5185
```

Set `--Standalone:OpenBrowser=false` to print the session link without opening the browser automatically.

## Workspaces and data

- The local account has application administrator and approver access. Use a project workspace for Apply or Rollback. A project administrator can request and approve a deployment, subject to the project's environment policies.
- The target database engine still checks the credentials and permissions for each connection. Install Git if you use features that clone repositories through the Git CLI.
- SQLite metadata, scripts, logs, backups and the Windows user-protected credential key live under `%LOCALAPPDATA%\SqlDeployStudio`. Extract new builds into any folder and start them as the same Windows account to keep your data.
- For a portable copy of metadata, scripts, and credentials, create a managed application backup in **Settings** and keep its recovery passphrase separately. Shared IIS installations use their own configuration and data.

## Build the ZIP

Install the latest serviced .NET 10 SDK, Node.js 22 or later, and PowerShell 7.4 or later. Run from the repository root.

```powershell
pwsh -File .\scripts\publish-standalone.ps1
```

The script writes `artifacts\SqlDeployStudio-win-x64.zip`. Use `-OutputPath` to choose another ZIP path.

On a fresh Windows profile with SQL Server LocalDB, check the ZIP with:

```powershell
pwsh -File .\scripts\test-standalone.ps1 -Archive .\artifacts\SqlDeployStudio-win-x64.zip
```

The check discovers, saves and tests a connection, restarts the app and tests it
again. It does the same for PostgreSQL and MySQL when they are installed: it starts
its own servers with random passwords and encrypted connections, and does not touch
an installed service. `-RequireAllEngines` fails when one is missing. The smoke
workflow passed with PostgreSQL 17.12 and MySQL 8.4.13 on Windows Server 2025, in
December 2026.

Rebuild and redistribute the ZIP to ship a new .NET runtime patch. Updating .NET on the destination PC does not update the runtime bundled in the ZIP.


## CI artifacts and release drafts

The [Windows standalone smoke workflow](https://github.com/tironiluca/sql-deploy-studio/actions/workflows/standalone-smoke.yml)
uploads a verified ZIP and SHA-256 checksum after its isolated LocalDB smoke
test passes. Build artifacts expire after 14 days; published release assets
remain available from the release page.

Maintainers request a new draft by reviewing a change to
`.github/release-draft.json` with a fresh version and matching
`docs/releases/<version>.md` notes. Only a push to main changing that manifest
can draft a release. The workflow builds and smoke-tests the exact commit,
verifies the archive digest and attaches both files to an unpublished release.
It refuses to overwrite an existing release or tag. Review the draft, assets,
security notes and all CI results before publishing it. Draft releases are
not public downloads yet.
