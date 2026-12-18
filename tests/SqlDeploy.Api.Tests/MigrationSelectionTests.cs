using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class MigrationSelectionTests
{
    [Fact]
    public void ApplyAllowsMissingHistoricalScriptsWithoutChangingHistory()
    {
        var migration=new Migration("0002","SELECT 2;","",[2],"0002_selected.sql");
        var history=new Dictionary<string,byte[]> { ["test.sql"]=[1], ["0002"]=[2] };
        MigrationRunner.ValidateIntegrity([migration],history,allowMissing:true);
        Assert.Equal(2,history.Count);
        Assert.Equal(new byte[]{1},history["test.sql"]);
    }

    [Fact]
    public void ApplyStillRejectsHashDriftInAvailableScripts()
    {
        var migration=new Migration("0001","SELECT 1;","",[1],"0001_first.sql");
        var history=new Dictionary<string,byte[]> { ["test.sql"]=[1], ["0001"]=[9] };
        var error=Assert.Throws<InvalidOperationException>(()=>MigrationRunner.ValidateIntegrity([migration],history,allowMissing:true));
        Assert.Contains("Drift detected for applied migration 0001",error.Message);
    }

    [Fact]
    public void RollbackStillRequiresMissingHistoricalScripts()
    {
        var error=Assert.Throws<InvalidOperationException>(()=>MigrationRunner.ValidateIntegrity([],new(){["test.sql"]=[1]}));
        Assert.Contains("Applied migration test.sql has no script",error.Message);
    }

    [Theory]
    [InlineData(DeployMode.Apply,false)]
    [InlineData(DeployMode.DryRunCompile,false)]
    [InlineData(DeployMode.DryRunTransaction,false)]
    [InlineData(DeployMode.Apply,true)]
    [InlineData(DeployMode.DryRunCompile,true)]
    [InlineData(DeployMode.DryRunTransaction,true)]
    public async Task PlanUsesOnlyTheSelectedSecondScriptAndRetainsOrphanedHistory(DeployMode mode,bool alreadyApplied)
    {
        using var factory=new TestAppDb();using var folder=new TempFolder();await using var db=factory.CreateDbContext();
        var crypto=TestAppDb.NewCrypto();var target=new Target {Name="QA",EncryptedConnectionString=crypto.Encrypt("Server=test;")};
        db.Targets.Add(target);await db.SaveChangesAsync();
        folder.Write("0001_first.sql","SELECT 1;");folder.Write("0002_selected.sql","SELECT 2;");
        var release=await ReleaseService.FreezeAsync(db,new(),folder.Migrations,new("Selected",["0002"]));await db.SaveChangesAsync();
        var selected=ReleaseService.Read(release).Migrations.Single(m=>m.Migration.Version=="0002").Migration;
        PlanHistory[] history=alreadyApplied ? [new("test.sql","01"),new("0002",Convert.ToHexString(selected.Sha256))] : [new("test.sql","01")];
        var planner=new DeploymentPlanner(crypto,(_,_)=>Task.FromResult(new PlanDatabaseState(new("test","app"),history)));
        var plan=DeploymentPlanner.Read(await planner.FreezeAsync(db,release,new(release.Id,mode,[target.Id]),[]));
        Assert.Equal(new[]{"0002"},plan.Versions);
        var planned=Assert.Single(plan.Targets);
        if(alreadyApplied)Assert.Empty(planned.Steps);
        else Assert.Equal("0002",Assert.Single(planned.Steps).Version);
        Assert.Equal(history,planned.History);
        DeploymentPlanner.ValidateState(planned,planned.Identity,history);
        Assert.Throws<InvalidOperationException>(()=>DeploymentPlanner.ValidateState(planned,planned.Identity,[]));
    }

    [Fact]
    public async Task RollbackPlanningStillRejectsOrphanedHistory()
    {
        using var factory=new TestAppDb();using var folder=new TempFolder();await using var db=factory.CreateDbContext();
        var crypto=TestAppDb.NewCrypto();var target=new Target {EncryptedConnectionString=crypto.Encrypt("Server=test;")};
        db.Targets.Add(target);await db.SaveChangesAsync();
        folder.Write("0001_first.sql","-- +migrate Up\nSELECT 1;\n-- +migrate Down\nSELECT -1;");
        var release=await ReleaseService.FreezeAsync(db,new(),folder.Migrations,new("Rollback"));await db.SaveChangesAsync();
        var planner=new DeploymentPlanner(crypto,(_,_)=>Task.FromResult(new PlanDatabaseState(new("test","app"),[new("test.sql","01")])));
        var error=await Assert.ThrowsAsync<InvalidOperationException>(()=>planner.FreezeAsync(db,release,new(release.Id,DeployMode.Rollback,[target.Id],"0000"),[]));
        Assert.Contains("test.sql has no script",error.Message);
    }
}
