# Hosting on IIS (Windows)

This covers running SQL Deploy directly on a Windows Server under IIS, as
an alternative to the Docker Compose setup in [deployment.md](deployment.md).

Unlike Docker Compose (separate `api`/`web`/nginx containers), the IIS
deployment is **one site, one app pool**: the web frontend's production
build (`web/dist`) is copied into the API's `wwwroot/` before publishing,
and the API serves both itself and the static UI from the same origin
(`app.UseStaticFiles()` in `Program.cs`) — no second site, no URL Rewrite
proxy config to get right on a server this can't be tested against. Same
origin also means no CORS configuration is needed, same as the Docker
topology's same-origin nginx proxy.

No code differs between Docker and IIS hosting — `Microsoft.AspNetCore
.Authentication.Negotiate` and `AddNegotiate()` in `Program.cs` work
identically under Kestrel (Docker) and IIS (this is Microsoft's own
documented behavior, not something specific to this app). What differs is
server configuration.

## Prerequisites (on the Windows Server)

1. **ASP.NET Core 10.0 Hosting Bundle** installed (includes the ASP.NET Core
   Module v2 — ANCM — and the shared runtime for a framework-dependent
   deploy). Download from the .NET download page; a server reboot or IIS
   restart (`net stop was /y && net start w3svc`) is required after
   installing it for the first time.
2. **IIS role service: Windows Authentication** enabled (Server Manager →
   Add Roles and Features → Web Server (IIS) → Web Server → Security →
   Windows Authentication). Without this role service, `windowsAuthentication
   enabled="true"` in `web.config` (below) has no effect and IIS falls back
   to whatever else is configured (typically Anonymous).
3. **Git for Windows** installed for all users, if Git Sync (scheduled schema
   polling, see [schema-polling.md](schema-polling.md)) is used. The API shells
   out to `git`, so it must be on the *system* PATH (the installer's "Git from
   the command line and also from 3rd-party software" option), not just a
   per-user install. A process only reads PATH when it starts, so restart the
   app pool (or IIS) after installing; alternatively set
   `SchemaPolling__GitExecutable` to the full path of `git.exe` as a machine
   environment variable, which survives deploys that overwrite
   `appsettings.json`. Without Git every Git Sync run stays `Pending` and
   retries hourly with the error "Git executable 'git' was not found on the API
   host"; the captured schema is kept and publishes once Git is available.

## Publishing

Build the web UI and copy its
output into `api/wwwroot` **before** publishing, so the SDK's normal
static-web-assets handling bundles it into the publish output automatically:

```bash
cd web && npm ci && npm run build && cd ..
mkdir -p api/wwwroot && cp -r web/dist/* api/wwwroot/
dotnet publish api/SqlDeploy.Api.csproj -c Release -o <output> --no-self-contained -p:UseAppHost=false
```

Copy the publish output to the IIS site's physical path using your deployment process.

## `web.config`

`api/web.config` is checked in and already contains what's needed:

```xml
<system.webServer>
  <handlers>
    <remove name="WebDAV" />
    <add name="aspNetCore" path="*" verb="*" modules="AspNetCoreModuleV2" resourceType="Unspecified" />
  </handlers>
  <aspNetCore processPath="dotnet" arguments=".\SqlDeploy.Api.dll" stdoutLogEnabled="false" stdoutLogFile=".\logs\stdout" hostingModel="inprocess" />
  <security>
    <authentication>
      <anonymousAuthentication enabled="false" />
      <windowsAuthentication enabled="true" />
    </authentication>
  </security>
</system.webServer>
```

`<remove name="WebDAV" />` drops IIS's WebDAV handler. If the WebDAV
Publishing role service is installed, it answers every `PUT` and `DELETE` with
`405 Method Not Allowed` before ASP.NET Core sees the request — which shows up
as "Method Not Allowed" when saving a Git Sync task edit or deleting a
task/snapshot. Removing the handler is harmless when WebDAV isn't installed,
but on its own it is **not enough**: the `WebDAVModule` must go too.

Do **not** add `<modules><remove name="WebDAVModule" /></modules>` to this
`web.config` on a server whose `system.webServer/modules` section is locked
(`overrideModeDefault="Deny"`): IIS rejects the file with
`HTTP Error 500.19 ... This configuration section cannot be used at this path`
and the whole site stops serving. Remove the module for this one site from
the server config instead, in an elevated prompt on the server:

```powershell
& "$env:windir\system32\inetsrv\appcmd.exe" set config "SqlDeploy" -section:system.webServer/modules /-"[name='WebDAVModule']" /commit:apphost
```

You can also uninstall the *WebDAV Publishing* role service if no other site uses it.

Besides that, this is `dotnet publish`'s normal generated `web.config` (ANCM
handler + in-process hosting) plus the `<security><authentication>` block that
enables IIS's native Windows Authentication and disables Anonymous —
verified by actually running `dotnet publish` and confirming the SDK
preserves this content rather than overwriting it (the SDK only adds the
`<handlers>`/`<aspNetCore>` section if a `web.config` doesn't already
provide one; ours does, so nothing is lost or duplicated).

