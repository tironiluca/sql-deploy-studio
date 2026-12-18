using SqlDeploy.Api.Services;
using SqlDeploy.Api.Models;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class DeploymentPreflightTests
{
    [Fact]
    public void SchemaPreconditionsDetectScopedChangesAndIgnoreUnrelatedObjects()
    {
        const string key="Table|dbo|Chosen";
        var chosen=new SchemaSnapshotObject(key,"dbo","Chosen","Table","definition","CREATE TABLE dbo.Chosen(Id int);\r\n");
        var objects=new Dictionary<string,SchemaSnapshotObject>{{key,chosen}};
        var expected=DeploymentPreflight.CompareScope([key,"Table|dbo|Absent"],objects);
        objects.Add("Table|dbo|Unrelated",chosen with {Key="Table|dbo|Unrelated",Name="Unrelated",CreateScript="CREATE TABLE dbo.Unrelated(Id int);"});
        DeploymentPreflight.ValidateScope(expected,DeploymentPreflight.CompareScope([key,"Table|dbo|Absent"],objects));
        objects[key]=chosen with {CreateScript="CREATE TABLE dbo.Chosen(Id bigint);"};
        Assert.Throws<InvalidOperationException>(()=>DeploymentPreflight.ValidateScope(expected,DeploymentPreflight.CompareScope([key,"Table|dbo|Absent"],objects)));
        Assert.False(expected.Single(item=>item.Key.EndsWith("Absent")).Exists);
    }

    [Fact]
    public async Task InvalidPrerequisiteKindsAndSchemaScopesCannotEnterARelease()
    {
        using var factory=new TestAppDb();using var folder=new TempFolder();await using var db=factory.CreateDbContext();folder.Write("0001_one.sql","SELECT 1;");
        await Assert.ThrowsAsync<InvalidOperationException>(()=>ReleaseService.FreezeAsync(db,new(),folder.Migrations,new("Invalid",Prerequisites:[new("check","ExecuteSql","DROP TABLE x")])));
        await Assert.ThrowsAsync<InvalidOperationException>(()=>ReleaseService.FreezeAsync(db,new(),folder.Migrations,new("Invalid",SchemaPreconditionKeys:["Unknown|dbo|Table"])));
        var release=await ReleaseService.FreezeAsync(db,new(),folder.Migrations,new("Valid",Prerequisites:[new("read","Permission","dbo.Lookup","SELECT","OBJECT"),new("database","DatabaseName","Expected")],SchemaPreconditionKeys:["Table|dbo|Lookup"]));
        Assert.Equal(2,ReleaseService.Read(release).Prerequisites!.Length);
        Assert.Equal(new[]{"Table|dbo|Lookup"},ReleaseService.Read(release).SchemaPreconditionKeys);
    }
}
