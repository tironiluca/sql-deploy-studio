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
    public async Task SavedProjectTemplatesFreezeTypedRunsAndRejectStaleOrForeignDefinitions()
    {
        using var database=new TestAppDb();using var folder=new TempFolder();var crypto=TestAppDb.NewCrypto();await using var app=await StartApp(database,folder,crypto,fakePlanner:true);
        try{
            var address=app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();using var alice=new HttpClient{BaseAddress=new(address)};alice.DefaultRequestHeaders.Add("X-Test-User","Alice");using var bob=new HttpClient{BaseAddress=new(address)};bob.DefaultRequestHeaders.Add("X-Test-User","Bob");
            var response=await alice.PostAsJsonAsync("/api/workspace/projects",new{name="Templates"});response.EnsureSuccessStatusCode();var scope=(await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("workspaceId").GetString()!;alice.DefaultRequestHeaders.Add("X-SqlDeploy-Workspace",scope);
            Guid first,second;await using(var seed=database.CreateDbContext()){var a=new Target{WorkspaceId=scope};var b=new Target{WorkspaceId=scope};first=a.Id;second=b.Id;seed.AddRange(a,b,new ConnectionProfile{WorkspaceId=scope,TargetId=first,IsService=true,AllowBackgroundUse=true,EncryptedSecret=crypto.Encrypt("Server=test;Database=app")},new ConnectionProfile{WorkspaceId=scope,TargetId=second,IsService=true,AllowBackgroundUse=true,EncryptedSecret=crypto.Encrypt("Server=test;Database=app")});await seed.SaveChangesAsync();}
            (await alice.PostAsJsonAsync("/api/migrations",new SaveMigrationRequest("0001_template.sql","SELECT @Limit;"))).EnsureSuccessStatusCode();
            var definition=new RolloutDefinition(new("Typed template",["0001"],Parameters:[new("Limit","Int")]),DeployMode.Apply,[new("Dev",[first]),new("Prod",[second])]);
            response=await alice.PostAsJsonAsync("/api/templates",new SaveRolloutTemplate("Typed rollout",definition));response.EnsureSuccessStatusCode();var saved=await response.Content.ReadFromJsonAsync<JsonElement>();var id=saved.GetProperty("id").GetGuid();var revision=saved.GetProperty("revision").GetString()!;
            alice.DefaultRequestHeaders.Add("Idempotency-Key","template-run");var request=new StartRolloutTemplate(revision,new(){["Limit"]=JsonSerializer.SerializeToElement(10)});
            response=await alice.PostAsJsonAsync($"/api/templates/{id}/runs",request);Assert.True(response.IsSuccessStatusCode,await response.Content.ReadAsStringAsync());var pipeline=(await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("pipelineId").GetGuid();
            response=await alice.PostAsJsonAsync($"/api/templates/{id}/runs",request);response.EnsureSuccessStatusCode();Assert.Equal(pipeline,(await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("pipelineId").GetGuid());
            (await alice.PutAsJsonAsync($"/api/templates/{id}",new SaveRolloutTemplate("Changed",definition,revision))).EnsureSuccessStatusCode();alice.DefaultRequestHeaders.Remove("Idempotency-Key");
            Assert.Equal(HttpStatusCode.Conflict,(await alice.PostAsJsonAsync($"/api/templates/{id}/runs",request)).StatusCode);
            Assert.Empty((await bob.GetFromJsonAsync<JsonElement[]>("/api/templates"))!);Assert.Equal(HttpStatusCode.Forbidden,(await bob.PostAsJsonAsync($"/api/templates/{id}/runs",request)).StatusCode);
            await using var check=database.CreateDbContext();var stages=await check.Deployments.OrderBy(d=>d.StageIndex).ToArrayAsync();Assert.Equal(2,stages.Length);Assert.Equal("PendingApproval",stages[0].Status);Assert.Equal("Blocked",stages[1].Status);Assert.Equal(stages[0].ReleaseId,stages[1].ReleaseId);Assert.Equal(2,await check.DeploymentPlans.CountAsync());Assert.Single(await check.ReleaseBundles.ToArrayAsync());Assert.DoesNotContain("\"Value\"",(await check.RolloutTemplates.SingleAsync()).DefinitionJson);
            foreach(var plan in await check.DeploymentPlans.ToArrayAsync())Assert.Equal(10,DeploymentPlanner.Read(plan).Parameters.Single().Value.GetInt32());
        }finally{await app.StopAsync();}
    }
}
