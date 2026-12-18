using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SqlDeploy.Api.Authorization;
using SqlDeploy.Api.Controllers;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class OrphanedHistoryTests
{
    private static readonly DatabaseIdentity Identity=new("server","qa");
    private static AppliedMigrationRow Row(string version="test.sql")=>new(version,[1,2,3],new DateTime(2026,10,1,8,0,0,DateTimeKind.Utc),"tester");
    private static Migration File(string version)=>new(version,"SELECT 1;","",[1],version+"_file.sql");

    [Fact]
    public void PreviewContainsOnlyOrphansAndDeletionUsesOnlySelectedEntries()
    {
        var history=new[]{Row("0001"),Row("test.sql"),Row("another.sql")};
        var preview=OrphanedHistoryService.Preview(Identity,[File("0001")],history);
        Assert.Equal(new[]{"another.sql","test.sql"},preview.Select(e=>e.Version));
        var selected=preview.Single(e=>e.Version=="test.sql");
        Assert.Equal(new[]{"test.sql"},OrphanedHistoryService.ValidateSelection(preview,[new(selected.Version,selected.Revision)]));
        Assert.Equal("tester",selected.AppliedBy);
        Assert.Equal(history[1].AppliedAt,selected.AppliedAt);
    }

    [Theory]
    [InlineData("hash")]
    [InlineData("date")]
    [InlineData("user")]
    [InlineData("database")]
    [InlineData("server")]
    [InlineData("restored")]
    [InlineData("removed")]
    public void AChangedOrRestoredEntryCannotBeDeletedFromAnOldPreview(string change)
    {
        var row=Row();var old=Assert.Single(OrphanedHistoryService.Preview(Identity,[],[row]));
        var currentRow=change switch {"hash"=>row with {Hash=[9]},"date"=>row with {AppliedAt=row.AppliedAt!.Value.AddTicks(1)},"user"=>row with {AppliedBy="someone else"},_=>row};
        var identity=change switch {"database"=>Identity with {Database="other"},"server"=>Identity with {Server="other"},_=>Identity};
        var current=OrphanedHistoryService.Preview(identity,change=="restored"?[File(row.Version)]:[],change=="removed"?[]:[currentRow]);
        Assert.Throws<InvalidOperationException>(()=>OrphanedHistoryService.ValidateSelection(current,[new(old.Version,old.Revision)]));
    }

    [Fact]
    public void AnAvailableScriptCannotBePassedAsAnOrphan()
    {
        var preview=OrphanedHistoryService.Preview(Identity,[File("0001")],[Row("0001")]);
        Assert.Empty(preview);
        Assert.Throws<InvalidOperationException>(()=>OrphanedHistoryService.ValidateSelection(preview,[new("0001",new('a',64))]));
    }

    [Fact]
    public void EmptyDuplicateAndUnconfirmedRequestsAreRejected()
    {
        var target=Guid.NewGuid();var entry=new OrphanedHistorySelection("test.sql",new('a',64));
        Assert.Throws<InvalidOperationException>(()=>OrphanedHistoryService.ValidateRequest(new(target,[entry])));
        Assert.Throws<InvalidOperationException>(()=>OrphanedHistoryService.ValidateRequest(new(target,[],true)));
        Assert.Throws<InvalidOperationException>(()=>OrphanedHistoryService.ValidateRequest(new(target,[entry,entry],true)));
        Assert.Throws<InvalidOperationException>(()=>OrphanedHistoryService.ValidateRequest(new(target,[entry with {Revision="invalid"}],true)));
        OrphanedHistoryService.ValidateRequest(new(target,[entry],true));
    }

    [Theory]
    [InlineData("PreviewOrphanedHistory","GET")]
    [InlineData("DeleteOrphanedHistory","POST")]
    public void BothRoutesRequireQueryAndDeploy(string action,string method)
        =>Assert.Equal(WorkspacePermission.Query|WorkspacePermission.Deploy,WorkspaceAuthorizationFilter.Required("Fleet",action,method));

    [Fact]
    public async Task ControllerRejectsQueryOnlyAccessAndTargetsOutsideTheWorkspace()
    {
        using var factory=new TestAppDb();using var folder=new TempFolder();await using var db=factory.CreateDbContext();
        var target=new Target {WorkspaceId="user:"+Guid.NewGuid()};db.Targets.Add(target);await db.SaveChangesAsync();db.ChangeTracker.Clear();
        db.UseWorkspace("user:"+Guid.NewGuid(),Guid.NewGuid(),WorkspacePermission.Query);
        var controller=new FleetController(db,new(),null!,null!,null!,TestAppDb.NewCrypto(),new ConfigurationBuilder().Build(),new TestWebEnvironment(folder.Path));
        var request=new OrphanedHistoryRequest(target.Id,[new("test.sql",new('a',64))],true);
        Assert.IsType<ForbidResult>(await controller.PreviewOrphanedHistory(target.Id,default));
        Assert.IsType<ForbidResult>(await controller.DeleteOrphanedHistory(request,default));
        db.UseWorkspace(db.ActiveWorkspace!,db.ActorUserId,WorkspacePermission.All);
        Assert.IsType<NotFoundResult>(await controller.PreviewOrphanedHistory(target.Id,default));
        Assert.IsType<NotFoundResult>(await controller.DeleteOrphanedHistory(request,default));
        Assert.Empty(await db.AuditEvents.ToListAsync());
    }

    [Fact]
    public async Task UnconfirmedDeletionIsRejectedBeforeTargetAccess()
    {
        using var factory=new TestAppDb();using var folder=new TempFolder();await using var db=factory.CreateDbContext();
        var controller=new FleetController(db,new(),null!,null!,null!,TestAppDb.NewCrypto(),new ConfigurationBuilder().Build(),new TestWebEnvironment(folder.Path));
        Assert.IsType<BadRequestObjectResult>(await controller.DeleteOrphanedHistory(new(Guid.NewGuid(),[new("test.sql",new('a',64))]),default));
        Assert.Empty(await db.AuditEvents.ToListAsync());
    }

    [Fact]
    public async Task UnresolvedDeploymentsBlockHistoryDeletionBeforeTargetAccess()
    {
        using var factory=new TestAppDb();using var folder=new TempFolder();await using var db=factory.CreateDbContext();
        var target=new Target();db.Targets.Add(target);
        db.Deployments.Add(new Deployment {TargetIds=[target.Id],Status=DeploymentStatuses.PartiallyApplied});await db.SaveChangesAsync();
        var controller=new FleetController(db,new(),null!,null!,null!,TestAppDb.NewCrypto(),new ConfigurationBuilder().Build(),new TestWebEnvironment(folder.Path));
        Assert.IsType<ConflictObjectResult>(await controller.DeleteOrphanedHistory(new(target.Id,[new("test.sql",new('a',64))],true),default));
        Assert.Empty(await db.AuditEvents.ToListAsync());
    }

    [Fact]
    public async Task SqlDeletionIsAtomicAndRestoredScriptsBlockAnOldPreview()
    {
        var configured=Environment.GetEnvironmentVariable("SQLDEPLOY_TEST_SQL_CONNECTION");if(string.IsNullOrEmpty(configured))return;
        await using var database=await MigrationIntegritySqlTests.Database.CreateAsync(configured);using var folder=new TempFolder();
        await new MigrationRunner(new SqlExecutor()).EnsureHistoryTableAsync(database.ConnectionString);
        await database.ExecuteAsync("CREATE TABLE dbo.KeptData(Id int); INSERT dbo.KeptData VALUES(42); INSERT dbo.__schema_migrations(version,hash,applied_by) VALUES(N'test.sql',0x01,N'tester'),(N'keep.sql',0x02,N'tester');");
        var service=new OrphanedHistoryService(new ConfigurationBuilder().Build());var parser=new MigrationParser();
        var preview=await service.PreviewAsync(database.ConnectionString,parser.Load(folder.Migrations),default);
        var selected=preview.Single(e=>e.Version=="test.sql");
        folder.Write("test.sql","SELECT 1;");
        await Assert.ThrowsAsync<InvalidOperationException>(()=>service.DeleteAsync(database.ConnectionString,()=>parser.Load(folder.Migrations),[new(selected.Version,selected.Revision)],default));
        Assert.Equal(2,await database.ScalarAsync("SELECT COUNT(*) FROM dbo.__schema_migrations"));
        System.IO.File.Delete(Path.Combine(folder.Migrations,"test.sql"));
        await Assert.ThrowsAsync<InvalidOperationException>(()=>service.DeleteAsync(database.ConnectionString,()=>parser.Load(folder.Migrations),[new(selected.Version,selected.Revision),new("unknown",new('a',64))],default));
        Assert.Equal(2,await database.ScalarAsync("SELECT COUNT(*) FROM dbo.__schema_migrations"));
        Assert.Equal(new[]{"test.sql"},await service.DeleteAsync(database.ConnectionString,()=>parser.Load(folder.Migrations),[new(selected.Version,selected.Revision)],default));
        Assert.Equal(1,await database.ScalarAsync("SELECT COUNT(*) FROM dbo.__schema_migrations WHERE version=N'keep.sql'"));
        Assert.Equal(0,await database.ScalarAsync("SELECT COUNT(*) FROM dbo.__schema_migrations WHERE version=N'test.sql'"));
        Assert.Equal(42,await database.ScalarAsync("SELECT Id FROM dbo.KeptData"));
        using var factory=new TestAppDb();await using var app=factory.CreateDbContext();var crypto=TestAppDb.NewCrypto();
        var target=new Target {EncryptedConnectionString=crypto.Encrypt(database.ConnectionString)};app.Targets.Add(target);await app.SaveChangesAsync();
        var controller=new FleetController(app,new(),null!,null!,null!,crypto,new ConfigurationBuilder().Build(),new TestWebEnvironment(folder.Path));
        var keep=preview.Single(e=>e.Version=="keep.sql");
        Assert.IsType<OkObjectResult>(await controller.DeleteOrphanedHistory(new(target.Id,[new(keep.Version,keep.Revision)],true),default));
        var audit=await app.AuditEvents.SingleAsync();Assert.Equal("RequestDeleteOrphanedMigrationHistory",audit.Action);Assert.Equal($"{target.Id}/keep.sql",audit.ResourceId);
        Assert.Equal(0,await database.ScalarAsync("SELECT COUNT(*) FROM dbo.__schema_migrations"));
        Assert.Equal(42,await database.ScalarAsync("SELECT Id FROM dbo.KeptData"));
    }

    [Fact]
    public async Task SqlPreviewDoesNotCreateAHistoryTable()
    {
        var configured=Environment.GetEnvironmentVariable("SQLDEPLOY_TEST_SQL_CONNECTION");if(string.IsNullOrEmpty(configured))return;
        await using var database=await MigrationIntegritySqlTests.Database.CreateAsync(configured);
        Assert.Empty(await new OrphanedHistoryService(new ConfigurationBuilder().Build()).PreviewAsync(database.ConnectionString,[],default));
        Assert.Equal(0,await database.ScalarAsync("SELECT COUNT(*) FROM sys.tables WHERE name IN('__schema_migrations','__schema_migration_steps')"));
    }

    [Fact]
    public async Task SqlCleanupRespectsTheMigrationLockAndUnresolvedReceipts()
    {
        var configured=Environment.GetEnvironmentVariable("SQLDEPLOY_TEST_SQL_CONNECTION");if(string.IsNullOrEmpty(configured))return;
        await using var database=await MigrationIntegritySqlTests.Database.CreateAsync(configured);
        await new MigrationRunner(new SqlExecutor()).EnsureHistoryTableAsync(database.ConnectionString);
        await database.ExecuteAsync("INSERT dbo.__schema_migrations(version,hash,applied_by) VALUES(N'test.sql',0x01,N'tester');");
        var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{["Deployment:DatabaseLockTimeoutSeconds"]="1"}).Build();
        var service=new OrphanedHistoryService(config);var row=Assert.Single(await service.PreviewAsync(database.ConnectionString,[],default));
        OrphanedHistorySelection[] selected=[new(row.Version,row.Revision)];
        await using(var holder=new SqlConnection(database.ConnectionString)) {
            await holder.OpenAsync();await using var lease=await DatabaseWriteLock.AcquireAsync(holder,1,default);
            var error=await Assert.ThrowsAsync<InvalidOperationException>(()=>service.DeleteAsync(database.ConnectionString,()=>[],selected,default));
            Assert.Contains("lock",error.Message);
        }
        await database.ExecuteAsync(TargetMigrationJournal.Ensure+" INSERT dbo.__schema_migration_steps(step_id,operation_id,version,direction,migration_hash,script_hash,state) VALUES(NEWID(),NEWID(),N'test.sql','Up',0x01,0x02,'Running');");
        var unresolved=await Assert.ThrowsAsync<InvalidOperationException>(()=>service.DeleteAsync(database.ConnectionString,()=>[],selected,default));
        Assert.Contains("unresolved migration step",unresolved.Message);
        Assert.Equal(1,await database.ScalarAsync("SELECT COUNT(*) FROM dbo.__schema_migrations"));
    }
}
