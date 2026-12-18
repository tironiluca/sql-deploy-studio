using System.Net;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using SqlDeploy.Api.Authorization;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class StandaloneAccessTests
{
    [Theory]
    [InlineData("127.0.0.1", "127.0.0.1:5175", "http://127.0.0.1:5175", "same-origin", true)]
    [InlineData("127.0.0.1", "127.0.0.1:5175", null, "none", true)]
    [InlineData("192.0.2.1", "127.0.0.1:5175", null, null, false)]
    [InlineData("127.0.0.1", "example.test:5175", null, null, false)]
    [InlineData("127.0.0.1", "127.0.0.1:5175", "http://127.0.0.1:5185", null, false)]
    [InlineData("127.0.0.1", "127.0.0.1:5175", null, "same-site", false)]
    [InlineData("127.0.0.1", "127.0.0.1:5175", null, "cross-site", false)]
    public async Task OnlyAcceptsRequestsToTheLocalOrigin(string remote, string host, string? origin, string? site, bool expected)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(remote);
        context.Connection.LocalPort = 5175;
        context.Request.Host = HostString.FromUriComponent(host);
        context.Request.Headers.Origin = origin;
        context.Request.Headers["Sec-Fetch-Site"] = site;

        var reached = false;
        await StandaloneHost.RequireLocalRequest(context, _ =>
        {
            reached = true;
            return Task.CompletedTask;
        });
        Assert.Equal(expected, reached);
        Assert.Equal(expected ? 200 : 403, context.Response.StatusCode);
    }

    [Fact]
    public async Task OnlyTheCurrentProcessTokenAuthenticatesAsTheLocalOwner()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<StandaloneSession>();
        services.AddAuthentication(StandaloneSession.Scheme)
            .AddScheme<AuthenticationSchemeOptions, StandaloneAuthenticationHandler>(StandaloneSession.Scheme, _ => { });
        using var provider = services.BuildServiceProvider();
        var current = provider.GetRequiredService<StandaloneSession>();

        Assert.False((await AuthenticateAsync(null)).Succeeded);
        Assert.False((await AuthenticateAsync(new StandaloneSession().Token)).Succeeded);
        var principal = (await AuthenticateAsync(current.Token)).Principal!;
        Assert.True(StandaloneSession.IsOwner(principal));
        Assert.Equal("sql-deploy-local:owner", WorkspaceAccess.IdentityKey(principal));

        async Task<AuthenticateResult> AuthenticateAsync(string? token)
        {
            using var scope = provider.CreateScope();
            var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
            context.Request.Headers[StandaloneSession.Header] = token;
            return await context.AuthenticateAsync();
        }
    }
}
