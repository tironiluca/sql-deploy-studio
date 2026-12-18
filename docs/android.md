# Use SQL Deploy Studio from Android

Open the hosted HTTPS site in Chrome on Android and choose **Sign in**. Connect
to your organization's network or VPN first. Once signed in, you can use the
browser menu to add a shortcut to your home screen. Stay online while working.
The API and database drivers run on the server. There is no APK to install.

This setup uses the shared build with OpenID Connect. Keep the Windows
[standalone package](standalone.md) on its loopback address. Its private
launch link and credentials belong to the local Windows session.

## Set up a private host

1. Choose one dedicated HTTPS origin, for example `https://studio.example.com`.
   Use a certificate trusted by the phone, restrict network access to authorized
   devices and limit which database servers the service can reach. Run the
   service under a dedicated account with minimal database privileges.
2. Register a confidential web application with a single OpenID Connect issuer.
   Set the exact redirect URI to `https://studio.example.com/signin-oidc`.
   Enable authorization code with PKCE (S256), form POST responses and the
   `openid` and `profile` scopes. Configure MFA at the provider. The signed ID
   token must include a stable `sub` and a `roles` claim containing your assigned
   application roles. Match the issuer (`iss`) exactly, including any trailing slash.
3. Build from the repository root with Node.js, npm and the .NET 10 SDK.
   Use an empty output directory outside the source tree.

```bash
npm ci --prefix web
npm run build --prefix web
dotnet publish api/SqlDeploy.Api.csproj -c Release -o ../studio-host
mkdir -p ../studio-host/wwwroot
cp -R web/dist/. ../studio-host/wwwroot/
cd ../studio-host
```

4. Configure the service environment. The example uses Kestrel directly on a
   private interface. Replace the sample address, URLs, paths and role names.
   The browser, UI, API and SignalR hub must all use the same origin at the
   site root. The Windows IIS settings and split Docker Compose frontend are
   separate hosting configurations.

```ini
ASPNETCORE_URLS=https://10.0.0.20:443
Kestrel__Certificates__Default__Path=/etc/studio/tls.pfx
ConnectionStrings__AppDb=Data Source=/var/lib/studio/app.db
Authorization__Mode=OpenIdConnect
Authorization__OpenIdConnect__Origin=https://studio.example.com
Authorization__OpenIdConnect__Authority=https://login.example.com/tenant
Authorization__OpenIdConnect__ClientId=studio
Authorization__OpenIdConnect__RequiredRole=Studio.Access
Authorization__OpenIdConnect__AdministratorRole=Studio.Admin
Authorization__OpenIdConnect__ApproverRole=Studio.Approve
```

5. Inject the following values using your service's secret store. Keep them out
   of source control, the web build and shell history.

   - `Authorization__OpenIdConnect__ClientSecret` holds the provider client secret.
   - `Kestrel__Certificates__Default__Password` unlocks the PFX.
   - `SQLDEPLOY_ENCRYPTION_KEY` holds a base64-encoded random 32-byte key.
     Follow the [key and backup guidance](security.md#connection-string-encryption).
     Keep the same key across restarts and upgrades.

6. Start `dotnet SqlDeploy.Api.dll` with the publish folder as its working
   directory. Grant the service account access to its certificate, database,
   logs and private data protection keys. Keep persistent data outside
   `wwwroot`. Use a separate metadata database for a new installation.
   Switching modes does not migrate Windows accounts, grants or personal data.

## Access and sessions

- All users need the exact required role. The optional administrator and
  approver roles grant separate permissions. Omitting either leaves that
  elevated permission unassigned. Project and environment rules still apply.
  Keep administrator access tightly scoped, including access to legacy data.
- Browser accounts are keyed by issuer and subject. To share a project, ask
  the colleague to sign in and copy their **SQL Deploy user ID** from
  **Settings → Projects and sharing**. In the project, enter that ID under
  **Project members**, select a role and save. Windows group rules and
  Windows legacy migration accounts are unavailable in this mode.
- Sign-in issues an HTTPS-only, HttpOnly cookie for at most 30 minutes or the
  remaining ID token lifetime, whichever is shorter. Role changes take effect
  on the next sign-in. Save drafts before leaving. **Sign out** in the
  navigation menu ends the local app session. The provider may still have
  an active sign-in on the device.
- Browser writes and WebSocket connections require a matching Origin.
  The OIDC callback uses the framework's state and correlation checks.
  Scoped automation clients continue to use bearer credentials.

## Check the setup

1. Open the site in a private tab. Confirm that a user lacking the access role
   cannot open the workspace. Sign in with an authorized account.
2. Open **Query** and tap **Change connections**. Choose a test connection
   and tap **Done**. Run `SELECT 1` and check its result. On a touch device,
   selecting text changes the action to **Run selection**. **More tools**
   exposes Find, formatting, word wrap and saved SQL. Desktop Monaco
   completions are unavailable in the touch editor.
3. PostgreSQL and MySQL run native SQL that can commit changes. They require
   Query and Deploy permissions and a ReadWrite profile. Choose one engine
   at a time. See the [API reference](api-reference.md) for engine limits.
4. Sign out and reopen the site. Verify the sign-in page appears and
   `GET /api/workspace/session` returns 401 without a session.
