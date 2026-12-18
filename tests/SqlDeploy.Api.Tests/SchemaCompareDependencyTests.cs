using Microsoft.Data.SqlClient;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class SchemaCompareDependencyTests
{
    private static readonly SchemaCompareOptions Strict = new(false, false, false, false, "dbo", false);
    private static readonly SchemaCompareOptions Blocking = Strict with { BlockOnPossibleDataLoss = true };

    private static SchemaSnapshotObject Module(string type, string schema, string name, string sql) => new($"{type}|{schema}|{name}", schema, name, type, sql, sql);
    private static SchemaSnapshotObject Schema(string name) => new($"Schema||{name}", "", name, "Schema", $"SCHEMA [{name}] AUTHORIZATION [dbo]", $"CREATE SCHEMA [{name}] AUTHORIZATION [dbo];");
    private static SchemaSnapshotObject Table(string schema, string name, string[] columns, string[]? checks = null, string[]? foreignKeys = null)
    {
        var parts = new SchemaCompareService.TableParts(columns.Select(column => new SchemaSnapshotColumn(column[1..column.IndexOf(']')], column,
                column.Contains("CONSTRAINT [", StringComparison.Ordinal) ? column[(column.IndexOf("CONSTRAINT [", StringComparison.Ordinal) + 12)..column.IndexOf(']', column.IndexOf("CONSTRAINT [", StringComparison.Ordinal))] : null)).ToList(),
            [], (checks ?? []).ToList(), (foreignKeys ?? []).ToList(), []);
        return new($"Table|{schema}|{name}", schema, name, "Table", SchemaCompareService.TableDefinition(schema, name, parts), SchemaCompareService.TableCreateScript(schema, name, parts),
            parts.Columns, parts.Keys, parts.Checks, parts.ForeignKeys, parts.Indexes);
    }
    private static Dictionary<string, SchemaSnapshotObject> Catalog(params SchemaSnapshotObject[] items) => items.ToDictionary(item => item.Key, StringComparer.OrdinalIgnoreCase);
    private static UpdateScriptResult Build(Dictionary<string, SchemaSnapshotObject> source, Dictionary<string, SchemaSnapshotObject> destination, SchemaCompareOptions? options = null, string[]? keys = null)
        => SchemaCompareService.BuildUpdateScriptWithIssues(source, destination, keys, true, options ?? Strict);
    private static string[] Codes(UpdateScriptResult result, string severity) => result.Issues.Where(issue => issue.Severity == severity).Select(issue => issue.Code).ToArray();
    private static int At(string script, string text)
    {
        var index = script.IndexOf(text, StringComparison.Ordinal);
        Assert.True(index >= 0, $"'{text}' is not in the script:\n{script}");
        return index;
    }

    private const string ParentFk = "CONSTRAINT [FK_Child_Parent] FOREIGN KEY ([ParentId]) REFERENCES [dbo].[Parent] ([Id]) ON DELETE NO ACTION ON UPDATE NO ACTION";

    [Fact]
    public void ADroppedTableHasItsReferencingKeysDroppedByNameAndSweptAtRunTime()
    {
        var parent = Table("dbo", "Parent", ["[Id] int NOT NULL"]);
        var keeper = Table("dbo", "Keeper", ["[Id] int NOT NULL", "[ParentId] int NULL"], foreignKeys: ["CONSTRAINT [FK_Keeper_Parent] FOREIGN KEY ([ParentId]) REFERENCES [dbo].[Parent] ([Id]) ON DELETE NO ACTION ON UPDATE NO ACTION"]);
        var result = Build(Catalog(Table("dbo", "Keeper", ["[Id] int NOT NULL", "[ParentId] int NULL"])), Catalog(parent, keeper));

        var script = result.Script;
        // The known key is dropped by name, guarded so a second run does not stop there; the sweep catches the ones nobody saw.
        Assert.Contains("IF OBJECT_ID(N'[dbo].[FK_Keeper_Parent]', N'F') IS NOT NULL\n    ALTER TABLE [dbo].[Keeper] DROP CONSTRAINT [FK_Keeper_Parent];", script.Replace("\r\n", "\n"));
        Assert.True(At(script, "DROP CONSTRAINT [FK_Keeper_Parent]") < At(script, "FROM sys.foreign_keys WHERE referenced_object_id = OBJECT_ID(N'[dbo].[Parent]', N'U')"));
        Assert.True(At(script, "FROM sys.foreign_keys") < At(script, "DROP TABLE [dbo].[Parent];"));
        Assert.Contains(result.Issues, issue => issue is { Severity: "Info", Code: "foreign-key-dropped" } && issue.Message.Contains("[FK_Keeper_Parent]", StringComparison.Ordinal));
        Assert.Empty(Codes(result, "Blocked"));
    }

    [Fact]
    public void TheDataLossCheckIsOneBatchBeforeAnythingChanges()
    {
        var old = Table("dbo", "Old", ["[Id] int NOT NULL"]);
        var fresh = Table("dbo", "Fresh", ["[Id] int NOT NULL"]);
        var script = Build(Catalog(fresh), Catalog(old), Blocking).Script;

        var guard = At(script, "IF OBJECT_ID(N'[dbo].[Old]', N'U') IS NOT NULL AND EXISTS (SELECT TOP (1) 1 FROM [dbo].[Old])");
        Assert.Contains("THROW 50000, N'Rows were detected in [dbo].[Old]. The schema update is terminating because data loss might occur.', 1;", script);
        Assert.True(guard < At(script, "CREATE TABLE [dbo].[Fresh]") && guard < At(script, "DROP TABLE [dbo].[Old];"));
        Assert.True(At(script, "GO") > guard && At(script, "GO") < At(script, "-- Table [dbo].[Fresh] (create)"));

        Assert.DoesNotContain("Rows were detected", Build(Catalog(fresh), Catalog(old)).Script);
        // Nothing is dropped, so there is nothing to protect.
        Assert.DoesNotContain("Rows were detected", SchemaCompareService.BuildUpdateScript(Catalog(fresh), Catalog(old), null, false, Blocking));
        Assert.Contains(Build(Catalog(fresh), Catalog(old), Blocking).Issues, issue => issue.Code == "data-loss-check");
    }

    [Fact]
    public void AViewBoundToADroppedTableBlocksTheDropUnlessTheScriptRewritesIt()
    {
        var table = Table("dbo", "T", ["[Id] int NOT NULL"]);
        var bound = Module("View", "dbo", "vBound", "CREATE VIEW [dbo].[vBound] WITH SCHEMABINDING AS SELECT Id FROM [dbo].[T]");
        var loose = Module("View", "dbo", "vLoose", "CREATE VIEW [dbo].[vLoose] AS SELECT Id FROM [dbo].[T]");

        // Only the table is selected, so both views stay behind.
        var left = Build(Catalog(), Catalog(table, bound, loose), keys: [table.Key]);
        Assert.Equal(["schema-bound-dependent"], Codes(left, "Blocked"));
        Assert.Equal(["dependent-left-behind"], Codes(left, "Warning"));
        Assert.Contains("-- Blocked: View [dbo].[vBound] is bound to Table [dbo].[T] with SCHEMABINDING", left.Script);

        // Dropped along with the table, they go first and are no problem.
        var all = Build(Catalog(), Catalog(table, bound, loose));
        Assert.Empty(Codes(all, "Blocked")); Assert.Empty(Codes(all, "Warning"));

        // Rewritten by the script (its source version no longer reads the table), so nothing is left behind.
        var rewritten = Module("View", "dbo", "vBound", "CREATE VIEW [dbo].[vBound] AS SELECT 1 AS Id");
        var changed = Build(Catalog(rewritten), Catalog(table, bound), keys: [table.Key, bound.Key]);
        Assert.Empty(Codes(changed, "Blocked"));
    }

    [Fact]
    public void ATriggerGoesWithItsTableButNotWhenItIsOnAnotherTable()
    {
        var table = Table("dbo", "T", ["[Id] int NOT NULL"]);
        var other = Table("dbo", "Other", ["[Id] int NOT NULL"]);
        var own = Module("Trigger", "dbo", "trT", "CREATE TRIGGER [dbo].[trT] ON [dbo].[T] AFTER INSERT AS SET NOCOUNT ON");
        var foreign = Module("Trigger", "dbo", "trOther", "CREATE TRIGGER [dbo].[trOther] ON [dbo].[Other] AFTER INSERT AS INSERT [dbo].[T] (Id) SELECT Id FROM inserted");

        var result = Build(Catalog(other), Catalog(table, other, own, foreign), keys: [table.Key]);
        Assert.Equal(["dependent-left-behind"], Codes(result, "Warning"));
        Assert.Contains(result.Issues, issue => issue.Subject == "Trigger [dbo].[trOther]");
    }

    [Fact]
    public void ConstraintsAndColumnsThatUseADroppedObjectAreReported()
    {
        var function = Module("Function", "dbo", "fnTax", "CREATE FUNCTION [dbo].[fnTax]() RETURNS int AS BEGIN RETURN 5 END");
        var sequence = new SchemaSnapshotObject("Sequence|dbo|Seq", "dbo", "Seq", "Sequence", "SEQUENCE", "CREATE SEQUENCE [dbo].[Seq] AS int;");
        var type = new SchemaSnapshotObject("UserDefinedType|dbo|Code", "dbo", "Code", "UserDefinedType", "TYPE", "CREATE TYPE [dbo].[Code] FROM varchar(10) NOT NULL;");
        var today = Table("dbo", "T", ["[Id] int NOT NULL", "[Tax] int NOT NULL CONSTRAINT [DF_T_Tax] DEFAULT ([dbo].[fnTax]())", "[Next] int NOT NULL CONSTRAINT [DF_T_Next] DEFAULT (NEXT VALUE FOR [dbo].[Seq])",
            "[Total] AS ([dbo].[fnTax]() * [Id])", "[Ref] Code NULL"], ["CONSTRAINT [CK_T_Tax] CHECK ([dbo].[fnTax]()>(0))"]);
        var wanted = Table("dbo", "T", ["[Id] int NOT NULL", "[Tax] int NOT NULL CONSTRAINT [DF_T_Tax] DEFAULT ([dbo].[fnTax]())",
            "[Next] int NOT NULL CONSTRAINT [DF_T_Next] DEFAULT (NEXT VALUE FOR [dbo].[Seq])", "[Ref] varchar(10) NULL"]);

        var result = Build(Catalog(wanted), Catalog(function, sequence, type, today));
        Assert.Equal(["check-depends", "column-uses-type", "default-depends", "default-depends"], Codes(result, "Blocked").Order().ToArray());
        // The computed column is dropped by the table's own (executable) statements, so it is not in the way.
        Assert.DoesNotContain(result.Issues, issue => issue.Code == "computed-column-depends");
        Assert.Contains(result.Issues, issue => issue.Message.Contains("Default constraint [DF_T_Tax] on Table [dbo].[T] ([Tax]) uses Function [dbo].[fnTax]", StringComparison.Ordinal)
            && issue.Message.Contains("ALTER TABLE [dbo].[T] DROP CONSTRAINT [DF_T_Tax];", StringComparison.Ordinal));
        Assert.Contains("-- Blocked: Check constraint [CK_T_Tax] on Table [dbo].[T]", result.Script);

        // Defaults and a changed check are handled before drops, so they no longer block.
        var replaced = Table("dbo", "T", ["[Id] int NOT NULL", "[Tax] int NOT NULL", "[Next] int NOT NULL", "[Ref] varchar(10) NULL"], ["CONSTRAINT [CK_T_Tax] CHECK ([Tax]>(0))"]);
        Assert.Equal(["column-uses-type"], Codes(Build(Catalog(replaced), Catalog(function, sequence, type, today)), "Blocked"));
    }

    [Fact]
    public void ASchemaThatStillHoldsObjectsCannotBeDropped()
    {
        var schema = Schema("app");
        var table = Table("app", "T", ["[Id] int NOT NULL"]);
        Assert.Equal(["schema-not-empty"], Codes(Build(Catalog(), Catalog(schema, table), keys: [schema.Key]), "Blocked"));
        Assert.Empty(Codes(Build(Catalog(), Catalog(schema, table)), "Blocked"));
    }

    // Opt in with SQLDEPLOY_TEST_SQL_CONNECTION. Each scenario creates and drops its own uniquely named databases.
    // What the analysis reports must match what SQL Server then does with the script.
    public static TheoryData<string, string, string, string[]?, string[]> Scenarios => new()
    {
        { "a kept table references the dropped one", "CREATE TABLE dbo.Keeper (Id int NOT NULL PRIMARY KEY, ParentId int NULL);",
            "CREATE TABLE dbo.Parent (Id int NOT NULL PRIMARY KEY); CREATE TABLE dbo.Keeper (Id int NOT NULL PRIMARY KEY, ParentId int NULL CONSTRAINT FK_Keeper_Parent REFERENCES dbo.Parent(Id));", null, [] },
        { "two dropped tables reference each other", "SELECT 1;",
            "CREATE TABLE dbo.A (Id int NOT NULL PRIMARY KEY, BId int NULL); CREATE TABLE dbo.B (Id int NOT NULL PRIMARY KEY, AId int NULL CONSTRAINT FK_B_A REFERENCES dbo.A(Id)); ALTER TABLE dbo.A ADD CONSTRAINT FK_A_B FOREIGN KEY (BId) REFERENCES dbo.B(Id);", null, [] },
        { "a trigger goes with its table", "SELECT 1;",
            "CREATE TABLE dbo.T (Id int NOT NULL PRIMARY KEY);\nGO\nCREATE TRIGGER dbo.trT ON dbo.T AFTER INSERT AS SET NOCOUNT ON;", null, [] },
        { "a bound view is rewritten before its table goes", "CREATE VIEW dbo.vT AS SELECT 1 AS Id;",
            "CREATE TABLE dbo.T (Id int NOT NULL PRIMARY KEY);\nGO\nCREATE VIEW dbo.vT WITH SCHEMABINDING AS SELECT Id FROM dbo.T;", null, [] },
        { "a bound view is left behind", "SELECT 1;",
            "CREATE TABLE dbo.T (Id int NOT NULL PRIMARY KEY);\nGO\nCREATE VIEW dbo.vT WITH SCHEMABINDING AS SELECT Id FROM dbo.T;", new[] { "Table|dbo|T" }, new[] { "schema-bound-dependent" } },
        { "a default using the dropped function is removed", "CREATE TABLE dbo.T (Id int NOT NULL, Tax int NOT NULL);",
            "CREATE FUNCTION dbo.fnTax() RETURNS int AS BEGIN RETURN 5 END;\nGO\nCREATE TABLE dbo.T (Id int NOT NULL, Tax int NOT NULL CONSTRAINT DF_T_Tax DEFAULT (dbo.fnTax()));", null, [] },
        { "a check uses the dropped function", "CREATE TABLE dbo.T (Id int NOT NULL, Qty int NOT NULL);",
            "CREATE FUNCTION dbo.fnOk(@v int) RETURNS int WITH SCHEMABINDING AS BEGIN RETURN 1 END;\nGO\nCREATE TABLE dbo.T (Id int NOT NULL, Qty int NOT NULL, CONSTRAINT CK_T_Qty CHECK (dbo.fnOk(Qty) = 1));", null, new[] { "check-depends" } },
        { "a check using the dropped function is replaced", "CREATE TABLE dbo.T (Id int NOT NULL, Qty int NOT NULL, CONSTRAINT CK_T_Qty CHECK (Qty > 0));",
            "CREATE FUNCTION dbo.fnOk(@v int) RETURNS int WITH SCHEMABINDING AS BEGIN RETURN 1 END;\nGO\nCREATE TABLE dbo.T (Id int NOT NULL, Qty int NOT NULL, CONSTRAINT CK_T_Qty CHECK (dbo.fnOk(Qty) = 1));", null, [] },
        { "a computed column using the dropped function is dropped", "CREATE TABLE dbo.T (Id int NOT NULL, Qty int NOT NULL);",
            "CREATE FUNCTION dbo.fnTwice(@v int) RETURNS int WITH SCHEMABINDING AS BEGIN RETURN @v * 2 END;\nGO\nCREATE TABLE dbo.T (Id int NOT NULL, Qty int NOT NULL, Total AS dbo.fnTwice(Qty));", null, [] },
        { "a column is declared with the dropped type", "CREATE TABLE dbo.T (Id int NOT NULL, Code varchar(10) NULL);",
            "CREATE TYPE dbo.Code FROM varchar(10) NULL;\nGO\nCREATE TABLE dbo.T (Id int NOT NULL, Code dbo.Code NULL);", null, new[] { "column-uses-type" } },
        { "a default using the dropped sequence is replaced", "CREATE TABLE dbo.T (Id int NOT NULL, N int NOT NULL CONSTRAINT DF_T_N DEFAULT ((1)));",
            "CREATE SEQUENCE dbo.Seq AS int;\nGO\nCREATE TABLE dbo.T (Id int NOT NULL, N int NOT NULL CONSTRAINT DF_T_N DEFAULT (NEXT VALUE FOR dbo.Seq));", null, [] },
        { "a schema is dropped with what is in it", "SELECT 1;",
            "CREATE SCHEMA app;\nGO\nCREATE TABLE app.T (Id int NOT NULL PRIMARY KEY);", null, [] },
        { "a schema is dropped but its table stays", "SELECT 1;",
            "CREATE SCHEMA app;\nGO\nCREATE TABLE app.T (Id int NOT NULL PRIMARY KEY);", new[] { "Schema||app" }, new[] { "schema-not-empty" } },
    };

    [Theory]
    [MemberData(nameof(Scenarios))]
    public async Task TheAnalysisPredictsWhatSqlServerDoes(string name, string sourceSql, string destinationSql, string[]? keys, string[] expectedBlocked)
    {
        var configured = Environment.GetEnvironmentVariable("SQLDEPLOY_TEST_SQL_CONNECTION");
        if (string.IsNullOrEmpty(configured)) return;
        await using var databases = await TestDatabases.CreateAsync(configured, 2);
        await databases.RunAsync(0, sourceSql); await databases.RunAsync(1, destinationSql);

        var source = await SchemaCompareService.CaptureSchemaAsync(databases.Connection(0), null);
        var destination = await SchemaCompareService.CaptureSchemaAsync(databases.Connection(1), null);
        var result = SchemaCompareService.BuildUpdateScriptWithIssues(source, destination, keys, true, Strict);

        Assert.Equal(expectedBlocked.Order(), Codes(result, "Blocked").Order());
        if (expectedBlocked.Length == 0)
        {
            await databases.RunAsync(1, result.Script);
            var leftOver = SchemaCompareService.Compare(source, await SchemaCompareService.CaptureSchemaAsync(databases.Connection(1), null), Strict)
                .Count(item => item.Status is "DestinationOnly" or "SourceOnly");
            Assert.True(leftOver == 0, $"{name}: {leftOver} objects differ after the script ran:\n{result.Script}");
        }
        else await Assert.ThrowsAsync<SqlException>(() => databases.RunAsync(1, result.Script));
    }

    [Fact]
    public async Task AForeignKeyAddedAfterTheSchemaWasReadDoesNotStopTheDrop()
    {
        var configured = Environment.GetEnvironmentVariable("SQLDEPLOY_TEST_SQL_CONNECTION");
        if (string.IsNullOrEmpty(configured)) return;
        await using var databases = await TestDatabases.CreateAsync(configured, 2);
        await databases.RunAsync(0, "SELECT 1;");
        await databases.RunAsync(1, "CREATE TABLE dbo.Parent (Id int NOT NULL PRIMARY KEY, Name nvarchar(10) NULL); CREATE TABLE dbo.Late (Id int NOT NULL PRIMARY KEY, ParentId int NULL);");
        var source = await SchemaCompareService.CaptureSchemaAsync(databases.Connection(0), null);
        var destination = await SchemaCompareService.CaptureSchemaAsync(databases.Connection(1), null);
        // Somebody adds a key after the snapshot was taken: the compare never saw it, and the table still has to go.
        await databases.RunAsync(1, "ALTER TABLE dbo.Late ADD CONSTRAINT FK_Late_Parent FOREIGN KEY (ParentId) REFERENCES dbo.Parent(Id); INSERT dbo.Parent (Id) VALUES (1); INSERT dbo.Late VALUES (1, 1);");
        var script = SchemaCompareService.BuildUpdateScript(source, destination, [destination["Table|dbo|Parent"].Key], true, Strict);
        Assert.DoesNotContain("FK_Late_Parent", script);

        await databases.RunAsync(1, script);
        Assert.Equal("0", await databases.ScalarAsync(1, "SELECT COUNT(*) FROM sys.tables WHERE name = 'Parent';"));
        Assert.Equal("0", await databases.ScalarAsync(1, "SELECT COUNT(*) FROM sys.foreign_keys;"));
        Assert.Equal("1", await databases.ScalarAsync(1, "SELECT COUNT(*) FROM dbo.Late;"));
    }

    [Fact]
    public async Task TheDataLossCheckStopsTheScriptBeforeAnythingChangesAndLetsAnEmptyTableGo()
    {
        var configured = Environment.GetEnvironmentVariable("SQLDEPLOY_TEST_SQL_CONNECTION");
        if (string.IsNullOrEmpty(configured)) return;
        await using var databases = await TestDatabases.CreateAsync(configured, 2);
        await databases.RunAsync(0, "CREATE TABLE dbo.Fresh (Id int NOT NULL PRIMARY KEY);");
        await databases.RunAsync(1, "CREATE TABLE dbo.Old (Id int NOT NULL PRIMARY KEY); INSERT dbo.Old VALUES (1);");
        var source = await SchemaCompareService.CaptureSchemaAsync(databases.Connection(0), null);
        var destination = await SchemaCompareService.CaptureSchemaAsync(databases.Connection(1), null);
        var script = SchemaCompareService.BuildUpdateScript(source, destination, null, true, Blocking);

        var failure = await Assert.ThrowsAsync<SqlException>(() => databases.RunAsync(1, script));
        Assert.Contains("data loss might occur", failure.Message);
        // The check comes first, so the new table was not created and the old one is still there with its row.
        Assert.Equal("0", await databases.ScalarAsync(1, "SELECT COUNT(*) FROM sys.tables WHERE name = 'Fresh';"));
        Assert.Equal("1", await databases.ScalarAsync(1, "SELECT COUNT(*) FROM dbo.Old;"));

        await databases.RunAsync(1, "DELETE dbo.Old;");
        await databases.RunAsync(1, script);
        Assert.Equal("1", await databases.ScalarAsync(1, "SELECT COUNT(*) FROM sys.tables WHERE name = 'Fresh';"));
        Assert.Equal("0", await databases.ScalarAsync(1, "SELECT COUNT(*) FROM sys.tables WHERE name = 'Old';"));
    }

    // Creates uniquely named databases on the configured server and drops them when disposed.
    private sealed class TestDatabases : IAsyncDisposable
    {
        private readonly SqlConnectionStringBuilder _builder;
        private readonly string[] _names;
        private TestDatabases(SqlConnectionStringBuilder builder, string[] names) { _builder = builder; _names = names; }

        public static async Task<TestDatabases> CreateAsync(string configured, int count)
        {
            var builder = new SqlConnectionStringBuilder(configured) { InitialCatalog = "master", Pooling = false };
            var names = Enumerable.Range(0, count).Select(index => $"SqlDeploy_Dependencies_{index}_{Guid.NewGuid():N}").ToArray();
            await using var master = new SqlConnection(builder.ConnectionString); await master.OpenAsync();
            foreach (var name in names) await Execute(master, $"CREATE DATABASE [{name}];");
            return new TestDatabases(builder, names);
        }

        public string Connection(int index) => new SqlConnectionStringBuilder(_builder.ConnectionString) { InitialCatalog = _names[index] }.ConnectionString;

        public async Task RunAsync(int index, string script)
        {
            await using var connection = new SqlConnection(Connection(index)); await connection.OpenAsync();
            foreach (var batch in SqlBatchSplitter.Split(script)) await Execute(connection, batch);
        }

        public async Task<string?> ScalarAsync(int index, string sql)
        {
            await using var connection = new SqlConnection(Connection(index)); await connection.OpenAsync();
            await using var command = connection.CreateCommand(); command.CommandText = sql;
            return Convert.ToString(await command.ExecuteScalarAsync());
        }

        public async ValueTask DisposeAsync()
        {
            await using var master = new SqlConnection(_builder.ConnectionString); await master.OpenAsync();
            foreach (var name in _names) await Execute(master, $"ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}];");
        }

        private static async Task Execute(SqlConnection connection, string sql)
        {
            await using var command = connection.CreateCommand(); command.CommandText = sql; command.CommandTimeout = 60;
            await command.ExecuteNonQueryAsync();
        }
    }
}
