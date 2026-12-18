using System.Text.Json;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class RolloutTemplateTests
{
    [Theory]
    [InlineData("Expand")][InlineData("Contract")][InlineData("Backfill")]
    public void GeneratedDraftsParseAndDeclareTheirRecoveryBoundaries(string kind)
    {
        var draft=MigrationTemplates.Build(new(kind,"0001","dbo","Orders","NewValue",KeyColumn:"Id",SourceColumn:"OldValue",BackfillId:Guid.NewGuid(),BatchSize:10));
        var parser=new TSql160Parser(true);parser.Parse(new StringReader(draft.Content),out var errors);Assert.Empty(errors);
        using var folder=new TempFolder();folder.Write(draft.FileName,draft.Content);var migration=Assert.Single(new MigrationParser().Load(folder.Migrations));
        Assert.NotEmpty(migration.UpSql);Assert.NotEmpty(draft.Warnings);
        if(kind=="Backfill"){
            Assert.Equal(MigrationTransactionMode.External,migration.TransactionMode);Assert.Empty(migration.DownSql);
            Assert.Contains("BEGIN TRANSACTION;",migration.UpSql);Assert.Contains("rows_changed=rows_changed+@changed",migration.UpSql);
            Assert.Contains("definition_hash<>@hash",migration.UpSql);Assert.Contains("d.[NewValue] IS NULL",migration.UpSql);
            Assert.Throws<InvalidOperationException>(()=>MigrationTransactionPolicy.Validate(migration,"Up",DryRunMode.TransactionSimulated));
        }else Assert.Equal(MigrationTransactionMode.Atomic,migration.TransactionMode);
        if(kind=="Contract")Assert.Empty(migration.DownSql);
    }
    [Theory]
    [InlineData("dbo; DROP TABLE x")][InlineData("x'-- +migrate Down")][InlineData("x] INTO y")][InlineData("a/b")]
    public void GeneratorRejectsUnsafeIdentifiers(string identifier)=>Assert.Throws<InvalidOperationException>(()=>MigrationTemplates.Build(new("Expand","0001",identifier,"T","C")));

    [Fact]
    public void SavedDefinitionsRejectDuplicateTargetsAndHashAllEditableMetadata()
    {
        var target=Guid.NewGuid();var definition=new RolloutDefinition(new("Release",["0001"],Parameters:[new("Limit","Int")]),DeployMode.Apply,[new("Dev",[target])]);
        RolloutTemplates.Validate(new("Template",definition));
        Assert.Throws<InvalidOperationException>(()=>RolloutTemplates.Validate(new("Template",definition with{Stages=[new("Dev",[target]),new("Prod",[target])]})));
        Assert.Throws<InvalidOperationException>(()=>RolloutTemplates.Validate(new("Template",definition with{Release=definition.Release with{Parameters=[new("Bad","Unsupported")]}})));
        var saved=new RolloutTemplate{Name="Template",DefinitionJson=JsonSerializer.Serialize(definition)};saved.Revision=RolloutTemplates.Hash(saved);Assert.Equal(DeployMode.Apply,RolloutTemplates.Read(saved).Mode);
        saved.Name="Renamed";Assert.Throws<InvalidOperationException>(()=>RolloutTemplates.Read(saved));
    }
    [Fact]
    public async Task RealSqlBackfillResumesCheckpointWithoutOverwritingExistingValues()
    {
        var configured=Environment.GetEnvironmentVariable("SQLDEPLOY_TEST_SQL_CONNECTION");if(string.IsNullOrEmpty(configured))return;
        await using var database=await MigrationIntegritySqlTests.Database.CreateAsync(configured);
        await database.ExecuteAsync("CREATE TABLE dbo.Items(Id int PRIMARY KEY,OldValue nvarchar(200),NewValue nvarchar(200));INSERT dbo.Items VALUES(-1,N'a',NULL),(2,N'b',N'preserve'),(3,N'c',NULL);");
        var request=new MigrationTemplateRequest("Backfill","0001","dbo","Items","NewValue",KeyColumn:"Id",SourceColumn:"OldValue",BackfillId:Guid.NewGuid(),BatchSize:1);
        var draft=MigrationTemplates.Build(request);using var folder=new TempFolder();folder.Write(draft.FileName,draft.Content);var migration=Assert.Single(new MigrationParser().Load(folder.Migrations));
        await database.ExecuteAsync(migration.UpSql);Assert.Equal(3,await database.ScalarAsync("SELECT COUNT(*) FROM dbo.Items WHERE NewValue IS NOT NULL"));
        Assert.Equal(1,await database.ScalarAsync("SELECT COUNT(*) FROM dbo.Items WHERE Id=2 AND NewValue=N'preserve'"));
        await database.ExecuteAsync("UPDATE dbo.__sql_deploy_backfills SET status=N'Running',last_key=-1,rows_changed=1;UPDATE dbo.Items SET NewValue=NULL WHERE Id=3;");
        await database.ExecuteAsync(migration.UpSql);Assert.Equal(1,await database.ScalarAsync("SELECT COUNT(*) FROM dbo.Items WHERE Id=3 AND NewValue=N'c'"));
        Assert.Equal(1,await database.ScalarAsync("SELECT COUNT(*) FROM dbo.__sql_deploy_backfills WHERE status=N'Completed' AND rows_changed=2"));
        var changed=MigrationTemplates.Build(request with{BatchSize=2});folder.Write(changed.FileName,changed.Content);var changedSql=Assert.Single(new MigrationParser().Load(folder.Migrations)).UpSql;
        await Assert.ThrowsAsync<Microsoft.Data.SqlClient.SqlException>(()=>database.ExecuteAsync(changedSql));
    }
}
