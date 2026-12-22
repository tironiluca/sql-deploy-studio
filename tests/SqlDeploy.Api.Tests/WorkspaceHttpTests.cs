using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SqlDeploy.Api.Authorization;
using SqlDeploy.Api.Controllers;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed partial class WorkspaceHttpTests
{
    [Fact]
    public async Task BrowserProjectsRequireExistingBrowserUserIdsAndRejectWindowsGroupRules()
    {
        var directory = new DisabledGroupDirectory();
        using var database = new TestAppDb(directory);
        using var folder = new TempFolder();
        await using var app = await StartApp(database, folder, TestAppDb.NewCrypto(), directory);
        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            HttpClient Client(string name, bool browser)
            {
                var client = new HttpClient { BaseAddress = new Uri(address) };
                client.DefaultRequestHeaders.Add("X-Test-User", name);
                if (browser) client.DefaultRequestHeaders.Add("X-Test-Browser", "true");
                return client;
            }
            using var owner = Client("Owner", true);
            using var member = Client("Member", true);
            using var windows = Client("Member", false);
            var browserSession = await member.GetFromJsonAsync<JsonElement>("/api/workspace/session");
            var windowsSession = await windows.GetFromJsonAsync<JsonElement>("/api/workspace/session");
            Assert.True(browserSession.GetProperty("browserSession").GetBoolean());
            Assert.False(browserSession.GetProperty("directorySharingAvailable").GetBoolean());
            var created = await owner.PostAsJsonAsync("/api/workspace/projects", new { name = "Shared" });
            created.EnsureSuccessStatusCode();
            var scope = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("workspaceId").GetString()!;
            foreach (var client in new[] { owner, member, windows }) client.DefaultRequestHeaders.Add("X-SqlDeploy-Workspace", scope);
            Task<HttpResponseMessage> Grant(string userName) =>
                owner.PutAsJsonAsync("/api/workspace/members", new { userName, role = "Viewer" });
            Assert.Equal(HttpStatusCode.BadRequest, (await Grant("Member")).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await Grant(windowsSession.GetProperty("userId").GetString()!)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await member.GetAsync("/api/targets")).StatusCode);
            (await Grant(browserSession.GetProperty("userId").GetString()!)).EnsureSuccessStatusCode();
            (await member.GetAsync("/api/targets")).EnsureSuccessStatusCode();
            Assert.Equal(HttpStatusCode.Forbidden, (await windows.GetAsync("/api/targets")).StatusCode);
            var rules = new PolicyRules(ApproverGroups: ["WindowsGroup"]);
            Assert.Equal(HttpStatusCode.BadRequest, (await owner.PutAsJsonAsync("/api/environment-policies", new { environment = "prod", rules })).StatusCode);
        }
        finally { await app.StopAsync(); }
    }

    [Fact]
    public async Task WindowsGroupProjectsAndEnvironmentActionsAreRecheckedOnRealHttpRequests()
    {
        const string roleSid="S-1-5-21-111-222-333-1001",environmentSid="S-1-5-21-111-222-333-1002";
        var directory=new MutableWindowsGroups();directory.Memberships["Bob"]=new(StringComparer.OrdinalIgnoreCase){roleSid,environmentSid};
        using var database=new TestAppDb(directory);using var folder=new TempFolder();await using var app=await StartApp(database,folder,TestAppDb.NewCrypto(),directory);
        try {
            var address=app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var alice=new HttpClient {BaseAddress=new Uri(address)};alice.DefaultRequestHeaders.Add("X-Test-User","Alice");using var bob=new HttpClient {BaseAddress=new Uri(address)};bob.DefaultRequestHeaders.Add("X-Test-User","Bob");
            await bob.GetAsync("/api/workspace/session");var aliceSession=await alice.GetFromJsonAsync<JsonElement>("/api/workspace/session");var aliceId=aliceSession.GetProperty("userId").GetGuid();
            var response=await alice.PostAsJsonAsync("/api/workspace/projects",new {name="Group project"});response.EnsureSuccessStatusCode();var project=await response.Content.ReadFromJsonAsync<JsonElement>();var scope=project.GetProperty("workspaceId").GetString()!;
            alice.DefaultRequestHeaders.Add("X-SqlDeploy-Workspace",scope);bob.DefaultRequestHeaders.Add("X-SqlDeploy-Workspace",scope);
            Assert.Equal(HttpStatusCode.Forbidden,(await bob.GetAsync("/api/targets")).StatusCode);
            var mapping=await alice.PutAsJsonAsync("/api/project-groups",new {group=roleSid,role="QueryUser"});mapping.EnsureSuccessStatusCode();var saved=await mapping.Content.ReadFromJsonAsync<JsonElement>();
            (await bob.GetAsync("/api/targets")).EnsureSuccessStatusCode();
            var snapshot=new SchemaSnapshot {WorkspaceId=scope,SourceEnvironment="prod",Content="[]"};await using(var seed=database.CreateDbContext()){seed.Add(snapshot);await seed.SaveChangesAsync();Assert.False(await seed.ProjectMemberships.AnyAsync(m=>m.UserId!=aliceId));}
            var rules=new PolicyRules(ActionGrants:[new(null,environmentSid,WorkspacePermission.Query)]);
            (await alice.PutAsJsonAsync("/api/environment-policies",new {environment="prod",rules})).EnsureSuccessStatusCode();
            (await bob.GetAsync("/api/schema-snapshots/"+snapshot.Id)).EnsureSuccessStatusCode();
            directory.Memberships["Bob"].Remove(environmentSid);
            Assert.Equal(HttpStatusCode.Forbidden,(await bob.GetAsync("/api/schema-snapshots/"+snapshot.Id)).StatusCode);
            (await bob.GetAsync("/api/targets")).EnsureSuccessStatusCode();
            (await alice.DeleteAsync("/api/project-groups/"+roleSid+"?revision="+saved.GetProperty("revision").GetString())).EnsureSuccessStatusCode();
            Assert.Equal(HttpStatusCode.Forbidden,(await bob.GetAsync("/api/targets")).StatusCode);
        }finally{await app.StopAsync();}
    }
    [Fact]
    public async Task RealHttpRequestsEnforceOwnershipAcrossControllersAndMembershipChanges()
    {
        using var database=new TestAppDb(); using var folder=new TempFolder(); var crypto=TestAppDb.NewCrypto();
        await using var app=await StartApp(database,folder,crypto);
        try
        {
            var address=app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var alice=new HttpClient {BaseAddress=new Uri(address)};alice.DefaultRequestHeaders.Add("X-Test-User","Alice");
            using var bob=new HttpClient {BaseAddress=new Uri(address)};bob.DefaultRequestHeaders.Add("X-Test-User","Bob");
            var aliceSession=await alice.GetFromJsonAsync<JsonElement>("/api/workspace/session");
            var bobSession=await bob.GetFromJsonAsync<JsonElement>("/api/workspace/session");
            var aliceId=aliceSession.GetProperty("userId").GetGuid();var bobId=bobSession.GetProperty("userId").GetGuid();
            var response=await alice.PostAsJsonAsync("/api/targets",new CreateTargetDto("Private","Server=private;Database=test;Password=private-secret",[]));
            response.EnsureSuccessStatusCode();var target=(await response.Content.ReadFromJsonAsync<TargetView>())!;
            var snapshot=new SchemaSnapshot {WorkspaceId="user:"+aliceId,Content="[]"};
            var deployment=new Deployment {WorkspaceId="user:"+aliceId,ActorUserId=aliceId,TargetIds=[target.Id],Status="Succeeded"};
            var polling=new SchemaPollingTask {WorkspaceId="user:"+aliceId,ActorUserId=aliceId,TargetId=target.Id};
            await using(var seed=database.CreateDbContext()) {seed.AddRange(snapshot,deployment,polling);await seed.SaveChangesAsync();}
            Assert.Empty((await bob.GetFromJsonAsync<TargetView[]>("/api/targets"))!);
            foreach(var path in new[]{"/api/targets/"+target.Id,"/api/schema-snapshots/"+snapshot.Id,"/api/deployments/"+deployment.Id,"/api/deployments/"+deployment.Id+"/scripts","/api/deployments/"+deployment.Id+"/attempts","/api/deployments/"+deployment.Id+"/steps","/api/schema-polling/tasks/"+polling.Id})
                Assert.Equal(HttpStatusCode.NotFound,(await bob.GetAsync(path)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound,(await bob.PostAsJsonAsync("/api/queries",new RunQueriesDto([target.Id],"SELECT 1"))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden,(await bob.PostAsJsonAsync("/api/fleet/status",new MigrationStatusRequest([target.Id],null))).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound,(await bob.PostAsync("/api/schema-polling/tasks/"+polling.Id+"/run-now",null)).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest,(await bob.PostAsJsonAsync("/api/database-clone",new {sourceTargetId=target.Id,destinationTargetId=Guid.NewGuid()})).StatusCode);
            var mcp=await bob.PostAsJsonAsync("/mcp",new {jsonrpc="2.0",id=1,method="tools/call",@params=new {name="database.query_readonly",arguments=new {targetId=target.Id,sql="SELECT 1"}}});
            Assert.DoesNotContain("private-secret",await mcp.Content.ReadAsStringAsync());
            Assert.Contains("not found",await mcp.Content.ReadAsStringAsync(),StringComparison.OrdinalIgnoreCase);
            await using(var seed=database.CreateDbContext()){seed.SchemaPollingTasks.Remove((await seed.SchemaPollingTasks.FindAsync(polling.Id))!);await seed.SaveChangesAsync();}
            var createdProject=await alice.PostAsJsonAsync("/api/workspace/projects",new {name="Team"});createdProject.EnsureSuccessStatusCode();
            var project=await createdProject.Content.ReadFromJsonAsync<JsonElement>();var projectId=project.GetProperty("id").GetGuid();var scope="project:"+projectId;
            var shareResponse=await alice.PostAsJsonAsync("/api/workspace/connections/"+target.Id+"/share",new {projectId,revision=target.Revision});
            Assert.True(shareResponse.IsSuccessStatusCode,await shareResponse.Content.ReadAsStringAsync());
            alice.DefaultRequestHeaders.Add("X-SqlDeploy-Workspace",scope);
            // A project created through HTTP must be selectable even when GUID storage uses uppercase text.
            (await alice.GetAsync("/api/workspace/session")).EnsureSuccessStatusCode();
            (await alice.PutAsJsonAsync("/api/workspace/members",new {userName="Bob",role="Viewer"})).EnsureSuccessStatusCode();
            bob.DefaultRequestHeaders.Add("X-SqlDeploy-Workspace",scope);
            Assert.Single((await bob.GetFromJsonAsync<TargetView[]>("/api/targets"))!);
            Assert.Empty((await bob.GetFromJsonAsync<JsonElement[]>("/api/workspace/profiles/"+target.Id))!);
            Assert.Equal(HttpStatusCode.NotFound,(await bob.GetAsync("/api/deployments/"+deployment.Id)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound,(await bob.GetAsync("/api/schema-snapshots/"+snapshot.Id)).StatusCode);
            var sharedDeployment=new Deployment {WorkspaceId=scope,ActorUserId=aliceId,RequestedBy="Alice",Status="PendingApproval"};
            await using(var seed=database.CreateDbContext()){
                seed.Deployments.Add(sharedDeployment);seed.DeploymentLogs.Add(new DeploymentLog {DeploymentId=sharedDeployment.Id,Message="sensitive query result"});await seed.SaveChangesAsync();
            }
            var viewerHistory=await bob.GetFromJsonAsync<JsonElement>("/api/deployments/"+sharedDeployment.Id);
            Assert.Empty(viewerHistory.GetProperty("logs").EnumerateArray());
            Assert.Equal(HttpStatusCode.Forbidden,(await bob.PostAsync("/api/deployments/"+sharedDeployment.Id+"/approve",null)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden,(await bob.PostAsJsonAsync("/api/queries",new RunQueriesDto([target.Id],"SELECT 1"))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden,(await bob.DeleteAsync("/api/targets/"+target.Id)).StatusCode);
            if (Environment.GetEnvironmentVariable("SQLDEPLOY_TEST_SQL_CONNECTION") is { Length: > 0 } sqlConnection) {
                var localResponse = await alice.PostAsJsonAsync("/api/targets", new CreateTargetDto("SQL integration",sqlConnection,[]));
                localResponse.EnsureSuccessStatusCode();var localTarget = (await localResponse.Content.ReadFromJsonAsync<TargetView>())!;
                (await alice.PostAsync("/api/targets/"+localTarget.Id+"/test",null)).EnsureSuccessStatusCode();
                var read = await alice.PostAsJsonAsync("/api/queries",new RunQueriesDto([localTarget.Id],"SELECT 42 AS Answer",true));
                read.EnsureSuccessStatusCode();var queryResults = (await read.Content.ReadFromJsonAsync<QueryTargetResultView[]>())!;
                Assert.Null(Assert.Single(queryResults).Error);
                var history = (await alice.GetFromJsonAsync<JsonElement[]>("/api/account/query-history"))!;
                Assert.Equal("SELECT 42 AS Answer",Assert.Single(history).GetProperty("sql").GetString());
                Assert.False(history[0].TryGetProperty("rows",out _));
                Assert.Empty((await bob.GetFromJsonAsync<JsonElement[]>("/api/account/query-history"))!);
            }
            (await RemoveReviewedMemberAsync(alice,bobId)).EnsureSuccessStatusCode();
            Assert.Equal(HttpStatusCode.Forbidden,(await bob.GetAsync("/api/targets")).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict,(await alice.DeleteAsync("/api/workspace/members/"+aliceId)).StatusCode);

            alice.DefaultRequestHeaders.Remove("X-SqlDeploy-Workspace");
            bob.DefaultRequestHeaders.Remove("X-SqlDeploy-Workspace");
            foreach (var client in new[] { alice, bob })
            {
                Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync("/api/workspace/legacy/import", null)).StatusCode);
                Assert.Equal(HttpStatusCode.Forbidden, (await client.DeleteAsync("/api/workspace/legacy")).StatusCode);
            }
            using var migrator = new HttpClient { BaseAddress = new Uri(address) };
            migrator.DefaultRequestHeaders.Add("X-Test-User", "EXAMPLE\\migration-operator");
            var migrationSession = await migrator.GetFromJsonAsync<JsonElement>("/api/workspace/session");
            Assert.True(migrationSession.GetProperty("canMigrateLegacy").GetBoolean());
            Assert.False(migrationSession.GetProperty("isAdministrator").GetBoolean());
            Assert.Equal(HttpStatusCode.Conflict, (await migrator.DeleteAsync("/api/workspace/legacy")).StatusCode);
            var migrationProjectResponse = await migrator.PostAsJsonAsync("/api/workspace/projects", new { name = "Migration project" });
            var migrationProject = await migrationProjectResponse.Content.ReadFromJsonAsync<JsonElement>();
            migrator.DefaultRequestHeaders.Add("X-SqlDeploy-Workspace", migrationProject.GetProperty("workspaceId").GetString());
            Assert.Equal(HttpStatusCode.Forbidden, (await migrator.PostAsync("/api/workspace/legacy/import", null)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await migrator.DeleteAsync("/api/workspace/legacy")).StatusCode);
            migrator.DefaultRequestHeaders.Remove("X-SqlDeploy-Workspace");
            (await migrator.PostAsync("/api/workspace/legacy/import", null)).EnsureSuccessStatusCode();
            (await migrator.DeleteAsync("/api/workspace/legacy")).EnsureSuccessStatusCode();
            migrationSession = await migrator.GetFromJsonAsync<JsonElement>("/api/workspace/session");
            Assert.True(migrationSession.GetProperty("legacyImported").GetBoolean());
            Assert.True(migrationSession.GetProperty("legacyDestroyed").GetBoolean());
            var adminSession = await alice.GetFromJsonAsync<JsonElement>("/api/workspace/session");
            Assert.DoesNotContain(adminSession.GetProperty("workspaces").EnumerateArray(), w => w.GetProperty("id").GetString() == "legacy");
            alice.DefaultRequestHeaders.Add("X-SqlDeploy-Workspace", "legacy");
            Assert.Equal(HttpStatusCode.Forbidden, (await alice.GetAsync("/api/workspace/session")).StatusCode);
        }
        finally {await app.StopAsync();}
    }

    [Fact]
    public async Task BulkSharingMovesEligibleConnectionsAndReportsThoseThatCannotMove()
    {
        using var database=new TestAppDb(); using var folder=new TempFolder(); var crypto=TestAppDb.NewCrypto();
        await using var app=await StartApp(database,folder,crypto);
        try
        {
            var address=app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var alice=new HttpClient {BaseAddress=new Uri(address)};alice.DefaultRequestHeaders.Add("X-Test-User","Alice");
            using var bob=new HttpClient {BaseAddress=new Uri(address)};bob.DefaultRequestHeaders.Add("X-Test-User","Bob");
            var aliceId=(await alice.GetFromJsonAsync<JsonElement>("/api/workspace/session")).GetProperty("userId").GetGuid();
            async Task<TargetView> Create(string name){
                var created=await alice.PostAsJsonAsync("/api/targets",new CreateTargetDto(name,"Server="+name+";Database=test;Password=secret",[]));
                created.EnsureSuccessStatusCode();return (await created.Content.ReadFromJsonAsync<TargetView>())!;
            }
            var first=await Create("First");var second=await Create("Second");var stale=await Create("Stale");var busy=await Create("Busy");
            await using(var seed=database.CreateDbContext()){
                seed.Deployments.Add(new Deployment {WorkspaceId="user:"+aliceId,ActorUserId=aliceId,TargetIds=[busy.Id],Status="PendingApproval"});await seed.SaveChangesAsync();
            }
            var createdProject=await alice.PostAsJsonAsync("/api/workspace/projects",new {name="Team"});createdProject.EnsureSuccessStatusCode();
            var projectId=(await createdProject.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();var scope="project:"+projectId;
            var missing=Guid.NewGuid();
            var request=new {projectId,connections=new object[]{
                new {targetId=first.Id,revision=first.Revision},new {targetId=first.Id,revision=first.Revision},
                new {targetId=second.Id,revision=second.Revision},new {targetId=stale.Id,revision="outdated"},
                new {targetId=busy.Id,revision=busy.Revision},new {targetId=missing,revision="x"}}};

            Assert.Equal(HttpStatusCode.Forbidden,(await bob.PostAsJsonAsync("/api/workspace/connections/share",request)).StatusCode);
            foreach(var invalid in new[]{Array.Empty<object>(),Enumerable.Range(0,WorkspaceController.MaxBulkShare+1).Select(_=>(object)new {targetId=Guid.NewGuid(),revision="x"}).ToArray()})
                Assert.Equal(HttpStatusCode.BadRequest,(await alice.PostAsJsonAsync("/api/workspace/connections/share",new {projectId,connections=invalid})).StatusCode);
            Assert.Equal(4,(await alice.GetFromJsonAsync<TargetView[]>("/api/targets"))!.Length);

            var response=await alice.PostAsJsonAsync("/api/workspace/connections/share",request);
            Assert.True(response.IsSuccessStatusCode,await response.Content.ReadAsStringAsync());
            var body=await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(scope,body.GetProperty("workspaceId").GetString());
            var results=body.GetProperty("results").EnumerateArray().ToDictionary(r=>r.GetProperty("targetId").GetGuid());
            Assert.Equal(5,results.Count);
            Assert.True(results[first.Id].GetProperty("shared").GetBoolean());
            Assert.True(results[second.Id].GetProperty("shared").GetBoolean());
            Assert.All(new[]{stale.Id,busy.Id,missing},id=>Assert.False(results[id].GetProperty("shared").GetBoolean()));
            Assert.Contains("changed",results[stale.Id].GetProperty("message").GetString());
            Assert.Contains("outstanding deployments",results[busy.Id].GetProperty("message").GetString());
            Assert.Contains("no longer exists",results[missing].GetProperty("message").GetString());

            Assert.Equal(new[]{"Busy","Stale"},(await alice.GetFromJsonAsync<TargetView[]>("/api/targets"))!.Select(t=>t.Name).OrderBy(n=>n));
            alice.DefaultRequestHeaders.Add("X-SqlDeploy-Workspace",scope);
            Assert.Equal(new[]{"First","Second"},(await alice.GetFromJsonAsync<TargetView[]>("/api/targets"))!.Select(t=>t.Name).OrderBy(n=>n));
            await using(var check=database.CreateDbContext()){
                Assert.All(await check.ConnectionProfiles.Where(p=>p.TargetId==first.Id||p.TargetId==second.Id).ToListAsync(),p=>Assert.Equal(scope,p.WorkspaceId));
                Assert.Equal(2,await check.AuditEvents.CountAsync(e=>e.Action=="ShareConnection"));
                Assert.Equal(2,await check.AuditEvents.CountAsync(e=>e.Action=="ReceiveConnection"));
            }
            // Sharing starts from a private workspace, not from inside a project.
            Assert.Equal(HttpStatusCode.Forbidden,(await alice.PostAsJsonAsync("/api/workspace/connections/share",request)).StatusCode);
        }
        finally {await app.StopAsync();}
    }

    [Fact]
    public async Task DuplicatingConnectionsPreservesOriginalsAndKeepsCopiedCredentialsPrivate()
    {
        using var database = new TestAppDb(); using var folder = new TempFolder(); var crypto = TestAppDb.NewCrypto();
        await using var app = await StartApp(database, folder, crypto);
        try {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var alice = new HttpClient { BaseAddress = new Uri(address) }; alice.DefaultRequestHeaders.Add("X-Test-User", "Alice");
            using var bob = new HttpClient { BaseAddress = new Uri(address) }; bob.DefaultRequestHeaders.Add("X-Test-User", "Bob");
            var aliceId = (await alice.GetFromJsonAsync<JsonElement>("/api/workspace/session")).GetProperty("userId").GetGuid();
            await bob.GetAsync("/api/workspace/session");
            var response = await alice.PostAsJsonAsync("/api/targets", new CreateTargetDto("Personal", "Server=private;Password=secret", ["DEV"], Folder:"Folder", Environment:"DEV", Description:"Description", AllowBackgroundUse:true));
            response.EnsureSuccessStatusCode(); var original = (await response.Content.ReadFromJsonAsync<TargetView>())!;
            var projectResponse = await alice.PostAsJsonAsync("/api/workspace/projects", new { name = "Team" });
            var project = await projectResponse.Content.ReadFromJsonAsync<JsonElement>(); var projectId = project.GetProperty("id").GetGuid();
            var request = new { projectId, connections = new[] { new { targetId = original.Id, revision = original.Revision! }, new { targetId = Guid.NewGuid(), revision = "missing" } } };
            Assert.Equal(HttpStatusCode.Forbidden, (await bob.PostAsJsonAsync("/api/workspace/connections/duplicate", request)).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await alice.PostAsJsonAsync("/api/workspace/connections/duplicate", new { projectId, connections = Array.Empty<object>() })).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await alice.PostAsJsonAsync($"/api/workspace/connections/{original.Id}/duplicate", new { projectId, revision = "stale" })).StatusCode);
            var duplicate = await alice.PostAsJsonAsync("/api/workspace/connections/duplicate", request); duplicate.EnsureSuccessStatusCode();
            var results = (await duplicate.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("results");
            var copyId = results[0].GetProperty("copyId").GetGuid(); Assert.NotEqual(original.Id, copyId);
            Assert.Equal(JsonValueKind.Null, results[1].GetProperty("copyId").ValueKind);
            Assert.Single((await alice.GetFromJsonAsync<TargetView[]>("/api/targets"))!);
            await using (var check = database.CreateDbContext()) {
                var source = await check.Targets.SingleAsync(t => t.Id == original.Id); var copy = await check.Targets.SingleAsync(t => t.Id == copyId);
                Assert.Equal("user:" + aliceId, source.WorkspaceId); Assert.Equal("project:" + projectId, copy.WorkspaceId);
                Assert.Equal((source.Name, source.Folder, source.Environment, source.Description), (copy.Name, copy.Folder, copy.Environment, copy.Description));
                Assert.Equal(source.Tags, copy.Tags); Assert.NotEqual(source.Revision, copy.Revision);
                var profile = await check.ConnectionProfiles.SingleAsync(p => p.TargetId == copyId);
                Assert.Equal(aliceId, profile.OwnerUserId); Assert.False(profile.IsService); Assert.False(profile.AllowBackgroundUse);
                Assert.Equal("Server=private;Password=secret", crypto.Decrypt(profile.EncryptedSecret));
                Assert.True((await check.ConnectionProfiles.SingleAsync(p => p.TargetId == original.Id)).AllowBackgroundUse);
                Assert.False(await check.Deployments.AnyAsync(d => d.TargetIds.Contains(copyId)));
            }
            alice.DefaultRequestHeaders.Add("X-SqlDeploy-Workspace", "project:" + projectId);
            (await alice.PutAsJsonAsync("/api/workspace/members", new { userName = "Bob", role = "Administrator" })).EnsureSuccessStatusCode();
            bob.DefaultRequestHeaders.Add("X-SqlDeploy-Workspace", "project:" + projectId);
            Assert.Empty((await bob.GetFromJsonAsync<JsonElement[]>($"/api/workspace/profiles/{copyId}"))!);
            Assert.Equal(HttpStatusCode.Forbidden, (await alice.PostAsJsonAsync("/api/workspace/connections/duplicate", request)).StatusCode);
        } finally { await app.StopAsync(); }
    }

    [Fact]
    public async Task PersonalMigrationSelectionIsPrivateAndCopiesMetadataWithConflictProtection()
    {
        using var database = new TestAppDb(); using var folder = new TempFolder();
        await using var app = await StartApp(database, folder, TestAppDb.NewCrypto());
        try {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var alice = new HttpClient { BaseAddress = new Uri(address) }; alice.DefaultRequestHeaders.Add("X-Test-User", "Alice");
            using var bob = new HttpClient { BaseAddress = new Uri(address) }; bob.DefaultRequestHeaders.Add("X-Test-User", "Bob");
            await bob.GetAsync("/api/workspace/session");
            var value = new MigrationMetadata("Orders", "1.0", 2);
            (await alice.PostAsJsonAsync("/api/migrations", new SaveMigrationRequest("0001_orders.sql", "SELECT 1;", Metadata:value))).EnsureSuccessStatusCode();
            (await alice.PostAsJsonAsync("/api/migrations", new SaveMigrationRequest("0002_next.sql", "SELECT 2;"))).EnsureSuccessStatusCode();
            var personal = (await alice.GetFromJsonAsync<MigrationFileView[]>("/api/migrations"))!;
            var projectResponse = await alice.PostAsJsonAsync("/api/workspace/projects", new { name = "Team" });
            var project = await projectResponse.Content.ReadFromJsonAsync<JsonElement>(); var scope = project.GetProperty("workspaceId").GetString()!;
            alice.DefaultRequestHeaders.Add("X-SqlDeploy-Workspace", scope);
            (await alice.PutAsJsonAsync("/api/workspace/members", new { userName = "Bob", role = "Viewer" })).EnsureSuccessStatusCode();
            bob.DefaultRequestHeaders.Add("X-SqlDeploy-Workspace", scope);
            Assert.Equal(HttpStatusCode.Forbidden, (await bob.GetAsync("/api/migrations/personal")).StatusCode);
            var request = new MigrationsController.ImportPersonalRequest(personal.Select(m => new MigrationsController.ImportItem(m.File, m.Revision)).ToArray());
            Assert.Equal(HttpStatusCode.Forbidden, (await bob.PostAsJsonAsync("/api/migrations/from-personal", request)).StatusCode);
            Assert.Equal(personal, (await alice.GetFromJsonAsync<MigrationFileView[]>("/api/migrations/personal"))!);
            var stale = new MigrationsController.ImportPersonalRequest([new("0001_orders.sql", "stale")]);
            Assert.Equal(HttpStatusCode.Conflict, (await alice.PostAsJsonAsync("/api/migrations/from-personal", stale)).StatusCode);
            Assert.Empty((await alice.GetFromJsonAsync<MigrationFileView[]>("/api/migrations"))!);
            // A destination ID collision rejects the whole batch.
            (await alice.PostAsJsonAsync("/api/migrations", new SaveMigrationRequest("0002_conflict.sql", "SELECT 999;"))).EnsureSuccessStatusCode();
            Assert.Equal(HttpStatusCode.Conflict, (await alice.PostAsJsonAsync("/api/migrations/from-personal", request)).StatusCode);
            var conflict = (await alice.GetFromJsonAsync<MigrationScriptView>("/api/migrations/0002_conflict.sql"))!;
            (await alice.DeleteAsync("/api/migrations/0002_conflict.sql?revision=" + conflict.Revision)).EnsureSuccessStatusCode();
            (await alice.PostAsJsonAsync("/api/migrations/from-personal", request)).EnsureSuccessStatusCode();
            (await alice.PostAsJsonAsync("/api/migrations/from-personal", request)).EnsureSuccessStatusCode(); // safe retry
            var copy = (await alice.GetFromJsonAsync<MigrationScriptView>("/api/migrations/0001_orders.sql"))!;
            Assert.Equal(("Orders", "1.0", 2, "SELECT 1;"), (copy.Topic, copy.ReleaseVersion, copy.Step, copy.Content));
            (await alice.PutAsJsonAsync("/api/workspace/members", new { userName = "Bob", role = "Deployer" })).EnsureSuccessStatusCode();
            Assert.Empty((await bob.GetFromJsonAsync<MigrationFileView[]>("/api/migrations/personal"))!);
            Assert.Equal(HttpStatusCode.NotFound, (await bob.GetAsync("/api/migrations/personal/0001_orders.sql")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await bob.PostAsJsonAsync("/api/migrations/from-personal", request)).StatusCode);
            alice.DefaultRequestHeaders.Remove("X-SqlDeploy-Workspace");
            Assert.Equal(2, (await alice.GetFromJsonAsync<MigrationFileView[]>("/api/migrations"))!.Length);
        } finally { await app.StopAsync(); }
    }

    [Theory]
    [InlineData("Administrator", false, false, DeployMode.Apply)]
    [InlineData("Administrator", false, true, DeployMode.Rollback)]
    [InlineData("Administrator", true, false, DeployMode.Apply)]
    [InlineData("Approver", false, false, DeployMode.Apply)]
    [InlineData("Approver", true, false, DeployMode.Apply)]
    [InlineData("Deployer", false, false, DeployMode.Apply)]
    [InlineData("Viewer", false, false, DeployMode.Apply)]
    public async Task SelfApprovalRequiresTheCurrentProjectAdministratorRole(string role, bool platformAdministrator, bool scheduled, DeployMode mode)
    {
        using var database = new TestAppDb(); using var folder = new TempFolder();
        await using var app = await StartApp(database, folder, TestAppDb.NewCrypto());
        try {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var owner = new HttpClient { BaseAddress = new Uri(address) }; owner.DefaultRequestHeaders.Add("X-Test-User", "Owner");
            var actorName = platformAdministrator ? "Alice" : "Bob";
            using var actor = new HttpClient { BaseAddress = new Uri(address) }; actor.DefaultRequestHeaders.Add("X-Test-User", actorName);
            var session = await actor.GetFromJsonAsync<JsonElement>("/api/workspace/session");
            var actorId = session.GetProperty("userId").GetGuid();
            Assert.Equal(platformAdministrator, session.GetProperty("isAdministrator").GetBoolean());
            var projectResponse = await owner.PostAsJsonAsync("/api/workspace/projects", new { name = "Approval test" });
            projectResponse.EnsureSuccessStatusCode();
            var workspace = (await projectResponse.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("workspaceId").GetString()!;
            owner.DefaultRequestHeaders.Add("X-SqlDeploy-Workspace", workspace);
            (await owner.PutAsJsonAsync("/api/workspace/members", new { userName = actorName, role = "Administrator" })).EnsureSuccessStatusCode();
            actor.DefaultRequestHeaders.Add("X-SqlDeploy-Workspace", workspace);

            var deployment = new Deployment { WorkspaceId = workspace, ActorUserId = actorId, RequestedBy = "Previous account name",
                Mode = mode, Status = DeploymentStatuses.PendingApproval, ScheduledForUtc = scheduled ? DateTime.UtcNow.AddHours(2) : null };
            await using (var seed = database.CreateDbContext()) { seed.Deployments.Add(deployment); await seed.SaveChangesAsync(); }
            // Use the current role, including a demotion after the request was created.
            (await owner.PutAsJsonAsync("/api/workspace/members", new { userName = actorName, role })).EnsureSuccessStatusCode();
            var access = await actor.GetFromJsonAsync<JsonElement>("/api/auth/me");
            var canSelfApprove = role == "Administrator";
            Assert.Equal(role is "Administrator" or "Approver", access.GetProperty("canApprove").GetBoolean());
            Assert.Equal(canSelfApprove, access.GetProperty("canApproveOwnRequests").GetBoolean());
            var response = await actor.PostAsync($"/api/deployments/{deployment.Id}/approve", null);
            Assert.Equal(canSelfApprove ? HttpStatusCode.OK : HttpStatusCode.Forbidden, response.StatusCode);

            await using var check = database.CreateDbContext();
            var stored = await check.Deployments.SingleAsync(d => d.Id == deployment.Id);
            Assert.Equal(canSelfApprove ? scheduled ? DeploymentStatuses.Scheduled : DeploymentStatuses.Queued : DeploymentStatuses.PendingApproval, stored.Status);
            Assert.Equal(canSelfApprove ? actorName : null, stored.ApprovedBy);
            Assert.Equal(canSelfApprove, stored.ApprovedAt.HasValue);
            Assert.Equal("Previous account name", stored.RequestedBy);
            Assert.Empty(await check.DeploymentAttempts.ToListAsync());

            if (role == "Approver") {
                // An approver can still approve a different member's request.
                var ownerId = (await owner.GetFromJsonAsync<JsonElement>("/api/workspace/session")).GetProperty("userId").GetGuid();
                var other = new Deployment { WorkspaceId = workspace, ActorUserId = ownerId, RequestedBy = "Owner",
                    Mode = DeployMode.Apply, Status = DeploymentStatuses.PendingApproval };
                check.Deployments.Add(other); await check.SaveChangesAsync();
                (await actor.PostAsync($"/api/deployments/{other.Id}/approve", null)).EnsureSuccessStatusCode();
            }
        } finally { await app.StopAsync(); }
    }

    [Fact]
    public async Task ProjectSelfApprovalStillRequiresWindowsApprovalAccessAndAnOwnedRequest()
    {
        using var database = new TestAppDb(); using var folder = new TempFolder();
        await using var app = await StartApp(database, folder, TestAppDb.NewCrypto());
        try {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var actor = new HttpClient { BaseAddress = new Uri(address) }; actor.DefaultRequestHeaders.Add("X-Test-User", "Bob");
            var actorId = (await actor.GetFromJsonAsync<JsonElement>("/api/workspace/session")).GetProperty("userId").GetGuid();
            var projectResponse = await actor.PostAsJsonAsync("/api/workspace/projects", new { name = "Approval access" });
            projectResponse.EnsureSuccessStatusCode();
            var workspace = (await projectResponse.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("workspaceId").GetString()!;
            actor.DefaultRequestHeaders.Add("X-SqlDeploy-Workspace", workspace);
            var deployment = new Deployment { WorkspaceId = workspace, ActorUserId = actorId, RequestedBy = "Bob",
                Mode = DeployMode.Apply, Status = DeploymentStatuses.PendingApproval };
            var legacy = new Deployment { WorkspaceId = workspace, RequestedBy = "Bob", Mode = DeployMode.Apply, Status = DeploymentStatuses.PendingApproval };
            await using (var seed = database.CreateDbContext()) { seed.Deployments.AddRange(deployment, legacy); await seed.SaveChangesAsync(); }

            actor.DefaultRequestHeaders.Add("X-Test-CanApprove", "false");
            var access = await actor.GetFromJsonAsync<JsonElement>("/api/auth/me");
            Assert.False(access.GetProperty("canApprove").GetBoolean());
            Assert.False(access.GetProperty("canApproveOwnRequests").GetBoolean());
            Assert.Equal(HttpStatusCode.Forbidden, (await actor.PostAsync($"/api/deployments/{deployment.Id}/approve", null)).StatusCode);
            actor.DefaultRequestHeaders.Remove("X-Test-CanApprove");
            Assert.Equal(HttpStatusCode.Conflict, (await actor.PostAsync($"/api/deployments/{legacy.Id}/approve", null)).StatusCode);
            await using var check = database.CreateDbContext();
            Assert.All(await check.Deployments.ToListAsync(), d => {
                Assert.Equal(DeploymentStatuses.PendingApproval, d.Status); Assert.Null(d.ApprovedBy); Assert.Null(d.ApprovedAt);
            });
        } finally { await app.StopAsync(); }
    }

    internal static async Task<WebApplication> StartApp(IDbContextFactory<AppDbContext> database,TempFolder folder,CryptoService crypto,IWindowsGroupDirectory? directory=null,bool fakePlanner=false,DriftCapture? driftCapture=null,ImpactCapture? impactCapture=null,Action<IServiceCollection>? configure=null)
    {
        var builder=WebApplication.CreateBuilder(); builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Configuration["Authorization:LegacyMigrationAccount"] = "EXAMPLE\\migration-operator";
        builder.Services.AddSingleton<IDbContextFactory<AppDbContext>>(database);
        builder.Services.AddSingleton<IWebHostEnvironment>(new TestWebEnvironment(folder.Path) { ApplicationName = typeof(TargetsController).Assembly.GetName().Name! });
        builder.Services.AddScoped<WorkspaceAccess>();
        builder.Services.AddSingleton<IWindowsGroupDirectory>(directory ?? WindowsGroupDirectory.Default);
        builder.Services.AddScoped<LegacyWorkspaceService>();
        builder.Services.AddScoped(sp=>{var db=database.CreateDbContext();sp.GetRequiredService<WorkspaceAccess>().Apply(db);return db;});
        builder.Services.AddSingleton(crypto);builder.Services.AddSingleton<SqlExecutor>();builder.Services.AddSingleton<MigrationParser>();
        if(fakePlanner)builder.Services.AddSingleton(new DeploymentPlanner(crypto,(_,_)=>Task.FromResult(new PlanDatabaseState(new("test","app"),[]))));
        builder.Services.AddSingleton<DatabaseExplorerService>();builder.Services.AddSingleton<DatabaseCloneService>();builder.Services.AddSingleton<SchemaCompareService>();
        builder.Services.AddSingleton(driftCapture ?? new DriftCapture());
        builder.Services.AddSingleton(impactCapture ?? new ImpactCapture());
        builder.Services.AddSingleton<ManagedBackupService>();
        builder.Services.AddSingleton<MigrationRunner>();builder.Services.AddSingleton<MigrationStatusService>();builder.Services.AddSingleton<SchemaDriftService>();builder.Services.AddSingleton<MigrationVerifyService>();
        builder.Services.AddSingleton<SchemaPollingWorker>();builder.Services.AddSingleton<DeploymentService>();
        builder.Services.AddSingleton<DeploymentWorkStore>();builder.Services.AddSingleton<DeploymentWorkSignal>();
        builder.Services.AddSingleton<DeploymentStepJournal>();
        builder.Services.AddSignalR();
        builder.Services.AddScoped<WorkspaceAuthorizationFilter>();
        builder.Services.AddControllers(o=>o.Filters.AddService<WorkspaceAuthorizationFilter>()).AddApplicationPart(typeof(TargetsController).Assembly)
            .AddJsonOptions(o=>o.JsonSerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()));
        builder.Services.AddAuthentication("TestOrAutomation").AddPolicyScheme("TestOrAutomation","Test or service credential",o=>o.ForwardDefaultSelector=c=>c.Request.Headers.Authorization.ToString().StartsWith("Bearer ",StringComparison.OrdinalIgnoreCase)?AutomationAccess.Scheme:"Test")
            .AddScheme<AuthenticationSchemeOptions,TestAuthentication>("Test",_=>{}).AddScheme<AuthenticationSchemeOptions,AutomationAuthenticationHandler>(AutomationAccess.Scheme,_=>{});
        builder.Services.AddAuthorization(o=>{
            o.FallbackPolicy=new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build();
            o.AddPolicy("CanAdminister",p=>p.RequireClaim("admin","true"));
            o.AddPolicy("CanApprove",p=>p.RequireAuthenticatedUser().RequireClaim("approver", "true"));
        });
        configure?.Invoke(builder.Services);
        var app=builder.Build();
        app.UseDeveloperExceptionPage();app.UseAuthentication();app.UseAuthorization();app.UseMiddleware<WorkspaceMiddleware>();app.MapControllers();await app.StartAsync();
        return app;
    }

    private sealed class TestAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options,ILoggerFactory logger,UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options,logger,encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var name=Request.Headers["X-Test-User"].ToString();
            if(string.IsNullOrWhiteSpace(name))return Task.FromResult(AuthenticateResult.NoResult());
            if (Request.Headers["X-Test-Browser"] == "true")
            {
                var browser = new ClaimsIdentity([new(ClaimTypes.Name, name), new(ClaimTypes.NameIdentifier, name, "string", "oidc")], BrowserSignIn.Scheme);
                return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(browser), "Test")));
            }
            var identity=new ClaimsIdentity([new(ClaimTypes.Name,name),new(ClaimTypes.NameIdentifier,name,"string","test"),new("admin",name=="Alice"?"true":"false"),
                new("approver", Request.Headers["X-Test-CanApprove"].ToString() == "false" ? "false" : "true")],"Test");
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity),"Test")));
        }
    }
}
