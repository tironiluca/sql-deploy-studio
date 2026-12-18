using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed partial class WorkspaceHttpTests
{
    [Fact]
    public async Task CloneJobAndScriptCopyRowsWithReadCommittedWhenSnapshotIsDisabled()
    {
        var configured = Environment.GetEnvironmentVariable("SQLDEPLOY_TEST_SQL_CONNECTION");
        if (string.IsNullOrEmpty(configured)) return;

        await using var source = await MigrationIntegritySqlTests.Database.CreateAsync(configured);
        await using var destination = await MigrationIntegritySqlTests.Database.CreateAsync(configured);
        await source.ExecuteAsync("ALTER DATABASE CURRENT SET ALLOW_SNAPSHOT_ISOLATION OFF");
        await source.ExecuteAsync("CREATE TABLE dbo.Example (Id int PRIMARY KEY); INSERT dbo.Example VALUES (7);");
        using var database = new TestAppDb();
        using var folder = new TempFolder();
        var crypto = TestAppDb.NewCrypto();
        await using var app = await StartApp(database, folder, crypto);
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var client = new HttpClient { BaseAddress = new(address) };
        client.DefaultRequestHeaders.Add("X-Test-User", "Alice");
        using var project = await client.PostAsJsonAsync("/api/workspace/projects", new { name = "Clone isolation" });
        project.EnsureSuccessStatusCode();
        var scope = (await project.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("workspaceId").GetString()!;
        client.DefaultRequestHeaders.Add("X-SqlDeploy-Workspace", scope);

        var sourceTarget = new Target { WorkspaceId = scope, Name = "Source" };
        var destinationTarget = new Target { WorkspaceId = scope, Name = "Disposable" };
        await using (var seed = database.CreateDbContext())
        {
            seed.AddRange(sourceTarget, destinationTarget,
                new ConnectionProfile { WorkspaceId = scope, TargetId = sourceTarget.Id, IsService = true, AllowBackgroundUse = true, Purpose = "ReadOnly", EncryptedSecret = crypto.Encrypt(source.ConnectionString) },
                new ConnectionProfile { WorkspaceId = scope, TargetId = destinationTarget.Id, IsService = true, AllowBackgroundUse = true, EncryptedSecret = crypto.Encrypt(destination.ConnectionString) });
            await seed.SaveChangesAsync();
        }

        var script = new CloneScriptRequest(sourceTarget.Id, [new("dbo", "Example")], [], []);
        using var snapshotExport = await client.PostAsJsonAsync("/api/database-clone/script", script);
        Assert.Equal(HttpStatusCode.BadRequest, snapshotExport.StatusCode);
        Assert.Contains("ALLOW_SNAPSHOT_ISOLATION", await snapshotExport.Content.ReadAsStringAsync());
        using var export = await client.PostAsJsonAsync("/api/database-clone/script", script with { UseReadCommitted = true });
        export.EnsureSuccessStatusCode();
        Assert.Contains("INSERT INTO [dbo].[Example] ([Id]) VALUES (7);", await export.Content.ReadAsStringAsync());

        var request = new CreateCloneJobRequest(sourceTarget.Id, destinationTarget.Id, script.DataTables, [], [], DateTime.UtcNow.AddDays(1), true);
        using var snapshotJob = await client.PostAsJsonAsync("/api/clone-jobs", request);
        Assert.Equal(HttpStatusCode.BadRequest, snapshotJob.StatusCode);
        Assert.Contains("ALLOW_SNAPSHOT_ISOLATION", await snapshotJob.Content.ReadAsStringAsync());
        using var queued = await client.PostAsJsonAsync("/api/clone-jobs", request with { UseReadCommitted = true });
        queued.EnsureSuccessStatusCode();
        var jobId = (await queued.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        await using var jobs = database.CreateDbContext();
        var claim = await CloneJobWorker.ClaimAsync(jobs, DateTime.UtcNow);
        Assert.NotNull(claim);
        Assert.Equal(jobId, claim.Id);
        var worker = new CloneJobWorker(database, crypto, app.Services.GetRequiredService<DatabaseCloneService>(), NullLogger<CloneJobWorker>.Instance);
        await worker.ExecuteJobAsync(claim, CancellationToken.None);

        var completed = await client.GetFromJsonAsync<JsonElement>($"/api/clone-jobs/{jobId}");
        Assert.Equal("Ready", completed.GetProperty("status").GetString());
        Assert.Equal(7, await destination.ScalarAsync("SELECT Id FROM dbo.Example"));
        Assert.Equal(0, await source.ScalarAsync("SELECT snapshot_isolation_state FROM sys.databases WHERE database_id=DB_ID()"));
        await app.StopAsync();
    }

    [Fact]
    public async Task SandboxMetadataAndControlsStayScopedAndActiveConnectionsCannotBeRemoved()
    {
        using var database=new TestAppDb();using var folder=new TempFolder();var crypto=TestAppDb.NewCrypto();await using var app=await StartApp(database,folder,crypto);
        try{
            var address=app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();using var alice=new HttpClient{BaseAddress=new(address)};alice.DefaultRequestHeaders.Add("X-Test-User","Alice");using var bob=new HttpClient{BaseAddress=new(address)};bob.DefaultRequestHeaders.Add("X-Test-User","Bob");
            var aliceId=(await alice.GetFromJsonAsync<JsonElement>("/api/workspace/session")).GetProperty("userId").GetGuid();await bob.GetAsync("/api/workspace/session");
            var response=await alice.PostAsJsonAsync("/api/workspace/projects",new{name="Sandbox"});response.EnsureSuccessStatusCode();var scope=(await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("workspaceId").GetString()!;alice.DefaultRequestHeaders.Add("X-SqlDeploy-Workspace",scope);
            var target=new Target{WorkspaceId=scope,Name="Disposable"};var job=new CloneJob{WorkspaceId=scope,ActorUserId=aliceId,DestinationTargetId=target.Id,ActiveDestinationKey="physical-key",ExpiresAtUtc=DateTime.UtcNow.AddDays(1),EncryptedRequest="private-filter-and-mask-salt"};
            await using(var seed=database.CreateDbContext()){seed.AddRange(target,job,new ConnectionProfile{WorkspaceId=scope,TargetId=target.Id,IsService=true,AllowBackgroundUse=true,EncryptedSecret=crypto.Encrypt("Server=test;Database=sandbox")});await seed.SaveChangesAsync();}
            Assert.Equal(HttpStatusCode.NotFound,(await bob.GetAsync($"/api/clone-jobs/{job.Id}")).StatusCode);
            (await alice.PutAsJsonAsync("/api/workspace/members",new{userName="Bob",role="Deployer"})).EnsureSuccessStatusCode();bob.DefaultRequestHeaders.Add("X-SqlDeploy-Workspace",scope);
            response=await bob.GetAsync($"/api/clone-jobs/{job.Id}");response.EnsureSuccessStatusCode();Assert.DoesNotContain(job.EncryptedRequest,await response.Content.ReadAsStringAsync());
            Assert.Equal(HttpStatusCode.Forbidden,(await bob.PostAsync($"/api/clone-jobs/{job.Id}/cancel",null)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden,(await bob.PostAsJsonAsync($"/api/clone-jobs/{job.Id}/cleanup",new{})).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict,(await alice.DeleteAsync($"/api/targets/{target.Id}?revision={target.Revision}")).StatusCode);
            (await alice.PostAsync($"/api/clone-jobs/{job.Id}/cancel",null)).EnsureSuccessStatusCode();
            var state=await alice.GetFromJsonAsync<JsonElement>($"/api/clone-jobs/{job.Id}");Assert.Equal("Quarantined",state.GetProperty("status").GetString());Assert.True(state.GetProperty("quarantined").GetBoolean());Assert.EndsWith("Z",state.GetProperty("expiresAtUtc").GetString());
            (await alice.PostAsJsonAsync($"/api/clone-jobs/{job.Id}/cleanup",new{})).EnsureSuccessStatusCode();
            await using var check=database.CreateDbContext();Assert.Equal("CleanupQueued",(await check.CloneJobs.SingleAsync()).Status);Assert.NotNull((await check.CloneJobs.SingleAsync()).CleanupActorUserId);
        }finally{await app.StopAsync();}
    }
}
