using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class DeploymentPlanTests
{
    [Fact]
    public async Task ReleaseSchemaExpectationsRejectChangedStateBeforePlanning()
    {
        using var factory=new TestAppDb();using var folder=new TempFolder();var crypto=TestAppDb.NewCrypto();await using var db=factory.CreateDbContext();var user=Guid.NewGuid();db.UseWorkspace("project:expected",user);
        var target=new Target();var profile=new ConnectionProfile{TargetId=target.Id,OwnerUserId=user,AllowBackgroundUse=true,EncryptedSecret=crypto.Encrypt("Server=test;")};db.AddRange(target,profile);await db.SaveChangesAsync();folder.Write("0001_expected.sql","SELECT 1;");
        const string key="View|dbo|V";var before=new SchemaSnapshotObject(key,"dbo","V","View","SELECT 1","CREATE VIEW dbo.V AS SELECT 1;");var after=before with{CreateScript="CREATE VIEW dbo.V AS SELECT 2;"};var expected=DeploymentPreflight.CompareScope([key],new Dictionary<string,SchemaSnapshotObject>{{key,before}});
        var release=await ReleaseService.FreezeAsync(db,new(),folder.Migrations,new("Expected schema",["0001"],SchemaPreconditionKeys:[key],ExpectedSchema:expected));await db.SaveChangesAsync();var state=new PlanDatabaseState(new("test","app"),[],Schema:DeploymentPreflight.CompareScope([key],new Dictionary<string,SchemaSnapshotObject>{{key,after}}));var planner=new DeploymentPlanner(crypto,(_,_)=>Task.FromResult(state));var bindings=await db.BindProfilesAsync([target.Id]);
        var error=await Assert.ThrowsAsync<InvalidOperationException>(()=>planner.FreezeAsync(db,release,new(release.Id,DeployMode.Apply,[target.Id]),bindings));Assert.Contains("frozen expectation",error.Message);
        state=state with{Schema=expected};var plan=await planner.FreezeAsync(db,release,new(release.Id,DeployMode.Apply,[target.Id]),bindings);Assert.Equal(expected,DeploymentPlanner.Read(plan).Targets.Single().SchemaPreconditions);
        Assert.DoesNotContain("ExpectedSchema",JsonSerializer.Serialize(new FreezeReleaseRequest("Legacy request",["0001"])));
    }
    [Fact]
    public async Task PlansFreezePendingStepsHistoryBindingsAndTypedValues()
    {
        using var factory=new TestAppDb();using var folder=new TempFolder();var crypto=TestAppDb.NewCrypto();
        await using var db=factory.CreateDbContext();var user=Guid.NewGuid();db.UseWorkspace("project:one",user);
        var target=new Target();var profile=new ConnectionProfile {TargetId=target.Id,OwnerUserId=user,AllowBackgroundUse=true,EncryptedSecret=crypto.Encrypt("Server=test;")};
        db.AddRange(target,profile);await db.SaveChangesAsync();
        var path=db.MigrationPath(folder.Path);Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path,"0001_first.sql"),"SELECT 1;");
        File.WriteAllText(Path.Combine(path,"0002_second.sql"),"SELECT @Id FROM {{Table}};");
        var release=await ReleaseService.FreezeAsync(db,new(),path,new("Typed",["0002"],Parameters:[new("Id","Int"),new("Table","NVarChar",Identifier:true)],Assertions:[new("empty","Post","SELECT @Id FROM {{Table}} WHERE 1=0","ZeroRows")]));await db.SaveChangesAsync();
        var first=ReleaseService.Read(release).Migrations[0].Migration;
        var history=new[]{new PlanHistory("0001",Convert.ToHexString(first.Sha256))};
        var state=new PlanDatabaseState(new("test","app"),history);
        var planner=new DeploymentPlanner(crypto,(_,_)=>Task.FromResult(state));
        var bindings=await db.BindProfilesAsync([target.Id]);
        var plan=await planner.FreezeAsync(db,release,new(release.Id,DeployMode.Apply,[target.Id],Parameters:new(){["Id"]=JsonSerializer.SerializeToElement(42),["Table"]=JsonSerializer.SerializeToElement("T]name")}),bindings);await db.SaveChangesAsync();
        var document=DeploymentPlanner.Read(plan);
        Assert.Equal("SELECT @Id FROM [T]]name] WHERE 1=0",Assert.Single(document.Assertions!).Sql);
        Assert.Equal("0002",Assert.Single(Assert.Single(document.Targets).Steps).Version);
        Assert.Equal(42,TypedSqlParameters.Create(Assert.Single(document.Parameters)).Value);
        Assert.Equal("SELECT @Id FROM [T]]name];",TypedSqlParameters.RenderIdentifiers("SELECT @Id FROM {{Table}};",document.Identifiers));
        var controller=new SqlDeploy.Api.Controllers.DeploymentsController(db,null!,new(),new TestWebEnvironment(folder.Path),planner:planner);
        var response=await controller.Create(new(DeployMode.Apply,[target.Id],[],null,ReleaseId:release.Id,Parameters:new(){["Id"]=JsonSerializer.SerializeToElement(42),["Table"]=JsonSerializer.SerializeToElement("T]name")}));
        Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(response);
        var created=await db.Deployments.SingleAsync();Assert.NotNull(created.PlanId);
        var preview=Assert.IsType<DeploymentApprovalPreviewView>(Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(await controller.Preview(created.Id)).Value);
        Assert.Contains("[T]]name]",Assert.Single(preview.Migrations).Sql);Assert.NotNull(preview.Plan);
        var deployment=new Deployment {PlanId=plan.Id,PlanSha256=plan.Sha256,ReleaseId=release.Id,ReleaseSha256=release.Sha256,Mode=DeployMode.Apply,Versions=["0002"],TargetIds=[target.Id],ProfileBindingsJson=JsonSerializer.Serialize(bindings)};
        DeploymentPlanner.ValidateBinding(plan,deployment);
        deployment.TargetIds=[Guid.NewGuid()];Assert.Throws<InvalidOperationException>(()=>DeploymentPlanner.ValidateBinding(plan,deployment));
        DeploymentPlanner.ValidateState(document.Targets[0],state.Identity,history);
        Assert.Throws<InvalidOperationException>(()=>DeploymentPlanner.ValidateState(document.Targets[0],new("other","app"),history));
        Assert.Throws<InvalidOperationException>(()=>DeploymentPlanner.ValidateState(document.Targets[0],state.Identity,[]));
        db.Entry(plan).Property(p=>p.ContentJson).CurrentValue="{}";
        await Assert.ThrowsAsync<InvalidOperationException>(()=>db.SaveChangesAsync());
    }

    [Fact]
    public void DataValuesStayParametersAndIdentifiersAreQuotedSeparately()
    {
        const string injection="'; DROP TABLE dbo.Users; --";
        var (values,identifiers)=TypedSqlParameters.Bind([new("Name","NVarChar"),new("Object","NVarChar",Identifier:true)],new(){["Name"]=JsonSerializer.SerializeToElement(injection),["Object"]=JsonSerializer.SerializeToElement("dbo.Users]; DROP TABLE x;--")});
        Assert.Equal(injection,TypedSqlParameters.Create(values[0]).Value);
        Assert.Equal("SELECT @Name FROM [dbo.Users]]; DROP TABLE x;--]",TypedSqlParameters.RenderIdentifiers("SELECT @Name FROM {{Object}}",identifiers));
        Assert.Throws<InvalidOperationException>(()=>TypedSqlParameters.RenderIdentifiers("SELECT {{missing}}",identifiers));
        Assert.Throws<InvalidOperationException>(()=>TypedSqlParameters.Bind([new("Id","Int")],new(){["Id"]=JsonSerializer.SerializeToElement(injection)}));
        Assert.Throws<InvalidOperationException>(()=>TypedSqlParameters.Bind([new("Id","Int")],new()));
    }

    [Fact]
    public async Task RollbackPlanRetainsHistoryOrderAndRejectsMissingDownScripts()
    {
        using var factory=new TestAppDb();using var folder=new TempFolder();var crypto=TestAppDb.NewCrypto();await using var db=factory.CreateDbContext();
        var target=new Target {EncryptedConnectionString=crypto.Encrypt("Server=test;")};db.Targets.Add(target);await db.SaveChangesAsync();
        folder.Write("0001_first.sql","-- +migrate Up\nSELECT 1\n-- +migrate Down\nSELECT -1");folder.Write("0002_second.sql","SELECT 2");
        var release=await ReleaseService.FreezeAsync(db,new(),folder.Migrations,new("Rollback"));await db.SaveChangesAsync();
        var history=ReleaseService.Read(release).Migrations.Select(m=>new PlanHistory(m.Migration.Version,Convert.ToHexString(m.Migration.Sha256))).ToArray();
        var planner=new DeploymentPlanner(crypto,(_,_)=>Task.FromResult(new PlanDatabaseState(new("test","app"),history)));
        await Assert.ThrowsAsync<InvalidOperationException>(()=>planner.FreezeAsync(db,release,new(release.Id,DeployMode.Rollback,[target.Id],"0000"),[]));
    }
}
