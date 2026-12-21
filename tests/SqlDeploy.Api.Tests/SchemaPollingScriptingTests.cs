using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;
using SqlDatabase = SqlDeploy.Api.Tests.MigrationIntegritySqlTests.Database;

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
    public void TableTypeExportsKeepKeysChecksAndIndexesAfterRewrittenColumns()
    {
        var id = new SchemaSnapshotColumn("Id", "[Id] int NOT NULL");
        var code = new SchemaSnapshotColumn("Code", "[Code] nvarchar(10) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL DEFAULT (N'x')");
        string[] rest = ["PRIMARY KEY CLUSTERED ([Id] ASC)", "CHECK ([Id]>(0))", "INDEX [IX_Code] NONCLUSTERED ([Code] ASC) INCLUDE ([Id])"];
        var body = string.Join(",\n  ", new[] { id.Definition, code.Definition }.Concat(rest));
        var schema = new SchemaSnapshotObject("TableType|dbo|Rows", "dbo", "Rows", "TableType", $"TABLE TYPE [dbo].[Rows]\n  {body}", $"CREATE TYPE [dbo].[Rows] AS TABLE (\n  {body}\n);", [id, code]);

        var result = SchemaPollingScripting.Prepare(schema, new SchemaPollingOptions().Validate());

        var expected = string.Join(",\n  ", new[] { id.Definition, "[Code] nvarchar(10) NOT NULL DEFAULT (N'x')" }.Concat(rest));
        Assert.Equal($"CREATE TYPE [dbo].[Rows] AS TABLE (\n  {expected}\n);", result.CreateScript);
        Assert.Equal($"TABLE TYPE [dbo].[Rows]\n  {expected}", result.Definition);
        Assert.Equal("[Code] nvarchar(10) NOT NULL DEFAULT (N'x')", result.Columns![1].Definition);
    }

    [Fact]
    public void ATableTypeScriptOfAnotherShapeIsExportedAsCaptured()
    {
        var column = new SchemaSnapshotColumn("Code", "[Code] nvarchar(10) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL");
        var script = "CREATE TYPE [dbo].[Rows] AS TABLE ([Code] nvarchar(10) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL PRIMARY KEY);";
        var schema = new SchemaSnapshotObject("TableType|dbo|Rows", "dbo", "Rows", "TableType", script, script, [column]);
        Assert.Same(schema, SchemaPollingScripting.Prepare(schema, new SchemaPollingOptions().Validate()));
    }

    // Opt in with SQLDEPLOY_TEST_SQL_CONNECTION. Creates and drops only its own uniquely named database.
    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task ACapturedTableTypeExportsAndRecreatesWithItsConstraintsAndIndexes()
    {
        await using var database = await SqlDatabase.CreateAsync(SqlServerQualification.Connection);
        await database.ExecuteAsync("""
            CREATE TYPE dbo.Rows AS TABLE (
                Id int NOT NULL PRIMARY KEY,
                Code nvarchar(10) COLLATE Latin1_General_CI_AS NOT NULL DEFAULT (N'x'),
                Qty int NULL CHECK (Qty > 0),
                UNIQUE (Code),
                INDEX IX_Qty NONCLUSTERED (Qty DESC) INCLUDE (Code));
            """);
        var captured = (await SchemaCompareService.CaptureSchemaAsync(database.ConnectionString, ["TableType"]))["TableType|dbo|Rows"];

        var exported = SchemaPollingScripting.Prepare(captured, new SchemaPollingOptions().Validate());

        Assert.DoesNotContain("COLLATE", exported.CreateScript);
        Assert.Contains("PRIMARY KEY CLUSTERED ([Id] ASC)", exported.CreateScript);
        Assert.Contains("UNIQUE NONCLUSTERED ([Code] ASC)", exported.CreateScript);
        Assert.Contains("CHECK ([Qty]>(0))", exported.CreateScript);
        Assert.Contains("INDEX [IX_Qty] NONCLUSTERED ([Qty] DESC) INCLUDE ([Code])", exported.CreateScript);
        // The exported script is valid T-SQL and recreates the same type.
        await database.ExecuteAsync("DROP TYPE dbo.Rows;");
        await database.ExecuteAsync(exported.CreateScript);
        var recreated = (await SchemaCompareService.CaptureSchemaAsync(database.ConnectionString, ["TableType"]))["TableType|dbo|Rows"];
        Assert.Equal(exported.CreateScript, SchemaPollingScripting.Prepare(recreated, new SchemaPollingOptions().Validate()).CreateScript);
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
