using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authorization;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using SqlDeploy.Api.Services;

namespace SqlDeploy.Api.Authorization;

// One trusted issuer and one HTTPS origin per installation. The provider owns
// credentials and MFA. The browser only gets a short-lived protected cookie.
internal sealed class BrowserSignIn
{
    internal const string Scheme = "BrowserSession";
    internal const string Provider = "BrowserOidc";
    private const string Permission = "sqldeploy:permission";
    private readonly string origin, authority, clientId, secret, required, binding;
    private readonly string? admin, approver;

    internal static BrowserSignIn? Read(IConfiguration config) => config["Authorization:Mode"] switch
    {
        null or "Windows" => null,
        "OpenIdConnect" => new(config.GetSection("Authorization:OpenIdConnect")),
        _ => throw new InvalidOperationException("Authorization:Mode must be Windows or OpenIdConnect.")
    };

    private BrowserSignIn(IConfiguration config)
    {
        string Required(string key) => !string.IsNullOrWhiteSpace(config[key]) ? config[key]!
            : throw new InvalidOperationException($"Authorization:OpenIdConnect:{key} is required.");
        static Uri Https(string value) =>
            Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == "https"
            && uri.UserInfo == "" && uri.Query == "" && uri.Fragment == "" ? uri
            : throw new InvalidOperationException("Configure HTTPS URLs without credentials, query strings or fragments.");
        var site = Https(Required("Origin"));
        if (site.AbsolutePath != "/") throw new InvalidOperationException("Host SQL Deploy at the root of its own HTTPS origin.");
        origin = site.GetLeftPart(UriPartial.Authority);
        authority = Required("Authority");
        Https(authority);
        clientId = Required("ClientId");
        secret = Required("ClientSecret");
        required = Required("RequiredRole");
        admin = config["AdministratorRole"];
        approver = config["ApproverRole"];
        if (required == admin || required == approver)
            throw new InvalidOperationException("Use separate roles for application access and elevated permissions.");
        binding = Digest(authority, clientId, origin, required, admin, approver);
    }

