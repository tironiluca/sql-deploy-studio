using System.Net;
using System.Net.Http.Headers;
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
    public async Task ServiceTokensSubmitOneReviewedDeploymentAndCannotApproveOrExceedTargetScope()
    {
        using var database=new TestAppDb();using var folder=new TempFolder();var crypto=TestAppDb.NewCrypto();await using var app=await StartApp(database,folder,crypto,fakePlanner:true);
        try {
            var address=app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var owner=new HttpClient{BaseAddress=new(address)};owner.DefaultRequestHeaders.Add("X-Test-User","Alice");
            var response=await owner.PostAsJsonAsync("/api/workspace/projects",new{name="CI project"});response.EnsureSuccessStatusCode();var project=await response.Content.ReadFromJsonAsync<JsonElement>();var workspace=project.GetProperty("workspaceId").GetString()!;owner.DefaultRequestHeaders.Add("X-SqlDeploy-Workspace",workspace);
            Guid targetId,otherId;
            await using(var seed=database.CreateDbContext()) {
                var target=new Target{WorkspaceId=workspace,Name="Allowed"};var other=new Target{WorkspaceId=workspace,Name="Not allowed"};targetId=target.Id;otherId=other.Id;
                seed.AddRange(target,other,new ConnectionProfile{WorkspaceId=workspace,TargetId=target.Id,IsService=true,AllowBackgroundUse=true,EncryptedSecret=crypto.Encrypt("Server=test;Database=app;")});await seed.SaveChangesAsync();
            }
            (await owner.PostAsJsonAsync("/api/migrations",new SaveMigrationRequest("0001_ci.sql","SELECT 1;"))).EnsureSuccessStatusCode();
            response=await owner.PostAsJsonAsync("/api/automation/identities",new{name="CI deploy",targetIds=new[]{targetId},permissions="View, Query, Deploy",expiresAtUtc=DateTime.UtcNow.AddDays(1)});response.EnsureSuccessStatusCode();var identity=await response.Content.ReadFromJsonAsync<JsonElement>();var token=identity.GetProperty("token").GetString()!;
            using var ci=new HttpClient{BaseAddress=new(address)};ci.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",token);ci.DefaultRequestHeaders.Add("X-SqlDeploy-Workspace",workspace);
            var session=await ci.GetFromJsonAsync<JsonElement>("/api/workspace/session");Assert.Single(session.GetProperty("workspaces").EnumerateArray());Assert.False(session.GetProperty("isAdministrator").GetBoolean());
            Assert.Equal(HttpStatusCode.Forbidden,(await ci.GetAsync("/api/targets")).StatusCode);Assert.Equal(HttpStatusCode.Forbidden,(await ci.PostAsJsonAsync("/api/automation/identities",new{name="Denied",targetIds=new[]{targetId},permissions="View",expiresAtUtc=DateTime.UtcNow.AddDays(1)})).StatusCode);
            var releaseRequest=new FreezeReleaseRequest("CI release",["0001"]);
            Assert.Equal(HttpStatusCode.BadRequest,(await ci.PostAsJsonAsync("/api/releases",releaseRequest)).StatusCode);
            ci.DefaultRequestHeaders.Add("Idempotency-Key","run:release");response=await ci.PostAsJsonAsync("/api/releases",releaseRequest);response.EnsureSuccessStatusCode();var release=(await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
            var replay=await ci.PostAsJsonAsync("/api/releases",releaseRequest);replay.EnsureSuccessStatusCode();Assert.Equal(release,(await replay.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid());
            Assert.Equal(HttpStatusCode.Conflict,(await ci.PostAsJsonAsync("/api/releases",new FreezeReleaseRequest("Changed",["0001"]))).StatusCode);
            ci.DefaultRequestHeaders.Remove("Idempotency-Key");ci.DefaultRequestHeaders.Add("Idempotency-Key","run:plan");
            Assert.Equal(HttpStatusCode.Forbidden,(await ci.PostAsJsonAsync("/api/plans",new CreatePlanRequest(release,DeployMode.Apply,[otherId]))).StatusCode);
            response=await ci.PostAsJsonAsync("/api/plans",new CreatePlanRequest(release,DeployMode.Apply,[targetId]));response.EnsureSuccessStatusCode();var plan=(await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
            ci.DefaultRequestHeaders.Remove("Idempotency-Key");ci.DefaultRequestHeaders.Add("Idempotency-Key","run:deployment");
            var request=new DeploymentRequest(DeployMode.Apply,[targetId],[],null,ReleaseId:release,PlanId:plan);
            response=await ci.PostAsJsonAsync("/api/deployments",request);response.EnsureSuccessStatusCode();var deployment=(await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("deploymentId").GetGuid();
            replay=await ci.PostAsJsonAsync("/api/deployments",request);replay.EnsureSuccessStatusCode();Assert.Equal(deployment,(await replay.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("deploymentId").GetGuid());
            Assert.Equal(HttpStatusCode.Forbidden,(await ci.PostAsync($"/api/deployments/{deployment}/approve",null)).StatusCode);
            var status=await ci.GetFromJsonAsync<JsonElement>($"/api/deployments/{deployment}/status");Assert.Equal("PendingApproval",status.GetProperty("status").GetString());
            (await ci.GetAsync($"/api/deployments/{deployment}/evidence")).EnsureSuccessStatusCode();
            ci.DefaultRequestHeaders.Remove("X-SqlDeploy-Workspace");ci.DefaultRequestHeaders.Add("X-SqlDeploy-Workspace","user:"+Guid.NewGuid());Assert.Equal(HttpStatusCode.Forbidden,(await ci.GetAsync($"/api/deployments/{deployment}/status")).StatusCode);ci.DefaultRequestHeaders.Remove("X-SqlDeploy-Workspace");
            response=await owner.PutAsJsonAsync($"/api/automation/identities/{identity.GetProperty("id").GetGuid()}/state",new{revision=identity.GetProperty("revision").GetString(),disabled=true});response.EnsureSuccessStatusCode();
            Assert.Equal(HttpStatusCode.Unauthorized,(await ci.GetAsync($"/api/deployments/{deployment}/status")).StatusCode);
            await using var check=database.CreateDbContext();Assert.Equal(1,await check.Deployments.CountAsync());Assert.Equal("Cancelled",(await check.Deployments.SingleAsync()).Status);Assert.Equal(1,await check.ReleaseBundles.CountAsync());Assert.Equal(1,await check.DeploymentPlans.CountAsync());Assert.DoesNotContain(token,JsonSerializer.Serialize(await check.AuditEvents.ToListAsync()));Assert.NotEqual(token,(await check.AutomationIdentities.SingleAsync()).TokenHash);
        }finally{await app.StopAsync();}
    }

    [Fact]
    public async Task ServiceScopeRechecksIssuerMembershipAndRejectsExpiredOrRotatedTokens()
    {
        using var database=new TestAppDb();using var folder=new TempFolder();await using var app=await StartApp(database,folder,TestAppDb.NewCrypto());
        try {
            var address=app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var alice=new HttpClient{BaseAddress=new(address)};alice.DefaultRequestHeaders.Add("X-Test-User","Alice");using var bob=new HttpClient{BaseAddress=new(address)};bob.DefaultRequestHeaders.Add("X-Test-User","Bob");await bob.GetAsync("/api/workspace/session");
            var response=await alice.PostAsJsonAsync("/api/workspace/projects",new{name="Rotate"});response.EnsureSuccessStatusCode();var scope=(await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("workspaceId").GetString()!;alice.DefaultRequestHeaders.Add("X-SqlDeploy-Workspace",scope);bob.DefaultRequestHeaders.Add("X-SqlDeploy-Workspace",scope);
            Guid targetId;await using(var seed=database.CreateDbContext()){var target=new Target{WorkspaceId=scope};targetId=target.Id;seed.Targets.Add(target);await seed.SaveChangesAsync();}
            response=await alice.PostAsJsonAsync("/api/automation/identities",new{name="CI",targetIds=new[]{targetId},permissions="View, Query",expiresAtUtc=DateTime.UtcNow.AddDays(1)});response.EnsureSuccessStatusCode();var identity=await response.Content.ReadFromJsonAsync<JsonElement>();var id=identity.GetProperty("id").GetGuid();
            using var ci=new HttpClient{BaseAddress=new(address)};ci.DefaultRequestHeaders.Authorization=new("Bearer",identity.GetProperty("token").GetString());(await ci.GetAsync("/api/workspace/session")).EnsureSuccessStatusCode();
            response=await alice.PostAsJsonAsync($"/api/automation/identities/{id}/rotate",new{revision=identity.GetProperty("revision").GetString(),expiresAtUtc=DateTime.UtcNow.AddDays(2)});response.EnsureSuccessStatusCode();var rotated=await response.Content.ReadFromJsonAsync<JsonElement>();Assert.Equal(HttpStatusCode.Unauthorized,(await ci.GetAsync("/api/workspace/session")).StatusCode);
            ci.DefaultRequestHeaders.Authorization=new("Bearer",rotated.GetProperty("token").GetString());(await ci.GetAsync("/api/workspace/session")).EnsureSuccessStatusCode();
            await using(var seed=database.CreateDbContext()){var expired=await seed.AutomationIdentities.SingleAsync(i=>i.Id==id);expired.ExpiresAtUtc=DateTime.UtcNow.AddMinutes(-1);await seed.SaveChangesAsync();}
            Assert.Equal(HttpStatusCode.Unauthorized,(await ci.GetAsync("/api/workspace/session")).StatusCode);
            await using(var seed=database.CreateDbContext()){var expired=await seed.AutomationIdentities.SingleAsync(i=>i.Id==id);expired.ExpiresAtUtc=DateTime.UtcNow.AddDays(2);await seed.SaveChangesAsync();}
            (await alice.PutAsJsonAsync("/api/workspace/members",new{userName="Bob",role="Administrator"})).EnsureSuccessStatusCode();(await bob.PutAsJsonAsync("/api/workspace/members",new{userName="Alice",role="Viewer"})).EnsureSuccessStatusCode();
            Assert.Equal(HttpStatusCode.Unauthorized,(await ci.GetAsync("/api/workspace/session")).StatusCode);
            await using var check=database.CreateDbContext();var service=(await check.Users.ToArrayAsync()).Single(AutomationAccess.IsService);Assert.Null(await AutomationAccess.GrantAsync(check,service,scope));
        }finally{await app.StopAsync();}
    }
}
