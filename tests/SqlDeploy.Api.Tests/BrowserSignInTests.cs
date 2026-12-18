using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using SqlDeploy.Api.Authorization;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class BrowserSignInTests
{
    private const string Origin = "https://studio.example";
    private const string Issuer = "https://login.example/tenant";
    private static IConfiguration Settings(string role = "access", string origin = Origin) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Authorization:Mode"] = "OpenIdConnect",
            ["Authorization:OpenIdConnect:Origin"] = origin,
            ["Authorization:OpenIdConnect:Authority"] = Issuer,
            ["Authorization:OpenIdConnect:ClientId"] = "studio",
            ["Authorization:OpenIdConnect:ClientSecret"] = "fixture-only",
            ["Authorization:OpenIdConnect:RequiredRole"] = role,
            ["Authorization:OpenIdConnect:AdministratorRole"] = "admin",
            ["Authorization:OpenIdConnect:ApproverRole"] = "approve"
        }).Build();

    [Fact]
    public void DefaultsToWindowsAndRejectsIncompleteOrUnsafeConfiguration()
    {
        Assert.Null(BrowserSignIn.Read(new ConfigurationBuilder().Build()));
        Assert.Throws<InvalidOperationException>(() => BrowserSignIn.Read(Settings("")));
        Assert.Throws<InvalidOperationException>(() => BrowserSignIn.Read(Settings("admin")));
        Assert.Throws<InvalidOperationException>(() => BrowserSignIn.Read(Settings(origin:"http://studio.example")));
        Assert.Throws<InvalidOperationException>(() => BrowserSignIn.Read(Settings(origin:Origin + "/subpath")));
    }

    [Fact]
    public void OnlyTheConfiguredIssuerAndRoleCanCreateAnIsolatedIdentity()
    {
        var browser = BrowserSignIn.Read(Settings())!;
        ClaimsPrincipal Token(string subject, string role) => new(new ClaimsIdentity(new Claim[] {
            new("sub", subject), new("roles", role), new("preferred_username", "Test User"),
            new(ClaimTypes.PrimarySid, "S-1-5-123"), new(ClaimTypes.Role, "admin")
        }));
        Assert.Null(browser.Session(Token("one", "access"), "https://other.example"));
        Assert.Null(browser.Session(Token("one", "admin"), Issuer));
        Assert.Null(browser.Session(Token("", "access"), Issuer));
        var session = browser.Session(Token("one","access"), Issuer)!;
        Assert.False(WindowsGroupHandler.IsMember(session, "admin"));
        Assert.False(session.IsInRole("admin"));
        Assert.StartsWith("oidc:", WorkspaceAccess.IdentityKey(session));
        Assert.NotEqual(WorkspaceAccess.IdentityKey(session), WorkspaceAccess.IdentityKey(browser.Session(Token("two","access"), Issuer)!));
    }

    [Theory]
    [InlineData("access", HttpStatusCode.OK, HttpStatusCode.Forbidden)]
    [InlineData("approve", HttpStatusCode.OK, HttpStatusCode.OK)]
    [InlineData("admin", HttpStatusCode.OK, HttpStatusCode.Forbidden)]
    [InlineData("unassigned", HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized)]
    public async Task BrowserFlowUsesCodePkceAndOriginCheckedCookieSession(string role, HttpStatusCode access, HttpStatusCode approval)
    {
        using var key = RSA.Create(2048);
        var signing = new RsaSecurityKey(key) { KeyId = "fixture" };
        var browser = BrowserSignIn.Read(Settings())!;
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        browser.Register(builder.Services.AddAuthentication("Application")
            .AddPolicyScheme("Application", "Interactive", options => options.ForwardDefault = BrowserSignIn.Scheme));
        var backchannel = new TokenEndpoint(signing, role);
        builder.Services.Configure<OpenIdConnectOptions>(BrowserSignIn.Provider, options =>
        {
            options.Configuration = new OpenIdConnectConfiguration
            {
                Issuer = Issuer, AuthorizationEndpoint = Issuer + "/authorize", TokenEndpoint = Issuer + "/token",
                SigningKeys = { signing }
            };
            options.BackchannelHttpHandler = backchannel;
        });
        await using var app = builder.Build();
        app.Use(browser.RequireHttps);
        app.UseRouting();
        app.UseAuthentication();
        app.Use(browser.BrowserRequests);
        app.UseAuthorization();
        app.MapGet("/", () => "app");
        app.MapGet("/api/session", (HttpContext http) => WorkspaceAccess.IdentityKey(http.User));
        app.MapPost("/api/action", () => "saved");
        app.MapGet("/api/approve", () => "yes").RequireAuthorization("CanApprove");
        app.MapGet("/api/admin", () => "yes").RequireAuthorization("CanAdminister");
        await app.StartAsync();
        using var client = app.GetTestClient();
        client.BaseAddress = new Uri(Origin);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("http://studio.example/")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("https://other.example/")).StatusCode);
        Assert.Equal("/auth/login", (await client.GetAsync("/")).Headers.Location?.OriginalString);
        var anonymous = await client.GetAsync("/api/session");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.Equal("required", anonymous.Headers.GetValues("X-SqlDeploy-SignIn").Single());
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync("/auth/sign-in", null)).StatusCode);
        client.DefaultRequestHeaders.Add("Origin", Origin);
        var challenge = await client.PostAsync("/auth/sign-in", null);
        var redirect = challenge.Headers.Location!;
        Assert.StartsWith(Issuer + "/authorize?", redirect.AbsoluteUri);
        var query = QueryHelpers.ParseQuery(redirect.Query);
        Assert.Equal("code", query["response_type"].ToString());
        Assert.Equal("S256", query["code_challenge_method"].ToString());
        Assert.Equal(Origin + "/signin-oidc", query["redirect_uri"].ToString());
        backchannel.Nonce = query["nonce"].ToString();
        backchannel.Challenge = query["code_challenge"].ToString();
        client.DefaultRequestHeaders.Add("Cookie", string.Join("; ", challenge.Headers.GetValues("Set-Cookie").Select(c => c.Split(';')[0])));
        client.DefaultRequestHeaders.Remove("Origin");
        client.DefaultRequestHeaders.Add("Origin", "https://login.example");
        var callback = await client.PostAsync("/signin-oidc", new FormUrlEncodedContent(new Dictionary<string,string> {
            ["code"] = "fixture-code", ["state"] = query["state"].ToString()
        }));
        Assert.True(backchannel.Verified);
        client.DefaultRequestHeaders.Remove("Cookie");
        if (role != "unassigned")
        {
            Assert.Equal("/", callback.Headers.Location?.OriginalString);
            var cookie = Assert.Single(callback.Headers.GetValues("Set-Cookie"), c => c.StartsWith("__Host-SqlDeploy="));
            Assert.Contains("secure", cookie.ToLowerInvariant());
            Assert.Contains("httponly", cookie.ToLowerInvariant());
            Assert.DoesNotContain("fixture-token", cookie);
            client.DefaultRequestHeaders.Add("Cookie", cookie.Split(';')[0]);
        }
        else Assert.Equal("/auth/login?failed=1", callback.Headers.Location?.OriginalString);
        Assert.Equal(access, (await client.GetAsync("/api/session")).StatusCode);
        Assert.Equal(approval, (await client.GetAsync("/api/approve")).StatusCode);
        Assert.Equal(role == "admin" ? HttpStatusCode.OK : role == "unassigned" ? HttpStatusCode.Unauthorized : HttpStatusCode.Forbidden,
            (await client.GetAsync("/api/admin")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync("/api/action", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync("/auth/sign-out", null)).StatusCode);
        using var upgrade = new HttpRequestMessage(HttpMethod.Get, "/api/session");
        upgrade.Headers.Add("Upgrade", "websocket");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(upgrade)).StatusCode);
        Assert.False((await client.GetAsync("/signout-oidc")).Headers.Contains("Set-Cookie"));
        client.DefaultRequestHeaders.Remove("Origin");
        client.DefaultRequestHeaders.Add("Origin", Origin);
        Assert.Equal(access, (await client.PostAsync("/api/action", null)).StatusCode);
        var logout = await client.PostAsync("/auth/sign-out", null);
        Assert.Equal("/auth/login", logout.Headers.Location?.OriginalString);
        Assert.Contains(logout.Headers.GetValues("Set-Cookie"), c => c.StartsWith("__Host-SqlDeploy=;"));
    }

    private sealed class TokenEndpoint(SecurityKey key, string role) : HttpMessageHandler
    {
        public string Nonce = "", Challenge = "";
        public bool Verified;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var form = QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(ct));
            var verifier = form["code_verifier"].ToString();
            Verified = request.RequestUri!.AbsoluteUri == Issuer + "/token" && form["code"] == "fixture-code"
                && verifier.Length > 0 && Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))) == Challenge;
            var claims = new List<Claim> { new("sub","fixture-user"), new("nonce", Nonce), new("roles", role) };
            if (role is "admin" or "approve") claims.Add(new("roles","access"));
            var token = new JwtSecurityToken(Issuer, "studio", claims, DateTime.UtcNow.AddSeconds(-5), DateTime.UtcNow.AddMinutes(10),
                new SigningCredentials(key, SecurityAlgorithms.RsaSha256));
            token.Payload["iat"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new {
                id_token = new JwtSecurityTokenHandler().WriteToken(token), access_token = "fixture-token", token_type = "Bearer"
            }) };
        }
    }
}