    private static string Digest(params string?[] parts) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(parts)));

    internal static bool IsBrowser(ClaimsPrincipal user) => user.Identity?.AuthenticationType == Scheme;

    internal ClaimsPrincipal? Session(ClaimsPrincipal token, string issuer)
    {
        var subject = token.FindFirst("sub")?.Value;
        if (issuer != authority || string.IsNullOrWhiteSpace(subject)) return null;
        bool Has(string? role) => !string.IsNullOrWhiteSpace(role) &&
            token.Claims.Any(c => c.Type == "roles" && c.Value == role);
        if (!Has(required)) return null;

        // Whitelist claims. In particular, never accept a SID, Windows group,
        // automation identity or migration account from a browser login.
        var id = Digest(issuer, subject);
        var name = token.FindFirst("preferred_username")?.Value ?? token.FindFirst("name")?.Value;
        var display = !string.IsNullOrWhiteSpace(name) && name.Length <= 120 && !name.Any(char.IsControl)
            ? name : "Browser user";
        var user = new ClaimsIdentity(Scheme);
        user.AddClaim(new Claim(ClaimTypes.NameIdentifier, id, ClaimValueTypes.String, "oidc"));
        user.AddClaim(new Claim(ClaimTypes.Name, $"{display} · {id[..12]}"));
        user.AddClaim(new Claim("sqldeploy:binding", binding));
        if (Has(admin)) user.AddClaim(new Claim(Permission, "admin"));
        if (Has(approver)) user.AddClaim(new Claim(Permission, "approve"));
        return new(user);
    }

    internal void Register(AuthenticationBuilder authentication)
    {
        authentication.AddCookie(Scheme, options =>
        {
            options.Cookie.Name = "__Host-SqlDeploy";
            options.Cookie.Path = "/";
            options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            options.Cookie.HttpOnly = true;
            options.Cookie.SameSite = SameSiteMode.Lax;
            options.ExpireTimeSpan = TimeSpan.FromMinutes(30);
            options.SlidingExpiration = false;
            options.Events.OnValidatePrincipal = context =>
            {
                if (context.Principal?.HasClaim("sqldeploy:binding", binding) != true) context.RejectPrincipal();
                return Task.CompletedTask;
            };
            options.Events.OnRedirectToLogin = context =>
            {
                if (HttpMethods.IsGet(context.Request.Method) && context.Request.Path.Value is "/" or "/index.html")
                    context.Response.Redirect("/auth/login");
                else
                {
                    context.Response.StatusCode = 401;
                    context.Response.Headers["X-SqlDeploy-SignIn"] = "required";
                }
                return Task.CompletedTask;
            };
            options.Events.OnRedirectToAccessDenied = context =>
            {
                context.Response.StatusCode = 403;
                return Task.CompletedTask;
            };
        });
        authentication.AddOpenIdConnect(Provider, options =>
        {
            options.SignInScheme = Scheme;
            options.RemoteSignOutPath = PathString.Empty;
            options.SignedOutCallbackPath = PathString.Empty;
            options.Authority = authority;
            options.ClientId = clientId;
            options.ClientSecret = secret;
            options.ResponseType = OpenIdConnectResponseType.Code;
            options.ResponseMode = OpenIdConnectResponseMode.FormPost;
            options.UsePkce = true;
            options.RequireHttpsMetadata = true;
            options.MapInboundClaims = false;
            options.SaveTokens = false;
            options.Events.OnTokenValidated = context =>
            {
                var session = Session(context.Principal!, context.SecurityToken.Issuer);
                if (session is null) context.Fail("Application access is required.");
                else
                {
                    context.Principal = session;
                    var maximum = DateTime.UtcNow.AddMinutes(30);
                    var expires = context.SecurityToken.ValidTo;
                    context.Properties!.ExpiresUtc = expires < maximum ? expires : maximum;
                }
                return Task.CompletedTask;
            };
            options.Events.OnRemoteFailure = context =>
            {
                context.HandleResponse();
                context.Response.Redirect("/auth/login?failed=1");
                return Task.CompletedTask;
            };
        });
        authentication.Services.AddAuthorization(options =>
        {
            static AuthorizationPolicyBuilder Browser() => new AuthorizationPolicyBuilder()
                .RequireAuthenticatedUser().RequireAssertion(ctx => IsBrowser(ctx.User));
            options.AddPolicy("CanAdminister", Browser().RequireClaim(Permission, "admin").Build());
            options.AddPolicy("CanApprove", Browser().RequireClaim(Permission, "approve").Build());
            options.AddPolicy("ApplicationAccess", Browser().Build());
            options.FallbackPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser()
                .RequireAssertion(ctx => IsBrowser(ctx.User) || ctx.User.Identity?.AuthenticationType == AutomationAccess.Scheme)
                .Build();
        });
    }

    internal async Task RequireHttps(HttpContext http, RequestDelegate next)
    {
        var request = http.Request;
        if (!request.IsHttps || !string.Equals("https://" + request.Host.Value, origin, StringComparison.OrdinalIgnoreCase))
        {
            http.Response.StatusCode = 400;
            return;
        }
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers.XFrameOptions = "DENY";
        http.Response.Headers["Referrer-Policy"] = "same-origin";
        await next(http);
    }

    // Runs after the framework has handled the nonce/correlation-protected
    // OIDC callback. No cross-origin write or WebSocket uses ambient cookies.
    internal async Task BrowserRequests(HttpContext http, RequestDelegate next)
    {
        var request = http.Request;
        var safe = HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method);
        if ((!safe || http.WebSockets.IsWebSocketRequest || request.Headers.ContainsKey("Upgrade"))
            && http.User.Identity?.AuthenticationType != AutomationAccess.Scheme
            && !string.Equals(request.Headers.Origin.ToString(), origin, StringComparison.OrdinalIgnoreCase))
        {
            http.Response.StatusCode = 403;
            return;
        }

        if (request.Path == "/auth/login" && HttpMethods.IsGet(request.Method))
        {
            var message = request.Query.ContainsKey("failed")
                ? "Sign-in failed. Check your account and assigned application role."
                : "Continue with your organization’s account.";
            http.Response.ContentType = "text/html; charset=utf-8";
            await http.Response.WriteAsync($$"""
                <!doctype html><html lang="en"><meta charset="utf-8">
                <meta name="viewport" content="width=device-width, initial-scale=1">
                <title>Sign in · SQL Deploy Studio</title>
                <style>
                body{background:#121624;color:#f5f7ff;font:16px/1.5 system-ui;margin:0;display:grid;place-items:center;min-height:100dvh}
                main{max-width:24rem;padding:2rem}h1{font-size:1.6rem}p{color:#c3cee2}
                button{font:inherit;font-weight:600;background:#91caff;color:#10243a;border:none;border-radius:8px;padding:.8rem 1.6rem;width:100%}
                </style><main><h1>SQL Deploy Studio</h1><p>{{message}}</p>
                <form method="post" action="/auth/sign-in"><button>Sign in</button></form></main></html>
                """);
            return;
        }
        if (request.Path == "/auth/sign-in" && HttpMethods.IsPost(request.Method))
        {
            await http.ChallengeAsync(Provider, new AuthenticationProperties { RedirectUri = "/" });
            return;
        }
        if (request.Path == "/auth/sign-out" && HttpMethods.IsPost(request.Method))
        {
            await http.SignOutAsync(Scheme);
            http.Response.Redirect("/auth/login");
            return;
        }
        await next(http);
    }
}
