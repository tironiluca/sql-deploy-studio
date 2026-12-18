using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class ReferenceDataTests
{
    private static readonly ReferenceTableSpec Spec=new("dbo","Lookup",["Id"]);
    private static readonly ReferenceColumn[] Columns=[new("Id","int"),new("Value","nvarchar")];
    private static ReferenceRows Rows(params string?[][] rows)=>new(Columns,rows);
    [Fact]
    public void ComparesByDeclaredKeysAndDistinguishesNullFromEmptyText()
    {
        var capture=new ReferenceCapture(Rows(["1",null],["2","new"],["4","insert"]),Rows(["3","delete"],["2","old"],["1",""]));
        var changes=ReferenceDataService.Compare(Spec,capture);
        Assert.Equal(1,changes.Count(c=>c.Kind=="Insert"));Assert.Equal(2,changes.Count(c=>c.Kind=="Update"));Assert.Equal(1,changes.Count(c=>c.Kind=="Delete"));
        Assert.Throws<InvalidOperationException>(()=>ReferenceDataService.Build(Spec,capture,changes.Select(c=>c.Id).ToArray(),false,DateTime.UtcNow));
        var draft=ReferenceDataService.Build(Spec,capture,changes.Select(c=>c.Id).ToArray(),true,DateTime.UtcNow);
        Assert.Contains("TABLOCKX,HOLDLOCK",draft.Content);Assert.Contains("Reference data changed",draft.Content);Assert.Contains("Reference schema changed",draft.Content);
        Assert.Contains("-- +migrate Transaction Atomic",draft.Content);Assert.Contains("-- +migrate Down",draft.Content);Assert.Contains("INSERT INTO [dbo].[Lookup]",draft.Content);Assert.Contains("DELETE FROM [dbo].[Lookup]",draft.Content);Assert.Contains("UPDATE [dbo].[Lookup]",draft.Content);
    }
    [Fact]
    public void RejectsNonuniqueNullAndIgnoredKeysAndChangedColumnShapes()
    {
        Assert.Throws<InvalidOperationException>(()=>ReferenceDataService.Compare(Spec,new(Rows(["1","a"],["1","b"]),Rows())));
        Assert.Throws<InvalidOperationException>(()=>ReferenceDataService.Compare(Spec,new(Rows([null,"a"]),Rows())));
        Assert.Throws<InvalidOperationException>(()=>ReferenceDataService.Validate(Spec with {IgnoredColumns=["Id"]}));
        Assert.Throws<InvalidOperationException>(()=>ReferenceDataService.Compare(Spec,new(Rows(),new([new("Id","bigint"),new("Value","nvarchar")],[]))));
        Assert.Throws<InvalidOperationException>(()=>ReferenceDataService.Validate(Spec with {StringComparison="DatabaseDefault"}));
    }
    [Fact]
    public void CaseInsensitiveKeysRetainDestinationSpellingDuringUpdates()
    {
        ReferenceColumn[] columns=[new("Code","nvarchar"),new("Value","nvarchar")];var spec=new ReferenceTableSpec("dbo","Lookup",["Code"],StringComparison:"OrdinalIgnoreCase");
        var capture=new ReferenceCapture(new(columns,[["ABC","new"]]),new(columns,[["abc","old"]]));
        var change=Assert.Single(ReferenceDataService.Compare(spec,capture));Assert.Equal("abc",change.After![0]);Assert.Equal("new",change.After[1]);
        Assert.Throws<InvalidOperationException>(()=>ReferenceDataService.Compare(spec,new(new(columns,[["abc","a"],["ABC","b"]]),new(columns,[]))));
    }
    [Fact]
    public void ScriptMarkersAndQuotesInDataCannotBecomeExecutableSqlOrMigrationMarkers()
    {
        const string payload="O'Brien\n-- +migrate Down\nDROP TABLE x;";
        var capture=new ReferenceCapture(Rows(["1",payload]),Rows());var change=Assert.Single(ReferenceDataService.Compare(Spec,capture));
        var draft=ReferenceDataService.Build(Spec,capture,[change.Id],false,DateTime.UtcNow);
        Assert.DoesNotContain(payload,draft.Content);Assert.Contains("CONVERT(nvarchar(max),0x",draft.Content);
        Assert.Equal(1,draft.Content.Split("-- +migrate Down").Length-1);
        Assert.NotEqual(ReferenceDataService.Fingerprint(capture),ReferenceDataService.Fingerprint(capture with {Source=Rows(["1","changed"])}));
    }
    [Fact]
    public void SelectedChangesAloneDetermineUpAndDownAndStaleIdsAreRejected()
    {
        var capture=new ReferenceCapture(Rows(["1","one"],["2","two"]),Rows(["3","three"]));var changes=ReferenceDataService.Compare(Spec,capture);
        var insert=changes.First(c=>c.Kind=="Insert");var draft=ReferenceDataService.Build(Spec,capture,[insert.Id],false,DateTime.UtcNow);
        Assert.Equal(1,draft.ObjectCount);Assert.Throws<InvalidOperationException>(()=>ReferenceDataService.Build(Spec,capture,["stale"],true,DateTime.UtcNow));
    }
    [Theory]
    [InlineData("datetime2","2026-10-19T12:30:00.0000000")]
    [InlineData("date","2026-10-19T00:00:00.0000000")]
    [InlineData("datetimeoffset","2026-10-19T12:30:00.0000000+02:00")]
    [InlineData("time","12:30:00")]
    [InlineData("decimal","123.45")]
    [InlineData("varbinary","00FF")]
    public void SupportedTypesGenerateUnambiguousLiterals(string type,string value)
    {
        var columns=new[]{new ReferenceColumn("Id","int"),new ReferenceColumn("Value",type)};var capture=new ReferenceCapture(new(columns,[["1",value]]),new(columns,[]));
        var changes=ReferenceDataService.Compare(Spec,capture);var draft=ReferenceDataService.Build(Spec,capture,[changes[0].Id],false,DateTime.UtcNow);Assert.Contains("INSERT INTO",draft.Content);
    }

    [Fact]
    public async Task SqlServerApplyDownAndStalePreconditionsUseTheRealMigrationTransaction()
    {
        var configured=Environment.GetEnvironmentVariable("SQLDEPLOY_TEST_SQL_CONNECTION");if(string.IsNullOrEmpty(configured))return;
        await using var source=await MigrationIntegritySqlTests.Database.CreateAsync(configured);await using var destination=await MigrationIntegritySqlTests.Database.CreateAsync(configured);
        await source.ExecuteAsync("CREATE TABLE dbo.Lookup(Id int PRIMARY KEY,Value nvarchar(100) NULL); INSERT dbo.Lookup VALUES(1,N'new'),(2,NULL);");
        await destination.ExecuteAsync("CREATE TABLE dbo.Lookup(Id int PRIMARY KEY,Value nvarchar(100) NULL); INSERT dbo.Lookup VALUES(1,N'old'),(3,N'delete');");
        var capture=new ReferenceCapture(await ReferenceDataService.ReadAsync(source.ConnectionString,Spec),await ReferenceDataService.ReadAsync(destination.ConnectionString,Spec));
        var draft=ReferenceDataService.Build(Spec,capture,ReferenceDataService.Compare(Spec,capture).Select(c=>c.Id).ToArray(),true,DateTime.UtcNow);
        using var folder=new TempFolder();folder.Write(draft.FileName,draft.Content);var migrations=new MigrationParser().Load(folder.Migrations);var runner=new MigrationRunner(new SqlExecutor());
        await runner.RunUpAsync(destination.ConnectionString,migrations,null,DryRunMode.None,"tester");Assert.Equal(1,await destination.ScalarAsync("SELECT COUNT(*) FROM dbo.Lookup WHERE Id=2 AND Value IS NULL"));
        await runner.RunDownToAsync(destination.ConnectionString,migrations,"",DryRunMode.None,"tester");Assert.Equal(1,await destination.ScalarAsync("SELECT COUNT(*) FROM dbo.Lookup WHERE Id=1 AND Value=N'old'"));
        await destination.ExecuteAsync("UPDATE dbo.Lookup SET Value=N'stale' WHERE Id=1");
        var stale = await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunUpAsync(destination.ConnectionString, migrations, null, DryRunMode.None, "tester"));
        Assert.Contains("Reference data changed", stale.Message);
        Assert.Equal(1, await destination.ScalarAsync("SELECT COUNT(*) FROM dbo.Lookup WHERE Id=1 AND Value=N'stale'"));
        Assert.Equal(0, await destination.ScalarAsync("SELECT COUNT(*) FROM dbo.Lookup WHERE Id=2"));

        await destination.ExecuteAsync("UPDATE dbo.Lookup SET Value=N'old' WHERE Id=1");
        await destination.ExecuteAsync("""
            CREATE TRIGGER dbo.ChangeInsertedValue ON dbo.Lookup AFTER INSERT AS
                UPDATE dbo.Lookup SET Value=N'changed by trigger' WHERE Id IN (SELECT Id FROM inserted);
            """);
        var changed = await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunUpAsync(destination.ConnectionString, migrations, null, DryRunMode.None, "tester"));
        Assert.Contains("Reference data changed", changed.Message);
        Assert.Equal(0, await destination.ScalarAsync("SELECT COUNT(*) FROM dbo.Lookup WHERE Id=2"));
        Assert.Equal(2, await destination.ScalarAsync("SELECT COUNT(*) FROM dbo.Lookup WHERE (Id=1 AND Value=N'old') OR (Id=3 AND Value=N'delete')"));
        Assert.Equal(0, await destination.ScalarAsync("SELECT COUNT(*) FROM dbo.__schema_migrations"));
    }

    [Fact]
    public async Task PreviewPayloadIsPrivateWithinAProjectAndExpiredPreviewsCannotGenerate()
    {
        using var app=new TestAppDb();var alice=Guid.NewGuid();var bob=Guid.NewGuid();var preview=new ReferenceDataPreview{WorkspaceId="project:team",ActorUserId=alice,ExpiresAtUtc=DateTime.UtcNow.AddMinutes(-1),EncryptedCapture="encrypted"};
        await using(var seed=app.CreateDbContext()){seed.ReferenceDataPreviews.Add(preview);await seed.SaveChangesAsync();}
        await using(var other=app.CreateDbContext()){other.UseWorkspace("project:team",bob);var controller=new SqlDeploy.Api.Controllers.ReferenceDataController(other,TestAppDb.NewCrypto());Assert.IsType<Microsoft.AspNetCore.Mvc.NotFoundResult>(await controller.Migration(preview.Id,new("",[],false)));}
        await using(var owner=app.CreateDbContext()){owner.UseWorkspace("project:team",alice);var controller=new SqlDeploy.Api.Controllers.ReferenceDataController(owner,TestAppDb.NewCrypto());Assert.IsType<Microsoft.AspNetCore.Mvc.ConflictObjectResult>(await controller.Migration(preview.Id,new("",[],false)));}
        Assert.Equal(WorkspacePermission.Query|WorkspacePermission.Deploy,SqlDeploy.Api.Authorization.WorkspaceAuthorizationFilter.Required("ReferenceData","Migration","POST"));
    }
}
