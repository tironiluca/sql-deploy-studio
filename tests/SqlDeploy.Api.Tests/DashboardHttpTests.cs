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
    public async Task DashboardReadsStoredStateWithoutProbingAndPreservesWorkspaceEnvironmentAndProfilePrivacy()
    {
        using var database=new TestAppDb();using var folder=new TempFolder();await using var app=await StartApp(database,folder,TestAppDb.NewCrypto());
        try{
            var address=app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();using var alice=new HttpClient{BaseAddress=new(address)};alice.DefaultRequestHeaders.Add("X-Test-User","Alice");using var bob=new HttpClient{BaseAddress=new(address)};bob.DefaultRequestHeaders.Add("X-Test-User","Bob");
            var aliceId=(await alice.GetFromJsonAsync<JsonElement>("/api/workspace/session")).GetProperty("userId").GetGuid();var bobId=(await bob.GetFromJsonAsync<JsonElement>("/api/workspace/session")).GetProperty("userId").GetGuid();
            var response=await alice.PostAsJsonAsync("/api/workspace/projects",new{name="Dashboard project"});response.EnsureSuccessStatusCode();var scope=(await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("workspaceId").GetString()!;alice.DefaultRequestHeaders.Add("X-SqlDeploy-Workspace",scope);(await alice.PutAsJsonAsync("/api/workspace/members",new{userName="Bob",role="QueryUser"})).EnsureSuccessStatusCode();bob.DefaultRequestHeaders.Add("X-SqlDeploy-Workspace",scope);
            var prod=new Target{WorkspaceId=scope,Name="Production",Environment="prod"};var dev=new Target{WorkspaceId=scope,Name="Development",Environment="dev"};
            var profile=new ConnectionProfile{WorkspaceId=scope,TargetId=dev.Id,IsService=true,Purpose="ReadOnly",Name="Explicit read-only service",EncryptedSecret="invalid-ciphertext-not-returned",ExpiresAtUtc=DateTime.UtcNow.AddDays(3)};
            var prodRun=new Deployment{WorkspaceId=scope,TargetIds=[prod.Id],Status="PendingApproval"};var devRun=new Deployment{WorkspaceId=scope,TargetIds=[dev.Id],Status="Failed"};
            await using(var seed=database.CreateDbContext()){
                var policyJson=JsonSerializer.Serialize(new PolicyRules(ActionGrants:[new(aliceId,null,WorkspacePermission.Query|WorkspacePermission.Deploy|WorkspacePermission.Approve|WorkspacePermission.ManageConnections)]));
                seed.AddRange(prod,dev,profile,prodRun,devRun,new ConnectionProfile{WorkspaceId=scope,TargetId=dev.Id,OwnerUserId=aliceId,Name="Alice private",EncryptedSecret="alice-private-ciphertext"},new EnvironmentPolicy{WorkspaceId=scope,Environment="prod",ContentJson=policyJson,Revision=ReleaseService.Hash(policyJson)},new ValidationEvidence{DeploymentId=prodRun.Id,TargetId=prod.Id,Status="Failed",AssertionId="Restricted prod check",Evidence="private result payload"},new ValidationEvidence{DeploymentId=devRun.Id,TargetId=dev.Id,Status="Failed",AssertionId="Visible dev check",Evidence="result payload excluded"},new ValidationEvidence{DeploymentId=devRun.Id,TargetId=dev.Id,Status="Skipped",AssertionId="Skipped is not failure"});await seed.SaveChangesAsync();
            }
            var dashboard=await bob.GetFromJsonAsync<JsonElement>("/api/dashboard?allWorkspaces=true");Assert.Equal(2,dashboard.GetProperty("workspaces").GetArrayLength());var project=dashboard.GetProperty("workspaces").EnumerateArray().Single(w=>w.GetProperty("workspaceId").GetString()==scope);Assert.Empty(project.GetProperty("approvals").EnumerateArray());Assert.Equal("Visible dev check",Assert.Single(project.GetProperty("failedChecks").EnumerateArray()).GetProperty("assertionId").GetString());Assert.Equal("Development",Assert.Single(project.GetProperty("connections").EnumerateArray()).GetProperty("name").GetString());var text=dashboard.GetRawText();Assert.DoesNotContain("Alice private",text);Assert.DoesNotContain("ciphertext",text);Assert.DoesNotContain("payload",text);Assert.DoesNotContain("Restricted prod check",text);
            response=await bob.PostAsJsonAsync("/api/dashboard/probes",new{targetId=dev.Id,profileId=Guid.Empty});Assert.Equal(HttpStatusCode.BadRequest,response.StatusCode);
            response=await bob.PostAsJsonAsync("/api/dashboard/probes",new{targetId=dev.Id,profileId=profile.Id});response.EnsureSuccessStatusCode();Assert.Equal("CredentialUnavailable",(await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());
            await using(var check=database.CreateDbContext()){var health=await check.ConnectionHealth.SingleAsync();Assert.Equal(bobId,health.ActorUserId);Assert.Equal("CredentialUnavailable",health.Status);Assert.DoesNotContain(profile.EncryptedSecret,JsonSerializer.Serialize(await check.AuditEvents.ToArrayAsync()));}
            var owner=await alice.GetFromJsonAsync<JsonElement>("/api/dashboard");Assert.Contains("NeverProbed",owner.GetRawText());Assert.DoesNotContain("CredentialUnavailable",owner.GetRawText());
            await using(var update=database.CreateDbContext()){(await update.ConnectionProfiles.SingleAsync(p=>p.Id==profile.Id)).Revision="rotated";await update.SaveChangesAsync();}Assert.Contains("Stale",(await bob.GetFromJsonAsync<JsonElement>("/api/dashboard")).GetRawText());
            await RemoveReviewedMemberAsync(alice,bobId);bob.DefaultRequestHeaders.Remove("X-SqlDeploy-Workspace");dashboard=await bob.GetFromJsonAsync<JsonElement>("/api/dashboard?allWorkspaces=true");Assert.Single(dashboard.GetProperty("workspaces").EnumerateArray());
        }finally{await app.StopAsync();}
    }
}

public sealed class DashboardProbeClassificationTests
{
    [Theory]
    [InlineData(18456,"AuthenticationFailed")][InlineData(229,"PermissionDenied")][InlineData(4060,"DatabaseOrPermissionUnavailable")][InlineData(10061,"Unreachable")][InlineData(-2,"TimedOut")]
    public void CredentialAndPermissionErrorsAreDistinctFromConnectivityFailures(int number,string status)=>Assert.Equal(status,WorkspaceDashboard.ProbeFailure(number));
}
