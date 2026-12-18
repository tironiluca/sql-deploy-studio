using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Controllers;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed partial class WorkspaceHttpTests
{
    [Fact]
    public async Task DriftDecisionsBindExactFindingsAndRemediationFreezesFreshSchemaPreconditions()
    {
        const string key="View|dbo|V";SchemaSnapshotObject View(int value)=>new(key,"dbo","V","View",$"SELECT {value} AS Value",$"CREATE VIEW dbo.V AS SELECT {value} AS Value;");
        IReadOnlyDictionary<string,SchemaSnapshotObject> live=new Dictionary<string,SchemaSnapshotObject>{{key,View(2)}};
        var capture=new DriftCapture((_,_,_)=>Task.FromResult(live));using var database=new TestAppDb();using var folder=new TempFolder();var crypto=TestAppDb.NewCrypto();await using var app=await StartApp(database,folder,crypto,driftCapture:capture);
        try{
            var address=app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();using var alice=new HttpClient{BaseAddress=new(address)};alice.DefaultRequestHeaders.Add("X-Test-User","Alice");using var bob=new HttpClient{BaseAddress=new(address)};bob.DefaultRequestHeaders.Add("X-Test-User","Bob");await bob.GetAsync("/api/workspace/session");
            var response=await alice.PostAsJsonAsync("/api/workspace/projects",new{name="Drift policy project"});response.EnsureSuccessStatusCode();var scope=(await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("workspaceId").GetString()!;alice.DefaultRequestHeaders.Add("X-SqlDeploy-Workspace",scope);
            var target=new Target{WorkspaceId=scope,Environment="prod",Name="Observed"};var baseline=new SchemaSnapshot{WorkspaceId=scope,SourceEnvironment="prod",Environment="Production baseline",ObjectTypes=["View"],Content=JsonSerializer.Serialize(new[]{View(1)})};
            await using(var seed=database.CreateDbContext()){seed.AddRange(target,baseline,new ConnectionProfile{WorkspaceId=scope,TargetId=target.Id,IsService=true,Purpose="ReadOnly",EncryptedSecret=crypto.Encrypt("Server=test;Database=app")});await seed.SaveChangesAsync();}
            var definition=new DriftDefinition([target.Id],["View"]);var save=new SaveDriftPolicy("Production baseline","prod",baseline.Id,definition);response=await alice.PostAsJsonAsync("/api/drift-policies",save);response.EnsureSuccessStatusCode();var policy=await response.Content.ReadFromJsonAsync<JsonElement>();var id=policy.GetProperty("id").GetGuid();var revision=policy.GetProperty("revision").GetString()!;
            Assert.Equal(HttpStatusCode.NotFound,(await bob.GetAsync($"/api/drift-policies/{id}/observations")).StatusCode);(await alice.PutAsJsonAsync("/api/workspace/members",new{userName="Bob",role="QueryUser"})).EnsureSuccessStatusCode();bob.DefaultRequestHeaders.Add("X-SqlDeploy-Workspace",scope);
            async Task<JsonElement> Check(){var result=await bob.PostAsJsonAsync($"/api/drift-policies/{id}/checks",new{revision,targetIds=new[]{target.Id}});Assert.True(result.IsSuccessStatusCode,await result.Content.ReadAsStringAsync());return (await result.Content.ReadFromJsonAsync<JsonElement>())[0];}
            var first=await Check();Assert.Equal("Drift",first.GetProperty("status").GetString());Assert.DoesNotContain("SELECT 2",first.GetRawText());var observation=first.GetProperty("id").GetGuid();var fingerprint=first.GetProperty("findings")[0].GetProperty("fingerprint").GetString()!;
            var decision=new DriftPoliciesController.DecisionRequest(Guid.NewGuid(),key,fingerprint,"Exception","Reviewed temporary variance",DateTime.UtcNow.AddDays(1));
            Assert.Equal(HttpStatusCode.Forbidden,(await bob.PostAsJsonAsync($"/api/drift-policies/observations/{observation}/decisions",decision)).StatusCode);
            (await bob.PostAsJsonAsync($"/api/drift-policies/observations/{observation}/decisions",decision with{Id=Guid.NewGuid(),Kind="Acknowledge"})).EnsureSuccessStatusCode();(await alice.PostAsJsonAsync($"/api/drift-policies/observations/{observation}/decisions",decision)).EnsureSuccessStatusCode();
            Assert.Equal(HttpStatusCode.BadRequest,(await alice.PostAsJsonAsync($"/api/drift-policies/observations/{observation}/decisions",decision with{Id=Guid.NewGuid(),ExpiresAtUtc=DateTime.UtcNow.AddMinutes(-1)})).StatusCode);
            var list=await alice.GetFromJsonAsync<JsonElement>($"/api/drift-policies/{id}/observations");Assert.True(list.GetProperty("items")[0].GetProperty("findings")[0].GetProperty("excepted").GetBoolean());
            live=new Dictionary<string,SchemaSnapshotObject>{{key,View(3)}};var second=await Check();Assert.NotEqual(fingerprint,second.GetProperty("findings")[0].GetProperty("fingerprint").GetString());Assert.False(second.GetProperty("findings")[0].GetProperty("excepted").GetBoolean());
            var oldRequest=new DriftPoliciesController.RemediationRequest(first.GetProperty("fingerprint").GetString()!,[key]);Assert.Equal(HttpStatusCode.Conflict,(await alice.PostAsJsonAsync($"/api/drift-policies/observations/{observation}/migration",oldRequest)).StatusCode);
            var secondId=second.GetProperty("id").GetGuid();var review=new DriftPoliciesController.RemediationRequest(second.GetProperty("fingerprint").GetString()!,[key]);Assert.Equal(HttpStatusCode.Forbidden,(await bob.PostAsJsonAsync($"/api/drift-policies/observations/{secondId}/migration",review)).StatusCode);
            response=await alice.PostAsJsonAsync($"/api/drift-policies/observations/{secondId}/migration",review);Assert.True(response.IsSuccessStatusCode,await response.Content.ReadAsStringAsync());var draft=await response.Content.ReadFromJsonAsync<JsonElement>();var file=draft.GetProperty("fileName").GetString()!;var sql=draft.GetProperty("content").GetString()!;Assert.Contains("CREATE OR ALTER VIEW",sql);
            (await alice.PostAsJsonAsync("/api/migrations",new SaveMigrationRequest(file,sql))).EnsureSuccessStatusCode();var script=await alice.GetFromJsonAsync<JsonElement>("/api/migrations/"+file);var freeze=new DriftPoliciesController.FreezeRemediationRequest(review,file,script.GetProperty("revision").GetString()!);
            live=new Dictionary<string,SchemaSnapshotObject>{{key,View(4)}};Assert.Equal(HttpStatusCode.Conflict,(await alice.PostAsJsonAsync($"/api/drift-policies/observations/{secondId}/release",freeze)).StatusCode);live=new Dictionary<string,SchemaSnapshotObject>{{key,View(3)}};
            response=await alice.PostAsJsonAsync($"/api/drift-policies/observations/{secondId}/release",freeze);Assert.True(response.IsSuccessStatusCode,await response.Content.ReadAsStringAsync());var release=(await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();var artifact=await alice.GetFromJsonAsync<JsonElement>($"/api/releases/{release}");Assert.Equal(key,artifact.GetProperty("document").GetProperty("schemaPreconditionKeys")[0].GetString());Assert.Contains(secondId.ToString(),artifact.GetProperty("document").GetProperty("sourceRevision").GetString());
            (await alice.PostAsJsonAsync($"/api/drift-policies/decisions/{decision.Id}/revoke",new{Id=Guid.NewGuid(),Reason="Variance no longer accepted"})).EnsureSuccessStatusCode();Assert.Equal(HttpStatusCode.Conflict,(await alice.DeleteAsync($"/api/schema-snapshots/{baseline.Id}")).StatusCode);
            (await alice.PutAsJsonAsync($"/api/drift-policies/{id}",save with{Name="New revision",Revision=revision})).EnsureSuccessStatusCode();list=await alice.GetFromJsonAsync<JsonElement>($"/api/drift-policies/{id}/observations");Assert.All(list.GetProperty("items").EnumerateArray(),o=>Assert.False(o.GetProperty("currentRevision").GetBoolean()));
            await using var check=database.CreateDbContext();Assert.Equal(2,await check.DriftObservations.CountAsync());var stored=await check.DriftObservations.FirstAsync();Assert.DoesNotContain("SELECT",stored.EncryptedLiveJson);check.Remove(stored);await Assert.ThrowsAsync<InvalidOperationException>(()=>check.SaveChangesAsync());
        }finally{await app.StopAsync();}
    }
}
