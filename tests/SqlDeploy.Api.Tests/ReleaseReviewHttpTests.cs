using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed partial class WorkspaceHttpTests
{
    [Fact]
    public async Task TeamReviewRecordsAreBoundScopedIdempotentAndCannotAuthorizeDeployment()
    {
        using var database=new TestAppDb();using var folder=new TempFolder();var crypto=TestAppDb.NewCrypto();await using var app=await StartApp(database,folder,crypto,fakePlanner:true);
        try{
            var address=app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();using var alice=new HttpClient{BaseAddress=new(address)};alice.DefaultRequestHeaders.Add("X-Test-User","Alice");using var bob=new HttpClient{BaseAddress=new(address)};bob.DefaultRequestHeaders.Add("X-Test-User","Bob");await bob.GetAsync("/api/workspace/session");var aliceId=(await alice.GetFromJsonAsync<JsonElement>("/api/workspace/session")).GetProperty("userId").GetGuid();
            var response=await alice.PostAsJsonAsync("/api/workspace/projects",new{name="Release review"});response.EnsureSuccessStatusCode();var scope=(await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("workspaceId").GetString()!;alice.DefaultRequestHeaders.Add("X-SqlDeploy-Workspace",scope);
            Guid targetId;await using(var seed=database.CreateDbContext()){var target=new Target{WorkspaceId=scope,Environment="prod"};targetId=target.Id;seed.AddRange(target,new ConnectionProfile{WorkspaceId=scope,TargetId=targetId,IsService=true,AllowBackgroundUse=true,EncryptedSecret=crypto.Encrypt("Server=test;Database=app")});await seed.SaveChangesAsync();}
            (await alice.PostAsJsonAsync("/api/migrations",new SaveMigrationRequest("0001_review.sql","SELECT 1;"))).EnsureSuccessStatusCode();response=await alice.PostAsJsonAsync("/api/releases",new FreezeReleaseRequest("Reviewed",["0001"]));response.EnsureSuccessStatusCode();var release=await response.Content.ReadFromJsonAsync<JsonElement>();var releaseId=release.GetProperty("id").GetGuid();
            response=await alice.PostAsJsonAsync("/api/plans",new CreatePlanRequest(releaseId,DeployMode.Apply,[targetId]));response.EnsureSuccessStatusCode();var plan=await response.Content.ReadFromJsonAsync<JsonElement>();
            response=await alice.PostAsJsonAsync("/api/deployments",new DeploymentRequest(DeployMode.Apply,[targetId],[],null,ReleaseId:releaseId,PlanId:plan.GetProperty("id").GetGuid()));response.EnsureSuccessStatusCode();var deployment=(await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("deploymentId").GetGuid();var path=$"/api/deployments/{deployment}/reviews";
            Assert.Equal(HttpStatusCode.NotFound,(await bob.GetAsync(path)).StatusCode);(await alice.PutAsJsonAsync("/api/workspace/members",new{userName="Bob",role="QueryUser"})).EnsureSuccessStatusCode();bob.DefaultRequestHeaders.Add("X-SqlDeploy-Workspace",scope);
            var request=new AddReleaseReview(Guid.NewGuid(),"Comment","Please inspect this release",release.GetProperty("sha256").GetString(),plan.GetProperty("sha256").GetString());
            response=await bob.PostAsJsonAsync(path,request);response.EnsureSuccessStatusCode();var first=(await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt64();response=await bob.PostAsJsonAsync(path,request);response.EnsureSuccessStatusCode();Assert.Equal(first,(await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt64());
            Assert.Equal(HttpStatusCode.Conflict,(await bob.PostAsJsonAsync(path,request with{Body="Different"})).StatusCode);Assert.Equal(HttpStatusCode.Conflict,(await bob.PostAsJsonAsync(path,request with{ClientMutationId=Guid.NewGuid(),PlanSha256="stale"})).StatusCode);
            var decision=request with{ClientMutationId=Guid.NewGuid(),Kind="Decision",Decision="ChangesRequested",Body="Review dependency handling"};Assert.Equal(HttpStatusCode.Forbidden,(await bob.PostAsJsonAsync(path,decision)).StatusCode);
            (await alice.PutAsJsonAsync("/api/workspace/members",new{userName="Bob",role="Approver"})).EnsureSuccessStatusCode();bob.DefaultRequestHeaders.Add("X-Test-CanApprove","false");Assert.Equal(HttpStatusCode.Forbidden,(await bob.PostAsJsonAsync(path,decision)).StatusCode);bob.DefaultRequestHeaders.Remove("X-Test-CanApprove");(await bob.PostAsJsonAsync(path,decision)).EnsureSuccessStatusCode();
            (await alice.PostAsJsonAsync(path,request with{ClientMutationId=Guid.NewGuid(),Kind="ReleaseNotes",Body="Deploy lookup changes"})).EnsureSuccessStatusCode();
            Assert.Equal(HttpStatusCode.BadRequest,(await alice.PostAsJsonAsync(path,request with{ClientMutationId=Guid.NewGuid(),Kind="Ticket",TicketUrl="javascript:alert(1)"})).StatusCode);
            (await alice.PostAsJsonAsync(path,request with{ClientMutationId=Guid.NewGuid(),Kind="Ticket",TicketUrl="https://tickets.example.invalid/123"})).EnsureSuccessStatusCode();
            var evidence=await alice.GetFromJsonAsync<JsonElement>($"/api/deployments/{deployment}/evidence");Assert.Equal(4,evidence.GetProperty("reviewRecords").GetArrayLength());Assert.Equal(release.GetProperty("sha256").GetString(),evidence.GetProperty("release").GetProperty("sha256").GetString());Assert.Equal("PendingApproval",evidence.GetProperty("deployment").GetProperty("status").GetString());Assert.Empty(evidence.GetProperty("approvals").EnumerateArray());
            (await alice.PutAsJsonAsync("/api/environment-policies",new{environment="prod",rules=new PolicyRules(ActionGrants:[new(aliceId,null,WorkspacePermission.Query|WorkspacePermission.Deploy|WorkspacePermission.Approve|WorkspacePermission.ManageConnections)])})).EnsureSuccessStatusCode();Assert.Equal(HttpStatusCode.Forbidden,(await bob.GetAsync(path)).StatusCode);
            await using var check=database.CreateDbContext();var saved=await check.ReleaseReviewEntries.SingleAsync(e=>e.Id==first);check.Remove(saved);await Assert.ThrowsAsync<InvalidOperationException>(()=>check.SaveChangesAsync());Assert.Equal(0,await check.DeploymentApprovals.CountAsync());
        }finally{await app.StopAsync();}
    }
}
