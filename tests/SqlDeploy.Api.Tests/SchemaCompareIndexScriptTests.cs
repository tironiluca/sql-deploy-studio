using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

// The catalog text for an index has its key columns right after the name
// (NONCLUSTERED INDEX [x] ([c] ASC)); T-SQL needs the table first.
public sealed class SchemaCompareIndexScriptTests
{
    private static SchemaCompareService.TableParts Parts(params string[] indexes) =>
        new([new SchemaSnapshotColumn("Id", "[Id] int NOT NULL"), new SchemaSnapshotColumn("Code", "[Code] nvarchar(30) NULL")], [], [], [], indexes.ToList());

    private static SchemaSnapshotObject Table(SchemaCompareService.TableParts parts, string name = "Orders") =>
        new($"Table|app|{name}", "app", name, "Table", SchemaCompareService.TableDefinition("app", name, parts),
            SchemaCompareService.TableCreateScript("app", name, parts), parts.Columns, parts.Keys, parts.Checks, parts.ForeignKeys, parts.Indexes);

    private static Dictionary<string, SchemaSnapshotObject> Catalog(params SchemaSnapshotObject[] tables) =>
        tables.ToDictionary(table => table.Key, StringComparer.OrdinalIgnoreCase);

    private static string Update(SchemaSnapshotObject source, SchemaSnapshotObject destination, bool includeDrops = false) =>
        SchemaCompareService.BuildUpdateScript(Catalog(source), Catalog(destination), null, includeDrops, null);

    [Theory]
    [InlineData("NONCLUSTERED INDEX [IX_Orders_Code] ([Code] ASC)", "CREATE NONCLUSTERED INDEX [IX_Orders_Code] ON [app].[Orders] ([Code] ASC);")]
    [InlineData("UNIQUE NONCLUSTERED INDEX [UX_Orders_Code] ([Code] DESC, [Id] ASC) WHERE [Code] IS NOT NULL", "CREATE UNIQUE NONCLUSTERED INDEX [UX_Orders_Code] ON [app].[Orders] ([Code] DESC, [Id] ASC) WHERE [Code] IS NOT NULL;")]
    // A name may hold brackets, spaces and parentheses; only the first unescaped ] ends it.
    [InlineData("NONCLUSTERED INDEX [IX_a]] (b)] ([Code] ASC)", "CREATE NONCLUSTERED INDEX [IX_a]] (b)] ON [app].[Orders] ([Code] ASC);")]
    public void IndexStatementPutsTheTableBeforeTheColumns(string index, string expected) =>
        Assert.Equal(expected, SchemaCompareService.CreateIndexStatement("app", "Orders", index));

    [Fact]
    public void IndexStatementEscapesTheTableName() =>
        Assert.Equal("CREATE NONCLUSTERED INDEX [IX] ON [we]]ird].[or]]ders] ([Code] ASC);",
            SchemaCompareService.CreateIndexStatement("we]ird", "or]ders", "NONCLUSTERED INDEX [IX] ([Code] ASC)"));

    [Fact]
    public void TableCreateScriptWritesIndexesTableFirst()
    {
        var script = SchemaCompareService.TableCreateScript("app", "Orders", Parts("NONCLUSTERED INDEX [IX_Orders_Code] ([Code] ASC)"));
        Assert.EndsWith("\nCREATE NONCLUSTERED INDEX [IX_Orders_Code] ON [app].[Orders] ([Code] ASC);", script);
        Assert.DoesNotContain("([Code] ASC) ON", script);
    }