If you'd rather manage this via IIS Manager on the server instead of
committing it (e.g. because a later deploy shouldn't be able to
accidentally flip these settings back), see the "IIS/IIS Express" section
of [Microsoft's Windows Authentication docs](https://learn.microsoft.com/aspnet/core/security/authentication/windowsauth)
— same effect, done by hand in the Authentication panel of IIS Manager
instead of in source.

## App pool and site setup

- Application Pool: **.NET CLR version = "No Managed Code"** (ASP.NET Core
  doesn't run under the classic CLR pipeline). Enable **Start Mode:
  AlwaysRunning** if you want the app warm rather than cold-starting on
  the first request.
- App pool identity: `ApplicationPoolIdentity` works for NTLM (the same
  mechanism verified working in the Docker/Linux setup — no domain-join
  needed for NTLM). For Kerberos SSO specifically (no NTLM fallback),
  use a domain account or gMSA as the app pool identity and register an
  HTTP SPN for the site's hostname against that account
  (`setspn -S HTTP/sqldeploy.yourdomain.com <account>`).
- Grant the app pool identity **Modify** permission on the site's `data/`,
  `logs/`, `Migrations/`, `WorkspaceMigrations/`, and `ManagedBackups/` folders (create them under the site's
  physical path if they don't already exist) — the API creates/writes to
  these folders at runtime (SQLite bookkeeping DB, Serilog rolling file logs,
  legacy and personal/project SQL files, and encrypted application backup
  archives respectively). Legacy removal
  uses the app pool identity for file access.
  Modify must include delete permission on the files. Removal clears their
  read-only attribute after verifying imported copies and keeps the empty
  `Migrations/` directory with its existing ACLs. File access or sharing
  failures identify the affected file in the UI and log the full exception.

## Configuration

- **`SQLDEPLOY_ENCRYPTION_KEY` must be set as a real environment variable
  the app pool's worker process inherits** — not committed to
  `web.config` or `appsettings.json`. Simplest: set it as a machine-level
  environment variable on the server (`setx SQLDEPLOY_ENCRYPTION_KEY
  "<base64>" /M` in an elevated prompt, then recycle the app pool so the
  new `w3wp.exe` picks it up) or via the app pool's own environment
  variables if your IIS version's Configuration Editor exposes
  `system.applicationHost/applicationPools` env var support. The app
  **refuses to start** if this is missing or the wrong length — see
  [security.md](security.md) — so a misconfiguration here is loud, not
  silent.
- `ConnectionStrings:AppDb` (`data/app.db`) and the Serilog file sink's
  path (`logs/api-.log`) in `appsettings.json` are both relative to the
  site's physical path (the process's content root), the same as under
  Docker — no path changes needed between the two hosting models.
- Encrypted application backups are written to `ManagedBackups/` by default. Set
  `Backups:Directory` (absolute, or relative to the site's physical path) to keep
  them elsewhere, preferably on a different volume from `data/`, with Modify access
  for the app pool identity only. Offline restore and recovery-hold release are
  run from an elevated prompt on the server as
  `dotnet SqlDeploy.Api.dll maintenance ...`, with the app pool stopped; see
  [backup-retention.md](backup-retention.md).

## Deploying a new build

Back up the application database, runtime migrations, and the encryption key before deployment.
Stop the application pool, copy the new publish output into the site directory, and start the pool again.
Preserve existing application configuration and the runtime directories listed in the app pool setup.
