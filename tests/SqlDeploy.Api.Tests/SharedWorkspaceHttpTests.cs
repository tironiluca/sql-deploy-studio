using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SqlDeploy.Api.Models;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed partial class WorkspaceHttpTests
{
    [Theory]
    [InlineData("account", "FIXTURE\\bob")]
    [InlineData("group", "FIXTURE\\SqlDeployTeam")]
    public async Task CreatingSharedWorkspaceGrantsOnlyTheChosenAccess(string kind, string principal)
    {
        const string sid = "S-1-5-21-111-222-333-1001";
        const string bobName = "FIXTURE\\Bob";
        var directory = new MutableWindowsGroups();
        directory.Memberships[bobName] = new(StringComparer.OrdinalIgnoreCase) { sid };
        using var database = new TestAppDb(directory);
        using var folder = new TempFolder();
        await using var app = await StartApp(database, folder, TestAppDb.NewCrypto(), directory);
        HttpClient Client(string name)
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            var client = new HttpClient { BaseAddress = new Uri(address) };
            client.DefaultRequestHeaders.Add("X-Test-User", name);
            return client;
        }

        using var alice = Client("FIXTURE\\Alice");
        using var bob = Client(bobName);
        using var outsider = Client("FIXTURE\\Charlie");
        try
        {
            if (kind == "account") (await bob.GetAsync("/api/workspace/session")).EnsureSuccessStatusCode();
            var owner = await alice.GetFromJsonAsync<JsonElement>("/api/workspace/session");
            var privateWorkspace = owner.GetProperty("workspaceId").GetString();
            await using (var seed = database.CreateDbContext())
            {
                seed.Targets.Add(new Target { Name = "Private connection", WorkspaceId = privateWorkspace });
                await seed.SaveChangesAsync();
            }

            var invalid = await alice.PostAsJsonAsync("/api/workspace/projects",
                new { name = "Invalid workspace", initialAccess = new { kind = "account", principal = "FIXTURE\\missing", role = "Viewer" } });
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            await using (var check = database.CreateDbContext())
                Assert.False(await check.Projects.AnyAsync(p => p.Name == "Invalid workspace"));

            var created = await alice.PostAsJsonAsync("/api/workspace/projects",
                new { name = "Team workspace", initialAccess = new { kind, principal, role = "Viewer" } });
            created.EnsureSuccessStatusCode();
            var result = await created.Content.ReadFromJsonAsync<JsonElement>();
            var scope = result.GetProperty("workspaceId").GetString();
            var project = result.GetProperty("id").GetGuid();

            var bobSession = await bob.GetFromJsonAsync<JsonElement>("/api/workspace/session");
            var workspace = Assert.Single(bobSession.GetProperty("workspaces").EnumerateArray(),
                w => w.GetProperty("id").GetString() == scope);
            Assert.Equal("View", workspace.GetProperty("permissions").GetString());
            bob.DefaultRequestHeaders.Add("X-SqlDeploy-Workspace", scope);
            outsider.DefaultRequestHeaders.Add("X-SqlDeploy-Workspace", scope);
            alice.DefaultRequestHeaders.Add("X-SqlDeploy-Workspace", scope);
            Assert.Empty((await bob.GetFromJsonAsync<JsonElement[]>("/api/targets"))!);
            Assert.Equal(HttpStatusCode.Forbidden, (await outsider.GetAsync("/api/targets")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await bob.GetAsync("/api/workspace/members")).StatusCode);
            (await alice.GetAsync("/api/workspace/members")).EnsureSuccessStatusCode();

            await using var verify = database.CreateDbContext();
            Assert.Equal(WorkspacePermission.All, (await verify.ProjectMemberships.SingleAsync(m =>
                m.ProjectId == project && m.UserId == owner.GetProperty("userId").GetGuid())).Permissions);
            Assert.Equal(kind == "account" ? 2 : 1, await verify.ProjectMemberships.CountAsync(m => m.ProjectId == project));
            Assert.Equal(kind == "group" ? 1 : 0, await verify.ProjectGroupGrants.CountAsync(g => g.ProjectId == project));
            Assert.Equal(2, await verify.AuditEvents.CountAsync(a => a.WorkspaceId == scope));

            directory.Memberships[bobName].Clear();
            Assert.Equal(kind == "group" ? HttpStatusCode.Forbidden : HttpStatusCode.OK, (await bob.GetAsync("/api/targets")).StatusCode);
        }
        finally { await app.StopAsync(); }
    }
}
