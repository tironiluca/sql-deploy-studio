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
    private static async Task<HttpResponseMessage> RemoveReviewedMemberAsync(HttpClient client,Guid user,Guid? successor=null) {
        var response=await client.PostAsJsonAsync("/api/ownership/preview",new OwnershipRequest("RemoveMember",UserId:user,SuccessorUserId:successor));response.EnsureSuccessStatusCode();
        var review=(await response.Content.ReadFromJsonAsync<OwnershipImpact>())!;
        return await client.DeleteAsync($"/api/workspace/members/{user}?reviewId={review.Id}&fingerprint={review.Fingerprint}");
    }

    [Fact]
    public async Task OwnershipTransfersAreReviewedStaleProtectedAndPreserveHistoryWithoutCredentialGrants()
    {
        using var database=new TestAppDb();using var folder=new TempFolder();await using var app=await StartApp(database,folder,TestAppDb.NewCrypto());
        try {
            var address=app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var alice=new HttpClient{BaseAddress=new(address)};alice.DefaultRequestHeaders.Add("X-Test-User","Alice");
            using var bob=new HttpClient{BaseAddress=new(address)};bob.DefaultRequestHeaders.Add("X-Test-User","Bob");
            var aliceId=(await alice.GetFromJsonAsync<JsonElement>("/api/workspace/session")).GetProperty("userId").GetGuid();
            await bob.GetAsync("/api/workspace/session");
            var targetResponse=await alice.PostAsJsonAsync("/api/targets",new CreateTargetDto("Transfer","Server=transfer;Password=private",[],AllowBackgroundUse:true));targetResponse.EnsureSuccessStatusCode();var target=(await targetResponse.Content.ReadFromJsonAsync<TargetView>())!;
            var queryResponse=await alice.PutAsJsonAsync("/api/account/queries",new {name="Reusable",sql="SELECT 1"});queryResponse.EnsureSuccessStatusCode();var query=(await queryResponse.Content.ReadFromJsonAsync<SavedQuery>())!;
            var projectResponse=await alice.PostAsJsonAsync("/api/workspace/projects",new {name="Destination"});projectResponse.EnsureSuccessStatusCode();var destination=(await projectResponse.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("workspaceId").GetString()!;
            var history=new Deployment{WorkspaceId="user:"+aliceId,ActorUserId=aliceId,TargetIds=[target.Id],Status="Succeeded"};
            await using(var seed=database.CreateDbContext()){seed.Deployments.Add(history);await seed.SaveChangesAsync();}
            var request=new OwnershipRequest("Transfer",destination,[target.Id],[query.Id]);
            Assert.Equal(HttpStatusCode.Forbidden,(await bob.PostAsJsonAsync("/api/ownership/preview",request)).StatusCode);
            var preview=await alice.PostAsJsonAsync("/api/ownership/preview",request);preview.EnsureSuccessStatusCode();var review=(await preview.Content.ReadFromJsonAsync<OwnershipImpact>())!;
            Assert.Equal(1,review.Counts["credentialProfiles"]);Assert.Empty(review.Blockers);
            Assert.DoesNotContain("private",await preview.Content.ReadAsStringAsync());
            (await alice.PutAsJsonAsync("/api/targets/"+target.Id,new UpdateTargetDto("Changed",null,[],target.Revision))).EnsureSuccessStatusCode();
            Assert.Equal(HttpStatusCode.Conflict,(await alice.PostAsJsonAsync($"/api/ownership/{review.Id}/apply",new{review.Fingerprint})).StatusCode);
            preview=await alice.PostAsJsonAsync("/api/ownership/preview",request);preview.EnsureSuccessStatusCode();review=(await preview.Content.ReadFromJsonAsync<OwnershipImpact>())!;
            (await alice.PostAsJsonAsync($"/api/ownership/{review.Id}/apply",new{review.Fingerprint})).EnsureSuccessStatusCode();
            (await alice.PostAsJsonAsync($"/api/ownership/{review.Id}/apply",new{review.Fingerprint})).EnsureSuccessStatusCode();
            await using var check=database.CreateDbContext();Assert.Equal(destination,(await check.Targets.SingleAsync()).WorkspaceId);Assert.Equal(destination,(await check.SavedQueries.SingleAsync()).WorkspaceId);
            var profile=await check.ConnectionProfiles.SingleAsync();Assert.True(profile.Disabled);Assert.False(profile.AllowBackgroundUse);Assert.Equal(aliceId,profile.OwnerUserId);
            Assert.Equal("user:"+aliceId,(await check.Deployments.SingleAsync()).WorkspaceId);Assert.Equal("Succeeded",(await check.Deployments.SingleAsync()).Status);
            Assert.Equal(2,await check.AuditEvents.CountAsync(a=>a.Action=="ApplyOwnershipTransfer" || a.Action=="ReceiveOwnershipTransfer"));
        } finally{await app.StopAsync();}
    }

    [Fact]
    public async Task ReviewedOffboardingCancelsPendingWorkRevokesCredentialsAndRequestsRunningCancellation()
    {
        using var database=new TestAppDb();using var folder=new TempFolder();await using var app=await StartApp(database,folder,TestAppDb.NewCrypto());
        try {
            var address=app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var alice=new HttpClient{BaseAddress=new(address)};alice.DefaultRequestHeaders.Add("X-Test-User","Alice");
            using var bob=new HttpClient{BaseAddress=new(address)};bob.DefaultRequestHeaders.Add("X-Test-User","Bob");
            await alice.GetAsync("/api/workspace/session");var bobId=(await bob.GetFromJsonAsync<JsonElement>("/api/workspace/session")).GetProperty("userId").GetGuid();
            await using(var seed=database.CreateDbContext()) {
                var target=new Target{WorkspaceId="user:"+bobId};seed.AddRange(target,new ConnectionProfile{WorkspaceId=target.WorkspaceId,TargetId=target.Id,OwnerUserId=bobId,AllowBackgroundUse=true},
                    new SchemaPollingTask{WorkspaceId=target.WorkspaceId,TargetId=target.Id,ActorUserId=bobId,Enabled=true},
                    new Deployment{WorkspaceId=target.WorkspaceId,ActorUserId=bobId,Status="Queued"},new Deployment{WorkspaceId=target.WorkspaceId,ActorUserId=bobId,Status="Running"},new Deployment{WorkspaceId=target.WorkspaceId,ActorUserId=bobId,Status="Succeeded"});await seed.SaveChangesAsync();
            }
            Assert.Equal(HttpStatusCode.Conflict,(await alice.PutAsJsonAsync($"/api/workspace/users/{bobId}/state",new{disabled=true})).StatusCode);
            var response=await alice.PostAsJsonAsync("/api/ownership/preview",new OwnershipRequest("OffboardUser",UserId:bobId));response.EnsureSuccessStatusCode();var review=(await response.Content.ReadFromJsonAsync<OwnershipImpact>())!;
            Assert.Equal(2,review.Counts["outstandingDeployments"]);
            (await alice.PutAsJsonAsync($"/api/workspace/users/{bobId}/state",new{disabled=true,reviewId=review.Id,review.Fingerprint})).EnsureSuccessStatusCode();
            Assert.Equal(HttpStatusCode.Forbidden,(await bob.GetAsync("/api/targets")).StatusCode);
            await using var check=database.CreateDbContext();Assert.True((await check.Users.SingleAsync(u=>u.Id==bobId)).Disabled);
            Assert.True((await check.ConnectionProfiles.SingleAsync()).Disabled);Assert.False((await check.SchemaPollingTasks.SingleAsync()).Enabled);
            Assert.Equal(1,await check.Deployments.CountAsync(d=>d.Status=="Succeeded"));Assert.Equal(1,await check.Deployments.CountAsync(d=>d.Status=="Cancelled"));Assert.NotNull((await check.Deployments.SingleAsync(d=>d.Status=="Running")).CancellationRequestedAtUtc);
        }finally{await app.StopAsync();}
    }

    [Fact]
    public async Task LastAdministratorRequiresAnActiveSuccessorAndMemberRemovalRequiresReview()
    {
        using var database=new TestAppDb();using var folder=new TempFolder();await using var app=await StartApp(database,folder,TestAppDb.NewCrypto());
        try {
            var address=app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var alice=new HttpClient{BaseAddress=new(address)};alice.DefaultRequestHeaders.Add("X-Test-User","Alice");
            using var bob=new HttpClient{BaseAddress=new(address)};bob.DefaultRequestHeaders.Add("X-Test-User","Bob");
            var aliceId=(await alice.GetFromJsonAsync<JsonElement>("/api/workspace/session")).GetProperty("userId").GetGuid();var bobId=(await bob.GetFromJsonAsync<JsonElement>("/api/workspace/session")).GetProperty("userId").GetGuid();
            var response=await alice.PostAsJsonAsync("/api/workspace/projects",new{name="Ownership"});response.EnsureSuccessStatusCode();var scope=(await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("workspaceId").GetString()!;alice.DefaultRequestHeaders.Add("X-SqlDeploy-Workspace",scope);bob.DefaultRequestHeaders.Add("X-SqlDeploy-Workspace",scope);
            (await alice.PutAsJsonAsync("/api/workspace/members",new{userName="Bob",role="Viewer"})).EnsureSuccessStatusCode();
            Assert.Equal(HttpStatusCode.Conflict,(await alice.DeleteAsync("/api/workspace/members/"+bobId)).StatusCode);
            response=await alice.PostAsJsonAsync("/api/ownership/preview",new OwnershipRequest("RemoveMember",UserId:aliceId));response.EnsureSuccessStatusCode();Assert.NotEmpty((await response.Content.ReadFromJsonAsync<OwnershipImpact>())!.Blockers);
            (await RemoveReviewedMemberAsync(alice,aliceId,bobId)).EnsureSuccessStatusCode();
            Assert.Equal(HttpStatusCode.Forbidden,(await alice.GetAsync("/api/targets")).StatusCode);(await bob.GetAsync("/api/workspace/members")).EnsureSuccessStatusCode();
        }finally{await app.StopAsync();}
    }
}
