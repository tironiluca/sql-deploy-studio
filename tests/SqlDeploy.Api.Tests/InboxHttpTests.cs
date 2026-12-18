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
    private sealed class NoExternalTransport : IScopedNotificationTransport
    {
        public Task SendAsync(string channel,string destination,NotificationEvent payload,Guid deliveryId,CancellationToken ct)=>throw new InvalidOperationException("No external messages in HTTP tests.");
    }
    [Fact]
    public async Task InboxAndCursorReplayPreserveUserWorkspaceAndEnvironmentVisibility()
    {
        using var database=new TestAppDb();using var folder=new TempFolder();var crypto=TestAppDb.NewCrypto();await using var app=await StartApp(database,folder,crypto);
        try{
            var address=app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();using var alice=new HttpClient{BaseAddress=new(address)};alice.DefaultRequestHeaders.Add("X-Test-User","Alice");using var bob=new HttpClient{BaseAddress=new(address)};bob.DefaultRequestHeaders.Add("X-Test-User","Bob");var bobId=(await bob.GetFromJsonAsync<JsonElement>("/api/workspace/session")).GetProperty("userId").GetGuid();
            var response=await alice.PostAsJsonAsync("/api/workspace/projects",new{name="Notification project"});response.EnsureSuccessStatusCode();var scope=(await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("workspaceId").GetString()!;alice.DefaultRequestHeaders.Add("X-SqlDeploy-Workspace",scope);(await alice.PutAsJsonAsync("/api/workspace/members",new{userName="Bob",role="QueryUser"})).EnsureSuccessStatusCode();bob.DefaultRequestHeaders.Add("X-SqlDeploy-Workspace",scope);
            response=await bob.PostAsJsonAsync("/api/inbox/subscriptions",new{kind="*",channel="Inbox"});response.EnsureSuccessStatusCode();var sub=(await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
            Assert.Equal(HttpStatusCode.BadRequest,(await bob.PostAsJsonAsync("/api/inbox/subscriptions",new{channel="Webhook",destination="https://not-allowed.example.test/private-secret"})).StatusCode);
            var target=new Target{WorkspaceId=scope,Environment="prod"};var deployment=new Deployment{WorkspaceId=scope,TargetIds=[target.Id],Status="Failed"};
            await using(var seed=database.CreateDbContext()){seed.AddRange(target,deployment,new DeploymentLog{DeploymentId=deployment.Id,TargetId=target.Id,Message="first persisted line"},new DeploymentLog{DeploymentId=deployment.Id,TargetId=target.Id,Message="second persisted line"});await seed.SaveChangesAsync();}
            var worker=new NotificationDeliveryWorker(database,crypto,new NoExternalTransport(),NullLogger<NotificationDeliveryWorker>.Instance);Assert.Equal(1,await worker.RunOnceAsync(DateTime.UtcNow));var inbox=await bob.GetFromJsonAsync<JsonElement>("/api/inbox");var item=Assert.Single(inbox.GetProperty("items").EnumerateArray());Assert.Contains(deployment.Id.ToString(),item.GetProperty("payload").GetProperty("message").GetString());Assert.Empty((await alice.GetFromJsonAsync<JsonElement>("/api/inbox")).GetProperty("items").EnumerateArray());
            (await bob.PostAsync($"/api/inbox/{item.GetProperty("id").GetGuid()}/read",null)).EnsureSuccessStatusCode();Assert.Equal(HttpStatusCode.NotFound,(await alice.PutAsJsonAsync($"/api/inbox/subscriptions/{sub}",new{channel="Inbox",kind="*"})).StatusCode);
            var replay=await bob.GetFromJsonAsync<JsonElement>($"/api/deployments/{deployment.Id}/log-replay?limit=1");Assert.Single(replay.GetProperty("entries").EnumerateArray());Assert.True(replay.GetProperty("hasMore").GetBoolean());var cursor=replay.GetProperty("nextCursor").GetInt64();var next=await bob.GetFromJsonAsync<JsonElement>($"/api/deployments/{deployment.Id}/log-replay?after={cursor}");Assert.Single(next.GetProperty("entries").EnumerateArray());Assert.NotEqual(replay.GetProperty("entries")[0].GetProperty("id").GetGuid(),next.GetProperty("entries")[0].GetProperty("id").GetGuid());
            (await alice.PutAsJsonAsync("/api/environment-policies",new{environment="prod",rules=new PolicyRules(ActionGrants:[])})).EnsureSuccessStatusCode();Assert.Empty((await bob.GetFromJsonAsync<JsonElement>("/api/inbox")).GetProperty("items").EnumerateArray());Assert.Empty((await bob.GetFromJsonAsync<JsonElement>($"/api/deployments/{deployment.Id}/log-replay")).GetProperty("entries").EnumerateArray());
            (await alice.PutAsJsonAsync("/api/workspace/members",new{userName="Bob",role="Viewer"})).EnsureSuccessStatusCode();Assert.Equal(HttpStatusCode.Forbidden,(await bob.GetAsync($"/api/deployments/{deployment.Id}/log-replay")).StatusCode);Assert.Equal(HttpStatusCode.Forbidden,(await bob.GetAsync("/api/inbox")).StatusCode);
        }finally{await app.StopAsync();}
    }
}
