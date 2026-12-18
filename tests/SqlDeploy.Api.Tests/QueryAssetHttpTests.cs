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
    [Fact]
    public async Task QueryAssetsKeepDefinitionsAndEnforceWorkspaceRolesRevisionsAndRevocation()
    {
        using var database = new TestAppDb(); using var folder = new TempFolder();
        await using var app = await StartApp(database, folder, TestAppDb.NewCrypto());
        try {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var alice = new HttpClient { BaseAddress=new(address) }; alice.DefaultRequestHeaders.Add("X-Test-User","Alice");
            using var bob = new HttpClient { BaseAddress=new(address) }; bob.DefaultRequestHeaders.Add("X-Test-User","Bob");
            var bobId = (await bob.GetFromJsonAsync<JsonElement>("/api/workspace/session")).GetProperty("userId").GetGuid();
            var body = new {name="Filter",sql="WHERE Id = @id",kind="Snippet",parameters=new[] {new ReleaseParameter("id","Int")},values=new {id="never-save-this"}};
            var personalResponse = await alice.PutAsJsonAsync("/api/account/queries",body);personalResponse.EnsureSuccessStatusCode();
            var personal = (await personalResponse.Content.ReadFromJsonAsync<SavedQuery>())!;
            Assert.Equal("Snippet",personal.Kind);Assert.Single(personal.Parameters);
            Assert.Empty((await bob.GetFromJsonAsync<SavedQuery[]>("/api/account/queries"))!);
            Assert.Equal(HttpStatusCode.NotFound,(await bob.DeleteAsync($"/api/account/queries/{personal.Id}?revision={personal.Revision}")).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest,(await alice.PutAsJsonAsync("/api/account/queries",new {name="Bad",sql="SELECT {{missing}}"})).StatusCode);
            var projectResponse = await alice.PostAsJsonAsync("/api/workspace/projects",new {name="Team"});projectResponse.EnsureSuccessStatusCode();
            var scope = (await projectResponse.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("workspaceId").GetString()!;
            alice.DefaultRequestHeaders.Add("X-SqlDeploy-Workspace",scope);
            (await alice.PutAsJsonAsync("/api/workspace/members",new {userName="Bob",role="Viewer"})).EnsureSuccessStatusCode();
            var sharedResponse = await alice.PutAsJsonAsync("/api/account/queries",body);sharedResponse.EnsureSuccessStatusCode();
            var shared = (await sharedResponse.Content.ReadFromJsonAsync<SavedQuery>())!;
            bob.DefaultRequestHeaders.Add("X-SqlDeploy-Workspace",scope);
            Assert.Equal(shared.Id,Assert.Single((await bob.GetFromJsonAsync<SavedQuery[]>("/api/account/queries"))!).Id);
            Assert.Equal(HttpStatusCode.Forbidden,(await bob.PutAsJsonAsync("/api/account/queries",body)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden,(await bob.DeleteAsync($"/api/account/queries/{shared.Id}?revision={shared.Revision}")).StatusCode);
            (await alice.PutAsJsonAsync("/api/workspace/members",new {userName="Bob",role="QueryUser"})).EnsureSuccessStatusCode();
            var update = new {id=shared.Id,name="Updated",sql="WHERE Id = @id",kind="Snippet",parameters=shared.Parameters,revision=shared.Revision};
            (await bob.PutAsJsonAsync("/api/account/queries",update)).EnsureSuccessStatusCode();
            Assert.Equal(HttpStatusCode.Conflict,(await alice.PutAsJsonAsync("/api/account/queries",update)).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict,(await alice.DeleteAsync($"/api/account/queries/{shared.Id}?revision={shared.Revision}")).StatusCode);
            (await RemoveReviewedMemberAsync(alice,bobId)).EnsureSuccessStatusCode();
            Assert.Equal(HttpStatusCode.Forbidden,(await bob.GetAsync("/api/account/queries")).StatusCode);
            await using var check = database.CreateDbContext();
            Assert.DoesNotContain("never-save-this",JsonSerializer.Serialize(await check.SavedQueries.ToListAsync()));
            Assert.DoesNotContain("never-save-this",JsonSerializer.Serialize(await check.AuditEvents.ToListAsync()));
        } finally { await app.StopAsync(); }
    }
}
