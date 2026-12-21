using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class SchemaPollingScriptingTests
{
    [Fact]
    public void DefaultExportOmitsMetadataWithoutChangingSqlExpressionsOrCapturedSchema()
    {
        var column = new SchemaSnapshotColumn("Text", "[Text] nvarchar(40) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL CONSTRAINT [DF_Text] DEFAULT (N'COLLATE Keep CONSTRAINT [DF_X] DEFAULT')", "DF_Text");
        var computed = new SchemaSnapshotColumn("Computed", "[Computed] AS ([Text] COLLATE Latin1_General_CI_AS) PERSISTED");
        var script = $"CREATE TABLE [dbo].[Example] (\n  {column.Definition},\n  {computed.Definition}\n);";
        var schema = new SchemaSnapshotObject("Table|dbo|Example", "dbo", "Example", "Table", script, script, [column, computed], [], [], [], []);
        var result = SchemaPollingScripting.Prepare(schema, new SchemaPollingOptions().Validate());
        Assert.Equal("[Text] nvarchar(40) NOT NULL DEFAULT (N'COLLATE Keep CONSTRAINT [DF_X] DEFAULT')", result.Columns![0].Definition);
        Assert.Null(result.Columns[0].DefaultConstraintName);
        Assert.Equal(computed.Definition, result.Columns[1].Definition);
        Assert.Contains(column.Definition, schema.CreateScript);
        Assert.Equal("DF_Text", schema.Columns![0].DefaultConstraintName);
        Assert.Contains(result.Columns[0].Definition, result.CreateScript);
        Assert.Contains(computed.Definition, result.CreateScript);
    }

    [Fact]
    public void ExportedTableScriptsKeepIndexIncludedColumnsAndFilters()
    {
        var column = new SchemaSnapshotColumn("Id", "[Id] int NOT NULL");
        var index = "NONCLUSTERED INDEX [IX_Example] ([Id] DESC) INCLUDE ([Text], [Other]) WHERE ([Id]>(0))";
        var schema = new SchemaSnapshotObject("Table|dbo|Example", "dbo", "Example", "Table", "", "", [column], [], [], [], [index]);
        var result = SchemaPollingScripting.Prepare(schema, new SchemaPollingOptions().Validate());
        Assert.Contains("CREATE NONCLUSTERED INDEX [IX_Example] ON [dbo].[Example] ([Id] DESC) INCLUDE ([Text], [Other]) WHERE ([Id]>(0));", result.CreateScript);
        Assert.Contains(index, result.Definition);
    }

    [Fact]
    public void OptionalMetadataRetainsNamesAndRestoresBracketedCollations()
    {
        var options = new SchemaPollingOptions(Comparison: SchemaPollingOptions.DefaultComparison with { IgnoreColumnCollation = false }, IgnoreDefaultConstraintNames: false).Validate();
        var sql = "[Message] nvarchar(50) COLLATE SQL_Latin1_General_CP1_CI_AS NULL CONSTRAINT [DF_Escaped]]Name] DEFAULT ('Success')";
        Assert.Equal(sql.Replace("COLLATE SQL_Latin1_General_CP1_CI_AS", "COLLATE [SQL_Latin1_General_CP1_CI_AS]"), SchemaPollingScripting.RewriteColumn(sql, options));
    }

    [Fact]
    public void CollationNamedColumnsCommentsAndLiteralsRemainIntact()
    {
        var sql = "[COLLATE] nvarchar(50) /* COLLATE Fake */ COLLATE [Latin1_General_CI_AS] NULL CONSTRAINT [DF]]Name] DEFAULT ('It''s COLLATE Fake')";
        var rewritten = SchemaPollingScripting.RewriteColumn(sql, new SchemaPollingOptions().Validate());
        Assert.Equal("[COLLATE] nvarchar(50) /* COLLATE Fake */ NULL DEFAULT ('It''s COLLATE Fake')", rewritten);
    }

    [Fact]
    public void IgnoringMetadataCannotHideChangesInsideSqlLiterals()
    {
        var options = SchemaPollingOptions.DefaultComparison with { IgnoreWhitespace = true, IgnoreComments = true, IgnoreCase = true, IgnoreIdentitySeed = true };
        Assert.True(SchemaPollingScripting.Equivalent("create view dbo.Test as\n select 'same' AS value; -- comment", "CREATE VIEW [dbo].[Test] AS SELECT 'same' AS Value;", options));
        Assert.False(SchemaPollingScripting.Equivalent("SELECT 'COLLATE First'", "SELECT 'COLLATE Second'", options));
        Assert.False(SchemaPollingScripting.Equivalent("SELECT 'IDENTITY(1,1)'", "SELECT 'IDENTITY(2,1)'", options));
    }
}
