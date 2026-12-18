using Microsoft.Data.SqlClient;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class SchemaCompareColumnRenameTests
{
    private static readonly SchemaCompareOptions Strict = new(false, false, false, false, "dbo", false);

    private static SchemaSnapshotObject Table(string name, string[] columns, string[]? checks = null, string[]? indexes = null)
    {
        static string? DefaultName(string column) => column.Contains("CONSTRAINT [", StringComparison.Ordinal)
            ? column[(column.IndexOf("CONSTRAINT [", StringComparison.Ordinal) + 12)..column.IndexOf(']', column.IndexOf("CONSTRAINT [", StringComparison.Ordinal))] : null;
        var parts = new SchemaCompareService.TableParts(columns.Select(column => new SchemaSnapshotColumn(column[1..column.IndexOf(']')], column, DefaultName(column))).ToList(),
            ["CONSTRAINT [PK_" + name + "] PRIMARY KEY CLUSTERED ([Id] ASC)"], (checks ?? []).ToList(), [], (indexes ?? []).ToList());
        return new($"Table|dbo|{name}", "dbo", name, "Table", SchemaCompareService.TableDefinition("dbo", name, parts), SchemaCompareService.TableCreateScript("dbo", name, parts),
            parts.Columns, parts.Keys, parts.Checks, parts.ForeignKeys, parts.Indexes);
    }
    private static SchemaSnapshotObject Module(string type, string name, string sql) => new($"{type}|dbo|{name}", "dbo", name, type, sql, sql);
    private static Dictionary<string, SchemaSnapshotObject> Catalog(params SchemaSnapshotObject[] items) => items.ToDictionary(item => item.Key, StringComparer.OrdinalIgnoreCase);
    private static UpdateScriptResult Build(SchemaSnapshotObject source, SchemaSnapshotObject destination, bool includeDrops = false, SchemaCompareOptions? options = null)
        => SchemaCompareService.BuildUpdateScriptWithIssues(Catalog(source), Catalog(destination), null, includeDrops, options ?? Strict);

    private const string OldFlag = "[OldFlag] bit NOT NULL CONSTRAINT [DF_T_Flag] DEFAULT ((0))";
    private const string NewFlag = "[NewFlag] bit NOT NULL CONSTRAINT [DF_T_Flag] DEFAULT ((0))";

    [Fact]
    public void AColumnCarryingTheSameNamedDefaultUnderAnotherNameIsRenamedNotAdded()
    {
        var source = Table("T", ["[Id] int NOT NULL", NewFlag]);
        var destination = Table("T", ["[Id] int NOT NULL", OldFlag]);
        var result = Build(source, destination, includeDrops: true);

        Assert.Contains("EXEC sys.sp_rename N'[dbo].[T].[OldFlag]', N'NewFlag', N'COLUMN';", result.Script);
        Assert.Contains("IF COL_LENGTH(N'[dbo].[T]', N'OldFlag') IS NOT NULL AND COL_LENGTH(N'[dbo].[T]', N'NewFlag') IS NULL", result.Script);
        Assert.DoesNotContain("ADD [NewFlag]", result.Script);
        Assert.DoesNotContain("DROP COLUMN [OldFlag]", result.Script);
        var issue = Assert.Single(result.Issues, item => item.Code == "column-renamed");
        Assert.Equal("Warning", issue.Severity);
        Assert.Contains("[OldFlag]", issue.Message); Assert.Contains("[NewFlag]", issue.Message); Assert.Contains("[DF_T_Flag]", issue.Message);
        Assert.Contains("-- Warning: Column [OldFlag]", result.Script);
    }

    [Fact]
    public void NothingIsGuessedWithoutTheSharedConstraintOrWithADifferentDefinition()
    {
        var destination = Table("T", ["[Id] int NOT NULL", OldFlag]);
        // Another default name: the two columns share nothing but their shape, which is far too common to pair on.
        var differentName = Build(Table("T", ["[Id] int NOT NULL", "[NewFlag] bit NOT NULL CONSTRAINT [DF_T_New] DEFAULT ((0))"]), destination);
        Assert.DoesNotContain("sp_rename", differentName.Script);
        Assert.Contains("ALTER TABLE [dbo].[T] ADD [NewFlag] bit NOT NULL CONSTRAINT [DF_T_New] DEFAULT ((0));", differentName.Script);
        // The same name on a column of another type is a different column.
        var differentType = Build(Table("T", ["[Id] int NOT NULL", "[NewFlag] int NOT NULL CONSTRAINT [DF_T_Flag] DEFAULT ((0))"]), destination);
        Assert.DoesNotContain("sp_rename", differentType.Script);
        Assert.DoesNotContain(differentType.Issues, issue => issue.Code == "column-renamed");
        // A column that is still in the source cannot be the one that was renamed.
        var kept = Build(Table("T", ["[Id] int NOT NULL", OldFlag, NewFlag.Replace("DF_T_Flag", "DF_T_Other")]), destination);
        Assert.DoesNotContain("sp_rename", kept.Script);
    }

    [Fact]
    public void ANewColumnWhoseDefaultNameBelongsToAnotherObjectLetsSqlServerNameIt()
    {
        // The old column stays in the source, so this is not a rename - but the name is taken all the same.
        var source = Table("T", ["[Id] int NOT NULL", OldFlag, "[Extra] bit NOT NULL CONSTRAINT [DF_T_Flag] DEFAULT ((1))"]);
        var destination = Table("T", ["[Id] int NOT NULL", OldFlag]);
        var script = Build(source, destination).Script;

        Assert.DoesNotContain("sp_rename", script);
        Assert.Contains("-- The default constraint name [DF_T_Flag] is already used by another object in [dbo], so SQL Server names the default of [Extra].", script);
        Assert.Contains("ALTER TABLE [dbo].[T] ADD [Extra] bit NOT NULL DEFAULT ((1));", script);
    }

    [Fact]
    public void ARenamedColumnIsFollowedByTheKeysChecksAndIndexesThatUseIt()
    {
        var source = Table("T", ["[Id] int NOT NULL", NewFlag], ["CONSTRAINT [CK_T] CHECK ([NewFlag]>=(0))"], ["NONCLUSTERED INDEX [IX_T] ([NewFlag] ASC)"]);
        var destination = Table("T", ["[Id] int NOT NULL", OldFlag], ["CONSTRAINT [CK_T] CHECK ([OldFlag]>=(0))"], ["NONCLUSTERED INDEX [IX_T] ([OldFlag] ASC)"]);
        var script = Build(source, destination).Script;

        // sp_rename refuses a column a CHECK refers to, so the check is dropped and added again around the rename, in one transaction.
        Assert.Equal(1, System.Text.RegularExpressions.Regex.Matches(script, @"DROP CONSTRAINT \[CK_T\]").Count);
        Assert.Contains("EXEC sys.sp_rename N'[dbo].[T].[OldFlag]', N'NewFlag', N'COLUMN';", script);
        Assert.Contains("ADD CONSTRAINT [CK_T] CHECK ([NewFlag]>=(0))", script);
        Assert.True(script.IndexOf("DROP CONSTRAINT [CK_T]", StringComparison.Ordinal) < script.IndexOf("EXEC sys.sp_rename", StringComparison.Ordinal)
            && script.IndexOf("EXEC sys.sp_rename", StringComparison.Ordinal) < script.IndexOf("ADD CONSTRAINT [CK_T]", StringComparison.Ordinal));
        Assert.Contains("BEGIN TRY", script); Assert.Contains("ROLLBACK TRANSACTION", script);
        // The index follows the rename by itself, and the check is already in its new form, so neither is replaced or reviewed again.
        Assert.DoesNotContain("-- Review the existing index", script);
        Assert.Equal(1, System.Text.RegularExpressions.Regex.Matches(script, @"ADD CONSTRAINT \[CK_T\]").Count);
        Assert.DoesNotContain("CREATE ", script.Replace("CREATE OR ALTER", string.Empty));
    }

    [Fact]
    public void AComputedColumnThatUsesTheColumnTurnsTheRenameIntoAReviewStep()
    {
        var source = Table("T", ["[Id] int NOT NULL", NewFlag]);
        var destination = Table("T", ["[Id] int NOT NULL", OldFlag, "[Twice] AS (CONVERT(int, [OldFlag]) * 2)"]);
        var script = Build(source, destination).Script;

        Assert.Contains("-- Review: computed column [Twice] uses [OldFlag], which stops sp_rename.", script);
        Assert.Contains("-- EXEC sys.sp_rename N'[dbo].[T].[OldFlag]', N'NewFlag', N'COLUMN';", script);
        Assert.DoesNotContain("\nEXEC sys.sp_rename", script);
        Assert.DoesNotContain("ADD [NewFlag]", script);
    }

    [Fact]
    public void TheDownScriptOfAMigrationDraftRenamesTheColumnBack()
    {
        var source = Catalog(Table("T", ["[Id] int NOT NULL", NewFlag]));
        var destination = Catalog(Table("T", ["[Id] int NOT NULL", OldFlag]));
        var draft = SchemaMigrationDraftBuilder.Build(source, destination, null, false, Strict, null, "Dev", "QA", "tester", DateTime.UtcNow, null, null);
        var blocks = draft.Content.Split("-- +migrate Down");

        Assert.Contains("N'[dbo].[T].[OldFlag]', N'NewFlag', N'COLUMN'", blocks[0]);
        Assert.Contains("N'[dbo].[T].[NewFlag]', N'OldFlag', N'COLUMN'", blocks[1]);
        Assert.DoesNotContain("ADD [OldFlag]", blocks[1]);
        Assert.Contains(draft.Warnings, warning => warning.Contains("renamed", StringComparison.Ordinal));
    }

    [Fact]
    public void AnAliasTypeColumnIsNeverScriptedWithACollateClause()
    {
        const string alias = "[Description] t_description COLLATE SQL_Latin1_General_CP1_CI_AS NULL";
        const string plain = "[Name] nvarchar(40) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL";
        var added = Build(Table("T", ["[Id] int NOT NULL", plain, alias]), Table("T", ["[Id] int NOT NULL", plain])).Script;
        Assert.Contains("ALTER TABLE [dbo].[T] ADD [Description] t_description NULL;", added);

        var created = SchemaCompareService.BuildUpdateScript(Catalog(Table("T", ["[Id] int NOT NULL", plain, alias])), Catalog(), null, false, Strict);
        Assert.Contains("[Description] t_description NULL", created);
        // A system type keeps the collation it has.
        Assert.Contains("[Name] nvarchar(40) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL", created);
        Assert.DoesNotContain("t_description COLLATE", created);
    }

    [Theory]
    [InlineData("[A] int NOT NULL", false)]
    [InlineData("[A] nvarchar(10) COLLATE Latin1_General_CI_AS NULL", false)]
    [InlineData("[A] sysname NOT NULL", false)]
    [InlineData("[A] t_code COLLATE Latin1_General_CI_AS NULL", true)]
    [InlineData("[A] [t_code] NULL", true)]
    [InlineData("[A] AS ([B] * 2)", false)]
    public void OnlyAColumnWithANonSystemTypeIsAnAliasTypeColumn(string definition, bool expected) => Assert.Equal(expected, SchemaCompareSql.UsesAliasType(definition));

    [Fact]
    public void ARenamedModuleIsScriptedUnderItsRealNameAndComparesByIt()
    {
        // sp_rename leaves the old name in the stored text.
        var stale = Module("StoredProcedure", "Actual", "-- header\nCREATE PROCEDURE Old_Name\nAS SELECT 1");
        var script = SchemaCompareService.BuildUpdateScript(Catalog(stale), Catalog(Module("StoredProcedure", "Actual", "CREATE PROCEDURE Actual AS SELECT 0")), null, false, Strict);
        Assert.Contains("-- header\nCREATE OR ALTER PROCEDURE [dbo].[Actual]\nAS SELECT 1", script);
        Assert.DoesNotContain("Old_Name", script);

        foreach (var header in new[] { "CREATE PROCEDURE [dbo].[Actual]", "CREATE PROC dbo.Actual", "CREATE PROCEDURE Actual", "CREATE OR ALTER PROCEDURE [Actual]" })
            Assert.DoesNotContain("[dbo].[Actual]\n", SchemaCompareService.WithObjectName(Module("StoredProcedure", "Actual", header + "\nAS SELECT 1"), header + "\nAS SELECT 1").Replace(header, string.Empty), StringComparison.Ordinal);
        Assert.Equal("CREATE PROC dbo.Actual AS SELECT 1", SchemaCompareService.WithObjectName(Module("StoredProcedure", "Actual", "x"), "CREATE PROC dbo.Actual AS SELECT 1"));

        // Only the header name differs, so they are the same object.
        var real = Module("StoredProcedure", "Actual", "-- header\nCREATE PROCEDURE [Actual]\nAS SELECT 1");
        Assert.Equal("Identical", SchemaCompareService.Compare(Catalog(stale), Catalog(real), Strict).Single().Status);
        Assert.Equal("Different", SchemaCompareService.Compare(Catalog(stale), Catalog(real with { Definition = real.Definition.Replace("SELECT 1", "SELECT 2") }), Strict).Single().Status);
        // A view or function is named the same way; a table has no such header.
        Assert.Contains("CREATE OR ALTER VIEW [dbo].[V]", SchemaCompareService.BuildUpdateScript(Catalog(Module("View", "V", "CREATE VIEW Old AS SELECT 1 AS Id")), Catalog(), null, false, Strict));
        Assert.Contains("CREATE OR ALTER FUNCTION [dbo].[F]", SchemaCompareService.BuildUpdateScript(Catalog(Module("Function", "F", "CREATE FUNCTION Old() RETURNS int AS BEGIN RETURN 1 END")), Catalog(), null, false, Strict));
    }

    // Opt in with SQLDEPLOY_TEST_SQL_CONNECTION. Creates and drops only its own uniquely named databases.
    [Fact]
    public async Task TheRenameKeepsTheDataAndLeavesBothSidesIdentical()
    {
        var configured = Environment.GetEnvironmentVariable("SQLDEPLOY_TEST_SQL_CONNECTION");
        if (string.IsNullOrEmpty(configured)) return;
        var builder = new SqlConnectionStringBuilder(configured) { InitialCatalog = "master", Pooling = false };
        var database = "SqlDeploy_ColumnRename_" + Guid.NewGuid().ToString("N");
        await using var master = new SqlConnection(builder.ConnectionString); await master.OpenAsync();
        await Run(master, $"CREATE DATABASE [{database}];");
        try
        {
            builder.InitialCatalog = database;
            await using var connection = new SqlConnection(builder.ConnectionString); await connection.OpenAsync();
            // The destination, as QA had it: the default constraint and a check and index on the column keep their names when it is renamed.
            await Run(connection, "CREATE TYPE dbo.t_description FROM nvarchar(60) NULL;");
            await Run(connection, """
                CREATE TABLE dbo.T (Id int NOT NULL PRIMARY KEY, Description dbo.t_description NULL,
                    OldFlag bit NOT NULL CONSTRAINT DF_T_Flag DEFAULT (0), Other bit NOT NULL CONSTRAINT DF_T_Other DEFAULT (0),
                    CONSTRAINT CK_T CHECK (OldFlag >= 0));
                CREATE INDEX IX_T ON dbo.T (OldFlag);
                INSERT dbo.T (Id, OldFlag, Other) VALUES (1, 1, 0), (2, 0, 1);
                """);
            await Run(connection, "CREATE PROCEDURE dbo.Actual AS SELECT 0 AS Version;");
            var destination = await SchemaCompareService.CaptureSchemaAsync(builder.ConnectionString, null);

            // The source: the column renamed, one more column of the alias type added, and the procedure renamed in DEV.
            var current = destination["Table|dbo|T"];
            var description = current.Columns!.Single(column => column.Name == "Description");
            var columns = current.Columns!.Select(column => column.Name == "OldFlag"
                ? column with { Name = "NewFlag", Definition = column.Definition.Replace("[OldFlag]", "[NewFlag]") } : column)
                .Append(description with { Name = "Note", Definition = description.Definition.Replace("[Description]", "[Note]") }).ToArray();
            var wanted = current with
            {
                Columns = columns, Checks = current.Checks!.Select(check => check.Replace("[OldFlag]", "[NewFlag]")).ToArray(),
                Indexes = current.Indexes!.Select(index => index.Replace("[OldFlag]", "[NewFlag]")).ToArray()
            };
            var procedure = Module("StoredProcedure", "Actual", "CREATE PROCEDURE Old_Name AS SELECT 1 AS Version;");
            var source = new Dictionary<string, SchemaSnapshotObject>(destination) { [wanted.Key] = wanted, [procedure.Key] = procedure };
            // SQL Server keeps the comment line above each CREATE in the stored text and rewrites CREATE OR ALTER.
            var options = Strict with { IgnoreWhitespace = true, IgnoreComments = true, IgnoreCase = true, IgnoreIdentifierDelimiters = true };

            var result = SchemaCompareService.BuildUpdateScriptWithIssues(source, destination, null, false, options);
            foreach (var batch in SqlBatchSplitter.Split(result.Script)) await Run(connection, batch);

            Assert.Equal("Id,Description,NewFlag,Other,Note", await Scalar(connection, "SELECT STRING_AGG(name, ',') WITHIN GROUP (ORDER BY column_id) FROM sys.columns WHERE object_id = OBJECT_ID('dbo.T');"));
            Assert.Equal("1,0", await Scalar(connection, "SELECT STRING_AGG(CONVERT(varchar(1), NewFlag), ',') WITHIN GROUP (ORDER BY Id) FROM dbo.T;"));
            Assert.Equal("DF_T_Flag", await Scalar(connection, "SELECT dc.name FROM sys.default_constraints dc JOIN sys.columns c ON c.object_id = dc.parent_object_id AND c.column_id = dc.parent_column_id WHERE c.name = 'NewFlag';"));
            Assert.Equal("1", await Scalar(connection, "SELECT COUNT(*) FROM sys.index_columns ic JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id WHERE ic.object_id = OBJECT_ID('dbo.T') AND c.name = 'NewFlag' AND ic.index_id > 1;"));
            Assert.Equal("1", await Scalar(connection, "SELECT COUNT(*) FROM sys.procedures;"));
            Assert.All(SchemaCompareService.Compare(source, await SchemaCompareService.CaptureSchemaAsync(builder.ConnectionString, null), options),
                item => Assert.True(item.Status == "Identical", $"{item.Key} is {item.Status} after the script ran:\n{result.Script}"));

            // A script that only renames can be run again: the guard sees the column is already renamed and does nothing.
            await Run(connection, "CREATE TABLE dbo.U (Id int NOT NULL PRIMARY KEY, OldFlag bit NOT NULL CONSTRAINT DF_U_Flag DEFAULT (0), CONSTRAINT CK_U CHECK (OldFlag >= 0)); INSERT dbo.U VALUES (1, 1);");
            var before = (await SchemaCompareService.CaptureSchemaAsync(builder.ConnectionString, ["Table"]))["Table|dbo|U"];
            var renamed = before with
            {
                Columns = before.Columns!.Select(column => column.Name == "OldFlag" ? column with { Name = "NewFlag", Definition = column.Definition.Replace("[OldFlag]", "[NewFlag]") } : column).ToArray(),
                Checks = before.Checks!.Select(check => check.Replace("[OldFlag]", "[NewFlag]")).ToArray()
            };
            var renameOnly = SchemaCompareService.BuildUpdateScript(Catalog(renamed), Catalog(before), null, false, options);
            foreach (var batch in SqlBatchSplitter.Split(renameOnly)) await Run(connection, batch);
            foreach (var batch in SqlBatchSplitter.Split(renameOnly)) await Run(connection, batch);
            Assert.Equal("1", await Scalar(connection, "SELECT CONVERT(int, NewFlag) FROM dbo.U;"));
            Assert.Equal("1", await Scalar(connection, "SELECT COUNT(*) FROM sys.check_constraints WHERE name = 'CK_U' AND definition LIKE '%NewFlag%';"));
            Assert.Equal("0", await Scalar(connection, "SELECT @@TRANCOUNT;"));
        }
        finally
        {
            await Run(master, $"ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}];");
        }
    }

    private static async Task Run(SqlConnection connection, string sql)
    {
        await using var command = connection.CreateCommand(); command.CommandText = sql; command.CommandTimeout = 60;
        await command.ExecuteNonQueryAsync();
    }
    private static async Task<string?> Scalar(SqlConnection connection, string sql)
    {
        await using var command = connection.CreateCommand(); command.CommandText = sql;
        return Convert.ToString(await command.ExecuteScalarAsync());
    }
}