    [Fact]
    public void TableCreateScriptWithoutIndexesLeavesThemOut()
    {
        var script = SchemaCompareService.TableCreateScript("app", "Orders", Parts("NONCLUSTERED INDEX [IX_Orders_Code] ([Code] ASC)"), false, false);
        Assert.DoesNotContain("INDEX", script);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MissingIndexesOnExistingTablesAreCreatedWithoutRecreatingTheTable(bool includeDrops)
    {
        var source = Table(Parts("NONCLUSTERED INDEX [IX_a]] (b)] ([Code] DESC) INCLUDE ([Id])",
            "UNIQUE NONCLUSTERED INDEX [UX_Code] ([Code] DESC, [Id] ASC) WHERE [Code] IS NOT NULL"));
        var script = Update(source, Table(Parts()), includeDrops);

        Assert.Contains("CREATE NONCLUSTERED INDEX [IX_a]] (b)] ON [app].[Orders] ([Code] DESC) INCLUDE ([Id]);", script);
        Assert.Contains("CREATE UNIQUE NONCLUSTERED INDEX [UX_Code] ON [app].[Orders] ([Code] DESC, [Id] ASC) WHERE [Code] IS NOT NULL;", script);
        Assert.DoesNotContain("CREATE TABLE", script);
        Assert.DoesNotContain("DROP", script);
        new TSql160Parser(true).Parse(new StringReader(script), out var errors);
        Assert.Empty(errors);
    }

    [Fact]
    public void ANewColumnIsAddedBeforeItsIndex()
    {
        var destinationParts = Parts(); destinationParts.Columns.RemoveAt(1);
        var script = Update(Table(Parts("NONCLUSTERED INDEX [IX_Code] ([Code] ASC)")), Table(destinationParts));
        var add = script.IndexOf("ALTER TABLE [app].[Orders] ADD [Code] nvarchar(30) NULL;", StringComparison.Ordinal);
        var create = script.IndexOf("CREATE NONCLUSTERED INDEX [IX_Code] ON [app].[Orders] ([Code] ASC);", StringComparison.Ordinal);
        Assert.True(add >= 0 && create > add, script);
    }

    [Theory]
    [InlineData("NONCLUSTERED INDEX [IX_a]] (b)] ([Code] ASC)", false)]
    [InlineData("NONCLUSTERED INDEX [IX_a]] (b)] ([Id] DESC)", true)]
    [InlineData("NONCLUSTERED INDEX [ix_A]] (B)] ([Code] ASC)", true)]
    public void AnExistingIndexNameIsNeverCreatedAgainAndADifferingOneIsRebuiltInPlace(string existing, bool differs)
    {
        var sourceParts = Parts("NONCLUSTERED INDEX [IX_a]] (b)] ([Code] ASC)");
        sourceParts.Columns.Add(new("Note", "[Note] int NULL"));
        var script = Update(Table(sourceParts), Table(Parts(existing)), includeDrops: true);
        Assert.Contains("ADD [Note]", script);
        // A plain CREATE INDEX would clash with the name, and DROP INDEX would leave a gap: the index is replaced by one statement.
        Assert.DoesNotContain("\nCREATE NONCLUSTERED INDEX", script);
        Assert.DoesNotContain("DROP INDEX", script);
        Assert.Equal(differs, script.Contains("DROP_EXISTING = ON", StringComparison.Ordinal));
        // The bracketed name with its own brackets and parentheses survives both the literal and the identifier.
        if (differs) Assert.Contains("CREATE NONCLUSTERED INDEX [IX_a]]", script.Replace("N'", string.Empty));
    }

    [Theory]
    [InlineData("PRIMARY KEY CLUSTERED ([Id] ASC)")]
    [InlineData("UNIQUE NONCLUSTERED ([Code] ASC)")]
    public void KeyBackingIndexNamesAreAlsoReserved(string key)
    {
        var destinationParts = Parts(); destinationParts.Keys.Add($"CONSTRAINT [IX_Code] {key}");
        var script = Update(Table(Parts("NONCLUSTERED INDEX [IX_Code] ([Code] ASC)")), Table(destinationParts));
        Assert.DoesNotContain("CREATE NONCLUSTERED INDEX", script);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DestinationOnlyIndexesAreDroppedOnlyWhenEnabled(bool includeDrops)
    {
        var script = Update(Table(Parts()), Table(Parts("NONCLUSTERED INDEX [IX_Extra] ([Id] ASC)")), includeDrops);
        Assert.DoesNotContain("CREATE NONCLUSTERED INDEX", script);
        Assert.Equal(includeDrops, script.Contains("DROP INDEX [IX_Extra] ON [app].[Orders];", StringComparison.Ordinal));
    }

    [Fact]
    public void OnlySelectedTablesGetMissingIndexes()
    {
        var source = Catalog(Table(Parts("NONCLUSTERED INDEX [IX_Code] ([Code] ASC)")),
            Table(Parts("NONCLUSTERED INDEX [IX_Other] ([Code] ASC)"), "Other"));
        var destination = Catalog(Table(Parts()), Table(Parts(), "Other"));
        var script = SchemaCompareService.BuildUpdateScript(source, destination, ["Table|app|Orders"], false, null);
        Assert.Contains("CREATE NONCLUSTERED INDEX [IX_Code] ON [app].[Orders]", script);
        Assert.DoesNotContain("[Other]", script);
        Assert.DoesNotContain("IX_Other", script);
    }

    [Fact]
    public void SelectingATableDropsItsExtraIndexAndLeavesAnUnselectedProcedureAlone()
    {
        var orders = Table(Parts());
        var extraIndex = Table(Parts("NONCLUSTERED INDEX [IX_Extra] ([Code] ASC)"));
        const string definition = "CREATE PROCEDURE [app].[CopyOrder] AS SELECT 1;";
        var procedure = new SchemaSnapshotObject("StoredProcedure|app|CopyOrder", "app", "CopyOrder", "StoredProcedure", definition, definition);

        var script = SchemaCompareService.BuildUpdateScript(Catalog(orders), Catalog(extraIndex, procedure), [orders.Key], true, null);

        Assert.Contains("DROP INDEX [IX_Extra] ON [app].[Orders];", script);
        Assert.DoesNotContain("DROP PROCEDURE", script);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LegacySnapshotsDoNotAssumeWhichIndexesAreMissing(bool legacySource)
    {
        var source = Table(Parts("NONCLUSTERED INDEX [IX_Code] ([Code] ASC)"));
        var destination = Table(Parts());
        if (legacySource) source = source with { Indexes = null };
        else destination = destination with { Indexes = null };
        Assert.DoesNotContain("CREATE NONCLUSTERED INDEX", Update(source, destination));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CreatingASecondClusteredIndexRequiresReview(bool constraintBacked)
    {
        var destinationParts = Parts();
        if (constraintBacked) destinationParts.Keys.Add("CONSTRAINT [PK_Orders] PRIMARY KEY CLUSTERED ([Id] ASC)");
        else destinationParts.Indexes.Add("UNIQUE CLUSTERED INDEX [CX_Existing] ([Id] ASC)");
        var script = Update(Table(Parts("CLUSTERED INDEX [CX_Code] ([Code] ASC)")), Table(destinationParts));
        Assert.Contains("-- Review the existing clustered index before creating this index.\n-- CREATE CLUSTERED INDEX [CX_Code]", script);
    }

    [Fact]
    public void AClusteredIndexCanBeAddedToAHeap()
    {
        var script = Update(Table(Parts("CLUSTERED INDEX [CX_Code] ([Code] ASC)")), Table(Parts()));
        Assert.Contains("\nCREATE CLUSTERED INDEX [CX_Code] ON [app].[Orders] ([Code] ASC);", script);
    }

    [Theory]
    [InlineData(false, "([Code] ASC)")]
    [InlineData(true, "([Id] ASC) INCLUDE ([Code])")]
    [InlineData(false, "([Id] ASC) WHERE [Code] IS NOT NULL")]
    public void IndexesDependingOnReviewOnlyColumnChangesAlsoRequireReview(bool changedColumn, string columns)
    {
        var sourceParts = Parts($"NONCLUSTERED INDEX [IX_Deferred] {columns}", "NONCLUSTERED INDEX [IX_Id] ([Id] ASC)");
        var destinationParts = Parts();
        if (changedColumn) sourceParts.Columns[1] = new("Code", "[Code] nvarchar(60) NULL");
        else
        {
            destinationParts.Columns.RemoveAt(1);
            sourceParts.Columns[1] = new("Code", "[Code] nvarchar(30) NOT NULL");
        }
        var script = Update(Table(sourceParts), Table(destinationParts));
        Assert.Contains("-- Review column changes before creating this index.\n-- CREATE NONCLUSTERED INDEX [IX_Deferred]", script);
        Assert.Contains("\nCREATE NONCLUSTERED INDEX [IX_Id] ON [app].[Orders] ([Id] ASC);", script);
    }

    [Fact]
    public void MissingIndexesAreIncludedInMigrationDrafts()
    {
        var source = Table(Parts("NONCLUSTERED INDEX [IX_Code] ([Code] ASC)"));
        var draft = SchemaMigrationDraftBuilder.Build(Catalog(source), Catalog(Table(Parts())), null, false, null, null,
            "Dev", "Prod", "tester", DateTime.UtcNow, null, null);
        var upAndDown = draft.Content.Split("-- +migrate Down");
        Assert.Contains("\nCREATE NONCLUSTERED INDEX [IX_Code] ON [app].[Orders] ([Code] ASC);", upAndDown[0]);
        Assert.DoesNotContain("CREATE NONCLUSTERED INDEX", upAndDown[1]);
        Assert.Contains("DROP INDEX [IX_Code] ON [app].[Orders];", upAndDown[1]);
        Assert.DoesNotContain(draft.Warnings, warning => warning.Contains("Down script are comments only"));
    }

    // Opt in with SQLDEPLOY_TEST_SQL_CONNECTION. Creates and removes only its own
    // uniquely named databases, regardless of the configured connection's catalog.
    [Fact]
    public async Task ClonePlanAndTableScriptIndexesRunOnSqlServer()
    {
        var configured = Environment.GetEnvironmentVariable("SQLDEPLOY_TEST_SQL_CONNECTION");
        if (string.IsNullOrEmpty(configured)) return;
        var builder = new SqlConnectionStringBuilder(configured) { InitialCatalog = "master", Pooling = false };
        var suffix = Guid.NewGuid().ToString("N");
        var source = "SqlDeploy_IndexSrc_" + suffix;
        var clone = "SqlDeploy_IndexClone_" + suffix;
        var rebuilt = "SqlDeploy_IndexScript_" + suffix;
        await using var master = new SqlConnection(builder.ConnectionString); await master.OpenAsync();
        foreach (var database in new[] { source, clone, rebuilt }) await Execute(master, $"CREATE DATABASE [{database}];");
        try
        {
            string ConnectionTo(string database) { builder.InitialCatalog = database; return builder.ConnectionString; }
            await using (var connection = new SqlConnection(ConnectionTo(source)))
            {
                await connection.OpenAsync();
                await Execute(connection, """
                    CREATE TABLE dbo.Orders (Id int NOT NULL CONSTRAINT PK_Orders PRIMARY KEY, Code nvarchar(30) NULL, ParentId int NULL);
                    CREATE INDEX IX_Orders_Parent ON dbo.Orders(ParentId DESC) WHERE ParentId IS NOT NULL;
                    CREATE UNIQUE NONCLUSTERED INDEX [UX_Orders_Code (v2)] ON dbo.Orders(Code) WHERE Code IS NOT NULL;
                    """);
            }

            var plan = await new SchemaCompareService().BuildClonePlanAsync(ConnectionTo(source));
            Assert.Equal(2, plan.Indexes.Count);
            await using (var connection = new SqlConnection(ConnectionTo(clone)))
            {
                await connection.OpenAsync();
                foreach (var statement in plan.Tables.Concat(plan.Indexes)) await Execute(connection, statement);
                Assert.Equal("2", await Scalar(connection, "SELECT COUNT(*) FROM sys.indexes WHERE object_id = OBJECT_ID('dbo.Orders') AND name IN ('IX_Orders_Parent', 'UX_Orders_Code (v2)');"));
            }

            // The table's own stored script (what Git sync writes) is just as runnable.
            var captured = await SchemaCompareService.CaptureSchemaAsync(ConnectionTo(source), ["Table"]);
            await using (var connection = new SqlConnection(ConnectionTo(rebuilt)))
            {
                await connection.OpenAsync();
                foreach (var batch in SqlBatchSplitter.Split(captured["Table|dbo|Orders"].CreateScript)) await Execute(connection, batch);
                Assert.Equal("2", await Scalar(connection, "SELECT COUNT(*) FROM sys.indexes WHERE object_id = OBJECT_ID('dbo.Orders') AND name IN ('IX_Orders_Parent', 'UX_Orders_Code (v2)');"));

                // Comparing against an existing table must restore its missing indexes too.
                await Execute(connection, "DROP INDEX IX_Orders_Parent ON dbo.Orders; DROP INDEX [UX_Orders_Code (v2)] ON dbo.Orders;");
                var before = await SchemaCompareService.CaptureSchemaAsync(ConnectionTo(rebuilt), ["Table"]);
                var update = SchemaCompareService.BuildUpdateScript(captured, before, null, false, null);
                Assert.DoesNotContain("CREATE TABLE", update);
                Assert.Contains("CREATE NONCLUSTERED INDEX [IX_Orders_Parent] ON [dbo].[Orders]", update);
                Assert.Contains("CREATE UNIQUE NONCLUSTERED INDEX [UX_Orders_Code (v2)] ON [dbo].[Orders]", update);
                foreach (var batch in SqlBatchSplitter.Split(update)) await Execute(connection, batch);
                var after = await SchemaCompareService.CaptureSchemaAsync(ConnectionTo(rebuilt), ["Table"]);
                Assert.All(SchemaCompareService.Compare(captured, after, null), item => Assert.Equal("Identical", item.Status));
            }
        }
        finally
        {
            foreach (var database in new[] { source, clone, rebuilt })
                await Execute(master, $"ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}];");
        }
    }

    private static async Task Execute(SqlConnection connection, string sql)
    {
        await using var command = connection.CreateCommand(); command.CommandText = sql; command.CommandTimeout = 60;
        await command.ExecuteNonQueryAsync();
    }
    private static async Task<string> Scalar(SqlConnection connection, string sql)
    {
        await using var command = connection.CreateCommand(); command.CommandText = sql;
        return Convert.ToString(await command.ExecuteScalarAsync())!;
    }
}
