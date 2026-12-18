using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class ReferenceDataBatchTests
{
    private static ReferenceTableMetadata Metadata(string table,string[]? keys=null,params ReferenceDependency[] references)=>new("dbo",table,keys ?? ["Id"],references);
    private static ReferenceDependency Parent(string table)=>new("FK_Parent","dbo",table,"ParentId","Id");
    private static ReferenceTableCapture Capture(string table,ReferenceTableMetadata metadata)
    {
        var spec=new ReferenceTableSpec("dbo",table,["Id"],IdentityMode:"Preserve");
        ReferenceColumn[] columns=[new("Id","int",Identity:true),new("Value","nvarchar")];
        return new(spec,new(new(columns,[["1","new"],["2","insert"]]),new(columns,[["1","old"],["3","keep"]])),metadata,metadata);
    }

    [Fact]
    public void ResolvesCompositePrimaryKeysAndOrdersUsingDestinationDependencies()
    {
        var source=new[]{Metadata("Child",["Id","TenantId"]),Metadata("Parent")};
        var destination=new[]{Metadata("Child",["Id","TenantId"],Parent("Parent")),Metadata("Parent")};
        var specs=ReferenceDataService.ResolveTables(new(Guid.NewGuid(),Guid.NewGuid(),[new("dbo","Child"),new("dbo","Parent")]),source,destination);
        Assert.Equal(new[]{"Parent","Child"},specs.Select(s=>s.Table));
        Assert.Equal(new[]{"Id","TenantId"},specs[1].Keys);
        Assert.All(specs,s=>Assert.Equal("Preserve",s.IdentityMode));
    }

    [Fact]
    public void MissingMismatchedOrDuplicateTableKeysAreRejected()
    {
        var request=new ReferenceBatchRequest(Guid.NewGuid(),Guid.NewGuid(),[new("dbo","Child")]);
        Assert.Throws<InvalidOperationException>(()=>ReferenceDataService.ResolveTables(request,[Metadata("Child",[])],[Metadata("Child",[])]));
        Assert.Throws<InvalidOperationException>(()=>ReferenceDataService.ResolveTables(request,[Metadata("Child")],[Metadata("Child",["Other"])]));
        Assert.Throws<InvalidOperationException>(()=>ReferenceDataService.ResolveTables(request,[Metadata("Child")],[]));
        Assert.Throws<InvalidOperationException>(()=>ReferenceDataService.ResolveTables(request with {Tables=[new("dbo","Child"),new("dbo","Child")]},[Metadata("Child")],[Metadata("Child")]));
    }

    [Fact]
    public void CyclesAndSelfReferencesFailWithoutDisablingConstraints()
    {
        ReferenceTableSpec[] specs=[new("dbo","Parent",["Id"]),new("dbo","Child",["Id"])];
        Assert.Throws<InvalidOperationException>(()=>ReferenceDataService.OrderTables(specs,[Metadata("Parent",null,Parent("Child")),Metadata("Child",null,Parent("Parent"))]));
        Assert.Throws<InvalidOperationException>(()=>ReferenceDataService.OrderTables([specs[0]],[Metadata("Parent",null,Parent("Parent"))]));
        Assert.Single(ReferenceDataService.OrderTables([specs[1]],[Metadata("Child",null,Parent("Unselected"))]));
    }

    [Fact]
    public void BatchRowIdsAreTableScopedAndOnlySelectedInsertsAndUpdatesAreScripted()
    {
        var parent=Capture("Parent",Metadata("Parent"));
        var child=Capture("Child",Metadata("Child",null,Parent("Parent")));
        var all=new[]{child,parent}.SelectMany(ReferenceDataService.BatchChanges).ToArray();
        Assert.Equal(4,all.Select(c=>c.Id).Distinct().Count());
        Assert.DoesNotContain(all,c=>c.Kind=="Delete");
        var draft=ReferenceDataService.BuildBatch([child,parent],all.Select(c=>c.Id).ToArray(),DateTime.UtcNow);
        var sections=MigrationParser.Sections(draft.Content);
        var up=draft.Content[sections.Up];var down=draft.Content[sections.Down!.Value];
        Assert.True(up.IndexOf("INSERT INTO [dbo].[Parent]",StringComparison.Ordinal)<up.IndexOf("INSERT INTO [dbo].[Child]",StringComparison.Ordinal));
        Assert.True(down.IndexOf("DELETE FROM [dbo].[Child]",StringComparison.Ordinal)<down.IndexOf("DELETE FROM [dbo].[Parent]",StringComparison.Ordinal));
        Assert.DoesNotContain("DELETE FROM",up);
        Assert.Contains("SET IDENTITY_INSERT [dbo].[Parent] ON",up);
        Assert.Equal(4,draft.ObjectCount);
        var one=ReferenceDataService.BuildBatch([child,parent],[ReferenceDataService.BatchChanges(child)[0].Id],DateTime.UtcNow);
        Assert.Equal(1,one.ObjectCount);Assert.DoesNotContain("INSERT INTO [dbo].[Parent]",one.Content);
        Assert.Throws<InvalidOperationException>(()=>ReferenceDataService.BuildBatch([child,parent],["stale"],DateTime.UtcNow));
        Assert.Throws<InvalidOperationException>(()=>ReferenceDataService.BuildBatch([child,parent],[],DateTime.UtcNow));
        Assert.NotEqual(ReferenceDataService.Fingerprint([child,parent]),ReferenceDataService.Fingerprint([child with {DestinationMetadata=Metadata("Child")},parent]));
    }

    [Fact]
    public void QueryScriptContainsForwardSqlAndAnAtomicTransactionOnly()
    {
        var table=Capture("Parent",Metadata("Parent"));
        var draft=ReferenceDataService.BuildBatch([table],ReferenceDataService.BatchChanges(table).Select(c=>c.Id).ToArray(),DateTime.UtcNow);
        var query=ReferenceDataService.QueryScript(draft.Content);
        Assert.Contains("BEGIN TRANSACTION;",query);Assert.Contains("COMMIT TRANSACTION;",query);Assert.Contains("ROLLBACK TRANSACTION;",query);
        Assert.DoesNotContain("+migrate",query);Assert.DoesNotContain("DELETE FROM",query);
    }

    [Fact]
    public async Task SqlServerCatalogBatchQueryAndRollbackRespectCompositeKeysAndForeignKeys()
    {
        var configured=Environment.GetEnvironmentVariable("SQLDEPLOY_TEST_SQL_CONNECTION");if(string.IsNullOrEmpty(configured))return;
        await using var source=await MigrationIntegritySqlTests.Database.CreateAsync(configured);
        await using var destination=await MigrationIntegritySqlTests.Database.CreateAsync(configured);
        const string schema="CREATE TABLE dbo.Parent(Id int IDENTITY PRIMARY KEY,Value nvarchar(50)); CREATE TABLE dbo.Child(TenantId int,Id int,ParentId int REFERENCES dbo.Parent(Id),Value nvarchar(50),PRIMARY KEY(TenantId,Id));";
        await source.ExecuteAsync(schema+" SET IDENTITY_INSERT dbo.Parent ON; INSERT dbo.Parent(Id,Value) VALUES(1,N'new'),(2,N'insert'); SET IDENTITY_INSERT dbo.Parent OFF; INSERT dbo.Child VALUES(7,1,1,N'new'),(7,2,2,N'insert');");
        await destination.ExecuteAsync(schema+" SET IDENTITY_INSERT dbo.Parent ON; INSERT dbo.Parent(Id,Value) VALUES(1,N'old'),(3,N'keep'); SET IDENTITY_INSERT dbo.Parent OFF; INSERT dbo.Child VALUES(7,1,1,N'old');");
        var request=new ReferenceBatchRequest(Guid.NewGuid(),Guid.NewGuid(),[new("dbo","Child"),new("dbo","Parent")]);
        var specs=ReferenceDataService.ResolveTables(request,await ReferenceDataService.CatalogAsync(source.ConnectionString),await ReferenceDataService.CatalogAsync(destination.ConnectionString));
        Assert.Equal(new[]{"TenantId","Id"},specs[1].Keys);
        var captures=await ReferenceDataService.ReadBatchAsync(source.ConnectionString,destination.ConnectionString,specs);
        var draft=ReferenceDataService.BuildBatch(captures,captures.SelectMany(ReferenceDataService.BatchChanges).Select(c=>c.Id).ToArray(),DateTime.UtcNow);
        await destination.ExecuteAsync(ReferenceDataService.QueryScript(draft.Content));
        Assert.Equal(1,await destination.ScalarAsync("SELECT COUNT(*) FROM dbo.Child WHERE TenantId=7 AND Id=2 AND ParentId=2"));
        Assert.Equal(1,await destination.ScalarAsync("SELECT COUNT(*) FROM dbo.Parent WHERE Id=3"));
        var sections=MigrationParser.Sections(draft.Content);
        await destination.ExecuteAsync("BEGIN TRANSACTION;"+draft.Content[sections.Down!.Value]+"COMMIT TRANSACTION;");
        Assert.Equal(1,await destination.ScalarAsync("SELECT COUNT(*) FROM dbo.Child WHERE Id=1 AND Value=N'old'"));
        Assert.Equal(0,await destination.ScalarAsync("SELECT COUNT(*) FROM dbo.Parent WHERE Id=2"));
        await destination.ExecuteAsync("UPDATE dbo.Parent SET Value=N'stale' WHERE Id=1");
        await Assert.ThrowsAsync<Microsoft.Data.SqlClient.SqlException>(()=>destination.ExecuteAsync(ReferenceDataService.QueryScript(draft.Content)));
        Assert.Equal(0,await destination.ScalarAsync("SELECT COUNT(*) FROM dbo.Parent WHERE Id=2"));
    }
}
