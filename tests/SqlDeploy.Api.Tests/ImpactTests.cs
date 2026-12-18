using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SqlDeploy.Api.Controllers;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class ImpactGraphTests
{
    [Fact]
    public void TraversalRespectsDirectionDepthMissingRootsAndCycles()
    {
        var catalog = new ImpactCatalog([new("a","dbo","A","Table"),new("b","dbo","B","View"),new("c","dbo","C","View"),new("external","?","Other","Unknown",true,true)],
            [new("b","a","Expression"),new("c","b","Expression"),new("a","b","ForeignKey"),new("a","external","Synonym")],"AvailableApproximate","NotRequested",[]);
        Assert.Equal(new[]{"a","b"},ImpactGraphs.Build(catalog,["a"],1,"UsedBy").Nodes.Select(n=>n.Key));
        Assert.Equal(new[]{"a","b","external"},ImpactGraphs.Build(catalog,["a"],1,"DependsOn").Nodes.Select(n=>n.Key));
        var graph=ImpactGraphs.Build(catalog,["a","missing"],3,"Both");Assert.Equal(4,graph.Nodes.Length);Assert.Equal(new[]{"missing"},graph.MissingRoots);
        Assert.Single(ImpactGraphs.Build(catalog,["a"],0,"Both").Nodes);
        Assert.Throws<ArgumentException>(()=>ImpactGraphs.Build(catalog,["a"],4,"Both"));
        Assert.Throws<ArgumentException>(()=>ImpactGraphs.Build(catalog,["a","a"],1,"Both"));
    }
    [Fact]
    public void DenseGraphsAreBoundedAndIdentifyTruncation()
    {
        var nodes=Enumerable.Range(0,600).Select(i=>new ImpactNode(i.ToString(),"dbo",i.ToString(),"Table")).ToArray();
        var edges=nodes.Skip(1).Select(n=>new ImpactEdge(n.Key,"0","ForeignKey")).ToArray();
        var graph=ImpactGraphs.Build(new(nodes,edges,"Unavailable","PermissionUnavailable",[]),["0"],1,"UsedBy");Assert.Equal(500,graph.Nodes.Length);Assert.True(graph.Truncated);
    }
}

public sealed partial class WorkspaceHttpTests
{
    [Fact]
    public async Task ImpactReportsRequireQueryAndRemainPrivateEncryptedAndImmutable()
    {
        const string key="Table|dbo|Orders";bool? blocking=null;
        var capture=new ImpactCapture((_,include,_)=>{blocking=include;return Task.FromResult(new ImpactCaptureResult(new("fixture","app"),new([new(key,"dbo","Orders","Table",ApproximateRows:12,AllocatedBytes:8192),new("View|dbo|Summary","dbo","Summary","View")],[new("View|dbo|Summary",key,"Expression")],"AvailableApproximate","PermissionUnavailable",[])));});
        using var database=new TestAppDb();using var folder=new TempFolder();var crypto=TestAppDb.NewCrypto();await using var app=await StartApp(database,folder,crypto,impactCapture:capture);
        try{
            var address=app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();using var alice=new HttpClient{BaseAddress=new(address)};alice.DefaultRequestHeaders.Add("X-Test-User","Alice");using var bob=new HttpClient{BaseAddress=new(address)};bob.DefaultRequestHeaders.Add("X-Test-User","Bob");await bob.GetAsync("/api/workspace/session");
            var response=await alice.PostAsJsonAsync("/api/workspace/projects",new{name="Impact project"});response.EnsureSuccessStatusCode();var scope=(await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("workspaceId").GetString()!;alice.DefaultRequestHeaders.Add("X-SqlDeploy-Workspace",scope);
            var target=new Target{WorkspaceId=scope,Name="App",Environment="test"};await using(var seed=database.CreateDbContext()){seed.AddRange(target,new ConnectionProfile{WorkspaceId=scope,TargetId=target.Id,IsService=true,Purpose="ReadOnly",EncryptedSecret=crypto.Encrypt("Server=fixture;Database=app")});await seed.SaveChangesAsync();}
            (await alice.PutAsJsonAsync("/api/workspace/members",new{userName="Bob",role="Viewer"})).EnsureSuccessStatusCode();bob.DefaultRequestHeaders.Add("X-SqlDeploy-Workspace",scope);
            var request=new ImpactController.CaptureRequest(target.Id,[key],IncludeBlocking:true);
            Assert.Equal(HttpStatusCode.Forbidden,(await bob.PostAsJsonAsync("/api/impact",request)).StatusCode);
            response=await alice.PostAsJsonAsync("/api/impact",request);Assert.True(response.IsSuccessStatusCode,await response.Content.ReadAsStringAsync());var result=await response.Content.ReadFromJsonAsync<JsonElement>();var id=result.GetProperty("id").GetGuid();Assert.True(blocking);Assert.Equal(2,result.GetProperty("document").GetProperty("graph").GetProperty("nodes").GetArrayLength());Assert.Equal("PermissionUnavailable",result.GetProperty("document").GetProperty("blockingStatus").GetString());
            (await alice.PutAsJsonAsync("/api/workspace/members",new{userName="Bob",role="QueryUser"})).EnsureSuccessStatusCode();Assert.Equal(HttpStatusCode.NotFound,(await bob.GetAsync($"/api/impact/{id}")).StatusCode);Assert.Empty((await bob.GetFromJsonAsync<JsonElement>($"/api/impact?targetId={target.Id}")).GetProperty("items").EnumerateArray());
            (await alice.GetAsync($"/api/impact/{id}")).EnsureSuccessStatusCode();Assert.Equal(HttpStatusCode.BadRequest,(await alice.PostAsJsonAsync("/api/impact",request with{Depth=4})).StatusCode);
            await using(var check=database.CreateDbContext()){var stored=await check.ImpactReports.SingleAsync();Assert.DoesNotContain("Orders",stored.EncryptedContent);Assert.Equal(stored.Sha256,ReleaseService.Hash(crypto.Decrypt(stored.EncryptedContent)));check.Remove(stored);await Assert.ThrowsAsync<InvalidOperationException>(()=>check.SaveChangesAsync());}
            (await alice.PutAsJsonAsync("/api/environment-policies",new{environment="test",rules=new PolicyRules(ActionGrants:[])})).EnsureSuccessStatusCode();
            Assert.Equal(HttpStatusCode.Forbidden,(await alice.GetAsync($"/api/impact/{id}")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden,(await alice.PostAsJsonAsync("/api/impact",request)).StatusCode);
            await using(var move=database.CreateDbContext()){var moved=await move.Targets.SingleAsync(t=>t.Id==target.Id);moved.Environment="dev";await move.SaveChangesAsync();}
            Assert.Equal(HttpStatusCode.Forbidden,(await alice.GetAsync($"/api/impact/{id}")).StatusCode);
        }finally{await app.StopAsync();}
    }
}
