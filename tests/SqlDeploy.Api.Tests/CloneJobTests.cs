using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class CloneJobTests
{
    [Theory]
    [InlineData("CREATE VIEW dbo.People AS SELECT Email FROM Production.dbo.People;")]
    [InlineData("CREATE PROCEDURE dbo.ReadPeople AS EXEC(N'SELECT * FROM Production.dbo.People');")]
    [InlineData("CREATE VIEW dbo.People AS SELECT * FROM OPENQUERY(RemoteServer,'SELECT Email FROM People');")]
    public void SandboxModulesCannotBypassMaskingThroughExternalOrDynamicReferences(string sql)=>Assert.Throws<InvalidOperationException>(()=>SandboxSchemaPolicy.Validate([sql],false));
    [Fact]
    public void LocalModulesStaySupportedAndSynonymsFailClosed() {
        SandboxSchemaPolicy.Validate(["CREATE VIEW dbo.V AS SELECT Id, Email FROM dbo.People;"],false);
        Assert.Throws<InvalidOperationException>(()=>SandboxSchemaPolicy.Validate([],true));
    }
    [Fact]
    public void SubsetsUseBoundValuesAndMasksReplaceTheSelectedSourceExpressions()
    {
        var metadata=new Dictionary<string,CloneColumn>(StringComparer.OrdinalIgnoreCase){["Id"]=new("Id","int",false,4),["Email"]=new("Email","nvarchar",true,200),["Notes"]=new("Notes","nvarchar",true,200)};
        var filter=new CloneRowFilter("dbo","T","Id","Greater","Int",JsonSerializer.SerializeToElement(10));
        var result=CloneCopyRules.Build(["Id","Email","Notes"],metadata,[filter],[new("dbo","T","Email","Hash"),new("dbo","T","Notes","Null")],new string('A',64));
        Assert.Equal(" WHERE [Id] > @cloneFilter0",result.Where);Assert.Equal(10,result.Parameters[0].Value);Assert.Contains("HASHBYTES('SHA2_256',@cloneMaskSalt",result.Columns);Assert.Contains("NULL AS [Notes]",result.Columns);Assert.Equal(32,((byte[])result.Parameters.Single(p=>p.ParameterName=="@cloneMaskSalt").Value).Length);
        var literal="x'; DROP DATABASE anything;--";var text=CloneCopyRules.Build(["Email"],metadata,[new("dbo","T","Email","Equal","NVarChar",JsonSerializer.SerializeToElement(literal))],[],new string('A',64));Assert.DoesNotContain(literal,text.Where);Assert.Equal(literal,text.Parameters.Single().Value);
        Assert.Throws<InvalidOperationException>(()=>CloneCopyRules.Build(["Id"],metadata,[],[new("dbo","T","Id","Null")],new string('A',64)));
        Assert.Throws<InvalidOperationException>(()=>CloneCopyRules.Build(["Email"],metadata,[],[new("dbo","T","Email","Zero")],new string('A',64)));
        Assert.Throws<InvalidOperationException>(()=>CloneCopyRules.Build(["Id"],metadata,[filter with{Type="NVarChar"}],[],new string('A',64)));
    }
    [Fact]
    public async Task ConcurrentClaimsHaveOneOwnerAndInterruptedJobsRemainQuarantined()
    {
        using var folder=new TempFolder();var options=new DbContextOptionsBuilder<AppDbContext>().UseSqlite("Data Source="+Path.Combine(folder.Path,"clone.db")).Options;
        var job=new CloneJob{ActiveDestinationKey="one",ExpiresAtUtc=DateTime.UtcNow.AddDays(1)};
        await using(var seed=new AppDbContext(options)){await seed.Database.EnsureCreatedAsync();seed.Add(job);await seed.SaveChangesAsync();}
        var claims=await Task.WhenAll(Enumerable.Range(0,5).Select(async _=>{await using var db=new AppDbContext(options);return await CloneJobWorker.ClaimAsync(db,DateTime.UtcNow);}));Assert.Single(claims,j=>j is not null);
        await using(var db=new AppDbContext(options)){Assert.Null(await CloneJobWorker.ClaimAsync(db,DateTime.UtcNow.AddMinutes(3)));var interrupted=await db.CloneJobs.SingleAsync();Assert.Equal("Quarantined",interrupted.Status);Assert.NotNull(interrupted.ActiveDestinationKey);Assert.Null(interrupted.ClaimNonce);}
    }
    [Fact]
    public async Task ExpiredReadySandboxesAreClaimedForCleanupAndFailedAuthorizationPreservesQuarantine()
    {
        using var factory=new TestAppDb();var job=new CloneJob{WorkspaceId="user:"+Guid.NewGuid(),ActorUserId=Guid.NewGuid(),Status="Ready",ActiveDestinationKey="one",ExpiresAtUtc=DateTime.UtcNow.AddMinutes(-1)};
        await using(var seed=factory.CreateDbContext()){seed.Add(job);await seed.SaveChangesAsync();}
        CloneJob claim;await using(var db=factory.CreateDbContext())claim=(await CloneJobWorker.ClaimAsync(db,DateTime.UtcNow))!;Assert.Equal("Cleaning",claim.Status);
        var crypto=TestAppDb.NewCrypto();var worker=new CloneJobWorker(factory,crypto,new DatabaseCloneService(new SchemaCompareService()),NullLogger<CloneJobWorker>.Instance);await worker.ExecuteJobAsync(claim,CancellationToken.None);
        await using var check=factory.CreateDbContext();var failed=await check.CloneJobs.SingleAsync();Assert.Equal("CleanupBlocked",failed.Status);Assert.Equal("one",failed.ActiveDestinationKey);Assert.Contains("verify ownership",failed.Phase);Assert.NotEmpty(await check.AuditEvents.ToArrayAsync());
    }
    [Fact]
    public void RulesRequireDisposableIsolationAndOnlySelectedTablesCanHaveMasks()
    {
        var request=new CreateCloneJobRequest(Guid.NewGuid(),Guid.NewGuid(),[new("dbo","T")],[],[],DateTime.UtcNow.AddDays(1),true);CloneCopyRules.Validate(request);
        Assert.Throws<InvalidOperationException>(()=>CloneCopyRules.Validate(request with{IsolatedDisposableDestination=false}));
        Assert.Throws<InvalidOperationException>(()=>CloneCopyRules.Validate(request with{Masks=[new("dbo","Other","Email","Redact")]}));
        Assert.NotEqual(CloneCopyRules.CreateSpec(request).MaskSalt,CloneCopyRules.CreateSpec(request).MaskSalt);
    }
    [Fact]
    public async Task SqlCloneMasksSubsetsValidatesAndRefusesCleanupWithoutItsOwnershipMarker()
    {
        var configured=Environment.GetEnvironmentVariable("SQLDEPLOY_TEST_SQL_CONNECTION");if(string.IsNullOrEmpty(configured))return;
        await using var source=await MigrationIntegritySqlTests.Database.CreateAsync(configured);await using var destination=await MigrationIntegritySqlTests.Database.CreateAsync(configured);
        await source.ExecuteAsync("ALTER DATABASE CURRENT SET ALLOW_SNAPSHOT_ISOLATION ON");
        await source.ExecuteAsync("CREATE TABLE dbo.People(Id int PRIMARY KEY,Email nvarchar(100));INSERT dbo.People VALUES(1,N'secret@example.invalid'),(2,N'other@example.invalid');");
        var request=new CreateCloneJobRequest(Guid.NewGuid(),Guid.NewGuid(),[new("dbo","People")],[new("dbo","People","Id","Equal","Int",JsonSerializer.SerializeToElement(1))],[new("dbo","People","Email","Redact")],DateTime.UtcNow.AddDays(1),true);
        var job=Guid.NewGuid();var result=await new DatabaseCloneService(new SchemaCompareService()).CloneAsync(source.ConnectionString,destination.ConnectionString,[("dbo","People")],CancellationToken.None,new(job,CloneCopyRules.CreateSpec(request)));
        Assert.Equal(1,result.RowCount);Assert.Equal(1,await destination.ScalarAsync("SELECT COUNT(*) FROM dbo.People WHERE Id=1 AND Email=N'X'"));Assert.Equal(1,await destination.ScalarAsync("SELECT COUNT(*) FROM dbo.__sql_deploy_sandbox"));
        var identity=await SandboxAccess.IdentityAsync(destination.ConnectionString);await Assert.ThrowsAsync<Microsoft.Data.SqlClient.SqlException>(()=>SandboxAccess.CleanupAsync(destination.ConnectionString,Guid.NewGuid(),identity,CancellationToken.None));
        Assert.Equal(1,await destination.ScalarAsync("SELECT COUNT(*) FROM dbo.People"));
    }
}
