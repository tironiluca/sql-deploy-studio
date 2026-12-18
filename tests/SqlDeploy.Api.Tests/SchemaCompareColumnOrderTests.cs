using Microsoft.Data.SqlClient;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class SchemaCompareColumnOrderTests
{
    private static readonly SchemaCompareOptions Strict = new(false, false, false, false, "dbo", false);
    private static readonly SchemaCompareOptions MatchOrder = Strict with { MatchSourceColumnOrder = true };

    private static SchemaSnapshotObject Table(string name, params string[] columns)
    {
        var parts = new SchemaCompareService.TableParts(columns.Select(column => new SchemaSnapshotColumn(column[1..column.IndexOf(']')], column)).ToList(),
            ["CONSTRAINT [PK_" + name + "] PRIMARY KEY CLUSTERED ([Id] ASC)"], [], [], []);
        return new($"Table|dbo|{name}", "dbo", name, "Table", SchemaCompareService.TableDefinition("dbo", name, parts), SchemaCompareService.TableCreateScript("dbo", name, parts),
            parts.Columns, parts.Keys, parts.Checks, parts.ForeignKeys, parts.Indexes);
    }
    private static Dictionary<string, SchemaSnapshotObject> Catalog(params SchemaSnapshotObject[] items) => items.ToDictionary(item => item.Key, StringComparer.OrdinalIgnoreCase);
    private static string Script(SchemaSnapshotObject source, SchemaSnapshotObject destination, SchemaCompareOptions options, bool includeDrops = false)
        => SchemaCompareService.BuildUpdateScript(Catalog(source), Catalog(destination), null, includeDrops, options);

    [Fact]
    public void ColumnOrderIsOnlyADifferenceWhenMatchingTheSourceOrder()
    {
        var source = Table("T", "[Id] int NOT NULL", "[Name] nvarchar(10) NULL", "[Note] nvarchar(10) NULL");
        var destination = Table("T", "[Id] int NOT NULL", "[Note] nvarchar(10) NULL", "[Name] nvarchar(10) NULL");

        Assert.Equal("Identical", SchemaCompareService.Compare(Catalog(source), Catalog(destination), Strict).Single().Status);
        Assert.DoesNotContain("-- Table", Script(source, destination, Strict));

        var different = SchemaCompareService.Compare(Catalog(source), Catalog(destination), MatchOrder).Single();
        Assert.Equal("Different", different.Status);
        Assert.True(different.CanGenerateUpdate);
        Assert.Equal("Identical", SchemaCompareService.Compare(Catalog(source), Catalog(source), MatchOrder).Single().Status);
        // The same order with different letter case is not a different order once case is ignored.
        var shouting = Table("T", "[ID] int NOT NULL", "[NAME] nvarchar(10) NULL", "[NOTE] nvarchar(10) NULL");
        Assert.Equal("Identical", SchemaCompareService.Compare(Catalog(shouting), Catalog(source), MatchOrder with { IgnoreCase = true }).Single().Status);
    }

    [Fact]
    public void AReorderedTableIsRebuiltInItsOwnBatchInSourceOrder()
    {
        var source = Table("T", "[Id] int NOT NULL", "[Name] nvarchar(10) NULL", "[Note] nvarchar(10) NULL");
        var destination = Table("T", "[Id] int NOT NULL", "[Note] nvarchar(10) NULL", "[Name] nvarchar(10) NULL");
        var script = Script(source, destination, MatchOrder);

        Assert.Contains("INSERT @desired (ordinal, name) VALUES (1, N'Id'), (2, N'Name'), (3, N'Note');", script);
        Assert.Contains("DECLARE @schema sysname = N'dbo', @table sysname = N'T';", script);
        // The rebuild declares variables and may stop its batch, so nothing else shares it.
        var rebuild = script.IndexOf("-- Rebuild [dbo].[T]", StringComparison.Ordinal);
        Assert.True(rebuild > 0);
        Assert.EndsWith("GO", script[..rebuild].TrimEnd());
        Assert.DoesNotContain("-- Rebuild", Script(source, destination, Strict));
    }

    [Fact]
    public void AColumnAddedInTheMiddleIsAddedThenTheTableIsRebuilt()
    {
        var source = Table("T", "[Id] int NOT NULL", "[Extra] int NULL", "[Name] nvarchar(10) NULL");
        var destination = Table("T", "[Id] int NOT NULL", "[Name] nvarchar(10) NULL");

        var script = Script(source, destination, MatchOrder);
        Assert.True(script.IndexOf("ALTER TABLE [dbo].[T] ADD [Extra] int NULL;", StringComparison.Ordinal) < script.IndexOf("-- Rebuild [dbo].[T]", StringComparison.Ordinal));
        Assert.Contains("VALUES (1, N'Id'), (2, N'Extra'), (3, N'Name');", script);

        var withoutPreference = Script(source, destination, Strict);
        Assert.Contains("ALTER TABLE [dbo].[T] ADD [Extra] int NULL;", withoutPreference);
        Assert.DoesNotContain("-- Rebuild", withoutPreference);
    }

    [Fact]
    public void AColumnThatStaysAReviewStepIsNotPartOfTheRebuild()
    {
        // NOT NULL without a default needs a data plan, so it is only a comment and cannot be ordered yet.
        var source = Table("T", "[Required] int NOT NULL", "[Id] int NOT NULL", "[Name] nvarchar(10) NULL");
        var destination = Table("T", "[Id] int NOT NULL", "[Name] nvarchar(10) NULL");
        var script = Script(source, destination, MatchOrder);
        Assert.Contains("-- Review data migration before adding: ALTER TABLE [dbo].[T] ADD [Required] int NOT NULL;", script);
        Assert.DoesNotContain("-- Rebuild", script);

        // With drops disabled, a column only the destination has is kept and goes last.
        var wanted = Table("T", "[Id] int NOT NULL", "[Name] nvarchar(10) NULL", "[Note] nvarchar(10) NULL");
        var current = Table("T", "[Note] nvarchar(10) NULL", "[Old] int NULL", "[Id] int NOT NULL", "[Name] nvarchar(10) NULL");
        Assert.Contains("VALUES (1, N'Id'), (2, N'Name'), (3, N'Note'), (4, N'Old');", Script(wanted, current, MatchOrder));
    }

    [Fact]
    public void AStoredColumnDropCopiesOnlyRetainedColumnsAndHonorsTheOrderAndDataLossOptions()
    {
        var source = Table("T", "[Id] int NOT NULL", "[A] int NOT NULL", "[B] int NOT NULL") with
        {
            Indexes = ["NONCLUSTERED INDEX [IX_B] ([B] ASC)"]
        };
        var destination = Table("T", "[Id] int NOT NULL", "[B] int NOT NULL", "[Old] bit NOT NULL", "[A] int NOT NULL") with
        {
            Indexes = ["NONCLUSTERED INDEX [IX_Filter] ([B] ASC) WHERE ([Old]=(1))", "NONCLUSTERED INDEX [IX_B] ([B] ASC)"]
        };
        Assert.DoesNotContain("INSERT @removed (name, isComputed)", Script(source, destination, Strict));

        var script = Script(source, destination, MatchOrder, includeDrops: true).Replace("''", "'");
        Assert.Contains("INSERT @desired (ordinal, name) VALUES (1, N'Id'), (2, N'A'), (3, N'B');", script);
        Assert.Contains("INSERT @removed (name, isComputed) VALUES (N'Old', 0);", script);
        Assert.Contains("INSERT @removedIndexes (name, filterDefinition) VALUES (N'IX_Filter', N'([Old]=(1))');", script);
        Assert.DoesNotContain("DROP INDEX [IX_B]", script);
        Assert.DoesNotContain("-- NONCLUSTERED INDEX [IX_Filter]", script);
        Assert.Contains("VALUES (1, N'Id'), (2, N'B'), (3, N'A');", Script(source, destination, Strict, includeDrops: true).Replace("''", "'"));

        var guarded = SqlBatchSplitter.Split(Script(source, destination, MatchOrder with { BlockOnPossibleDataLoss = true }, includeDrops: true));
        Assert.Contains("IF OBJECT_ID(N'[dbo].[T]', N'U') IS NOT NULL AND EXISTS", guarded[0]);
        Assert.Contains(guarded.Skip(1), batch => batch.Contains("DECLARE @blockColumnDataLoss bit = 1;"));
    }

    [Fact]
    public void ANewTableIsCreatedInSourceOrderWithoutARebuild()
    {
        var source = Table("T", "[Id] int NOT NULL", "[Name] nvarchar(10) NULL");
        var script = SchemaCompareService.BuildUpdateScript(Catalog(source), Catalog(), null, false, MatchOrder);
        Assert.Contains("CREATE TABLE [dbo].[T]", script);
        Assert.DoesNotContain("-- Rebuild", script);
    }

    [Theory]
    [InlineData("Id,Name,Note", "Id,Note,Name", "Id,Name,Note")]
    [InlineData("Id,Extra,Name", "Id,Name", "Id,Extra,Name")]
    [InlineData("Id,Name", "Old,Name,Id", "Id,Name,Old")]
    [InlineData("id,NAME", "Name,Id", "Id,Name")]
    public void TheDesiredOrderFollowsTheSourceThenKeepsDestinationOnlyColumns(string source, string current, string expected)
    {
        var names = current.Split(',').ToList();
        // Columns a statement adds are part of `current`; here every source column is assumed present.
        names.AddRange(source.Split(',').Where(name => !names.Contains(name, StringComparer.OrdinalIgnoreCase)));
        Assert.Equal(expected.Split(','), SchemaCompareService.DesiredColumnOrder(source.Split(','), names));
    }

    // Opt in with SQLDEPLOY_TEST_SQL_CONNECTION. Creates and drops only its own uniquely named database.
    [Fact]
    public async Task TheRebuildCarriesTriggersExtendedPropertiesAndPermissionsAndTheScriptEndsIdentical()
    {
        var configured = Environment.GetEnvironmentVariable("SQLDEPLOY_TEST_SQL_CONNECTION");
        if (string.IsNullOrEmpty(configured)) return;
        var builder = new SqlConnectionStringBuilder(configured) { InitialCatalog = "master", Pooling = false };
        var database = "SqlDeploy_ColumnOrder_" + Guid.NewGuid().ToString("N");
        await using var master = new SqlConnection(builder.ConnectionString); await master.OpenAsync();
        await Run(master, $"CREATE DATABASE [{database}];");
        try
        {
            builder.InitialCatalog = database;
            string Connection() => builder.ConnectionString;
            await using var connection = new SqlConnection(Connection()); await connection.OpenAsync();
            await Run(connection, """
                CREATE ROLE reporting;
                CREATE TABLE dbo.Orders (
                    Id int IDENTITY(1, 1) NOT NULL CONSTRAINT PK_Orders PRIMARY KEY,
                    Code nvarchar(20) NOT NULL CONSTRAINT DF_Orders_Code DEFAULT (N'new'),
                    Qty int NOT NULL);
                CREATE TABLE dbo.Child (Id int NOT NULL PRIMARY KEY, OrderId int NOT NULL CONSTRAINT FK_Child_Orders FOREIGN KEY REFERENCES dbo.Orders(Id));
                INSERT dbo.Orders (Code, Qty) VALUES (N'a', 1), (N'b', 2);
                INSERT dbo.Child VALUES (1, 2);
                CREATE TABLE dbo.AuditLog (Message nvarchar(100) NOT NULL);
                """);
            await Run(connection, "CREATE TRIGGER dbo.trOrders ON dbo.Orders AFTER INSERT AS INSERT dbo.AuditLog SELECT N'inserted ' + Code FROM inserted;");
            await Run(connection, "CREATE TRIGGER dbo.trOrdersOff ON dbo.Orders AFTER DELETE AS INSERT dbo.AuditLog VALUES (N'deleted');");
            await Run(connection, "DISABLE TRIGGER dbo.trOrdersOff ON dbo.Orders;");
            await Run(connection, """
                EXEC sys.sp_addextendedproperty @name = N'MS_Description', @value = N'Customer orders', @level0type = N'SCHEMA', @level0name = N'dbo', @level1type = N'TABLE', @level1name = N'Orders';
                EXEC sys.sp_addextendedproperty @name = N'MS_Description', @value = N'Quantity', @level0type = N'SCHEMA', @level0name = N'dbo', @level1type = N'TABLE', @level1name = N'Orders', @level2type = N'COLUMN', @level2name = N'Qty';
                GRANT SELECT ON OBJECT::dbo.Orders TO reporting;
                GRANT UPDATE ON OBJECT::dbo.Orders (Qty) TO reporting;
                DENY DELETE ON OBJECT::dbo.Orders TO reporting;
                """);

            var destination = await SchemaCompareService.CaptureSchemaAsync(Connection(), ["Table", "Trigger"]);
            var current = destination["Table|dbo|Orders"];
            // The source wants the columns the other way round plus a new one in the middle.
            var wanted = new[] { "Qty", "Extra", "Code", "Id" };
            var sourceColumns = wanted.Select(name => current.Columns!.FirstOrDefault(column => column.Name == name) ?? new SchemaSnapshotColumn("Extra", "[Extra] int NULL")).ToArray();
            var sourceParts = new SchemaCompareService.TableParts(sourceColumns.ToList(), current.Keys!.ToList(), current.Checks!.ToList(), current.ForeignKeys!.ToList(), current.Indexes!.ToList());
            var sourceTable = current with { Columns = sourceColumns, Definition = SchemaCompareService.TableDefinition("dbo", "Orders", sourceParts), CreateScript = SchemaCompareService.TableCreateScript("dbo", "Orders", sourceParts) };
            var source = new Dictionary<string, SchemaSnapshotObject>(destination) { [sourceTable.Key] = sourceTable };

            var script = SchemaCompareService.BuildUpdateScript(source, destination, [sourceTable.Key], false, MatchOrder);
            await RunBatches(connection, script);

            Assert.Equal("Qty,Extra,Code,Id", await Scalar(connection, "SELECT STRING_AGG(name, ',') WITHIN GROUP (ORDER BY column_id) FROM sys.columns WHERE object_id = OBJECT_ID('dbo.Orders');"));
            Assert.Equal("2", await Scalar(connection, "SELECT COUNT(*) FROM dbo.Orders;"));
            Assert.Equal("1", await Scalar(connection, "SELECT COUNT(*) FROM dbo.Child;"));
            Assert.Equal("1", await Scalar(connection, "SELECT COUNT(*) FROM sys.foreign_keys WHERE name = 'FK_Child_Orders' AND referenced_object_id = OBJECT_ID('dbo.Orders');"));
            Assert.Equal("2", await Scalar(connection, "SELECT COUNT(*) FROM sys.triggers WHERE parent_id = OBJECT_ID('dbo.Orders');"));
            Assert.Equal("1", await Scalar(connection, "SELECT CONVERT(int, is_disabled) FROM sys.triggers WHERE name = 'trOrdersOff';"));
            Assert.Equal("0", await Scalar(connection, "SELECT CONVERT(int, is_disabled) FROM sys.triggers WHERE name = 'trOrders';"));
            await Run(connection, "INSERT dbo.Orders (Qty) VALUES (3);");
            Assert.Equal("inserted new", await Scalar(connection, "SELECT Message FROM dbo.AuditLog;"));
            Assert.Equal("Customer orders", await Scalar(connection, "SELECT CONVERT(nvarchar(100), value) FROM sys.extended_properties WHERE class = 1 AND major_id = OBJECT_ID('dbo.Orders') AND minor_id = 0;"));
            Assert.Equal("Quantity", await Scalar(connection, "SELECT CONVERT(nvarchar(100), ep.value) FROM sys.extended_properties ep JOIN sys.columns c ON c.object_id = ep.major_id AND c.column_id = ep.minor_id WHERE ep.class = 1 AND c.name = 'Qty';"));
            Assert.Equal("DELETE:D,SELECT:G,UPDATE:G", await Scalar(connection, "SELECT STRING_AGG(permission_name + ':' + state, ',') WITHIN GROUP (ORDER BY permission_name) FROM sys.database_permissions WHERE class = 1 AND major_id = OBJECT_ID('dbo.Orders');"));
            Assert.Equal("Qty", await Scalar(connection, "SELECT c.name FROM sys.database_permissions p JOIN sys.columns c ON c.object_id = p.major_id AND c.column_id = p.minor_id WHERE p.class = 1 AND p.permission_name = 'UPDATE';"));
            Assert.Equal("0", await Scalar(connection, "SELECT @@TRANCOUNT;"));

            // The two sides now match, order included, so there is nothing left to script.
            var after = await SchemaCompareService.CaptureSchemaAsync(Connection(), ["Table", "Trigger"]);
            var comparison = SchemaCompareService.Compare(source, after, MatchOrder).Single(item => item.Key == sourceTable.Key);
            Assert.Equal("Identical", comparison.Status);
            Assert.DoesNotContain("-- Rebuild", SchemaCompareService.BuildUpdateScript(source, after, [sourceTable.Key], false, MatchOrder));
        }
        finally
        {
            await Run(master, $"ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}];");
        }
    }

    [Fact]
    public async Task TheRebuildDropsAnObsoleteColumnAndFilteredIndexAndRollsBackAnUnexpectedDependency()
    {
        var configured = Environment.GetEnvironmentVariable("SQLDEPLOY_TEST_SQL_CONNECTION");
        if (string.IsNullOrEmpty(configured)) return;
        var builder = new SqlConnectionStringBuilder(configured) { InitialCatalog = "master", Pooling = false };
        var database = "SqlDeploy_ColumnDrop_" + Guid.NewGuid().ToString("N");
        await using var master = new SqlConnection(builder.ConnectionString); await master.OpenAsync();
        await Run(master, $"CREATE DATABASE [{database}];");
        try
        {
            builder.InitialCatalog = database;
            await using var connection = new SqlConnection(builder.ConnectionString); await connection.OpenAsync();
            await Run(connection, "CREATE TYPE dbo.t_description FROM nvarchar(50) NULL;");
            await Run(connection, """
                CREATE TABLE dbo.T (
                    Id int IDENTITY(1, 1) NOT NULL CONSTRAINT PK_T PRIMARY KEY,
                    Source nchar(8) NULL,
                    Old bit NOT NULL CONSTRAINT DF_T_Old DEFAULT (0),
                    Description dbo.t_description NULL,
                    ParentId int NULL CONSTRAINT FK_T_Parent REFERENCES dbo.T (Id));
                CREATE UNIQUE INDEX IX_Old ON dbo.T (Id) WHERE Old = 1;
                CREATE INDEX IX_Keep ON dbo.T (Source) INCLUDE (Description);
                CREATE TABLE dbo.Child (Id int NOT NULL PRIMARY KEY, ParentId int NOT NULL CONSTRAINT FK_Child_T REFERENCES dbo.T (Id));
                INSERT dbo.T (Source, Description) VALUES (N'primary', N'original');
                INSERT dbo.T (Source, Description, ParentId) VALUES (N'child', NULL, 1);
                INSERT dbo.Child VALUES (1, 2);
                DBCC CHECKIDENT ('dbo.T', RESEED, 50) WITH NO_INFOMSGS;
                """);
            var destination = await SchemaCompareService.CaptureSchemaAsync(builder.ConnectionString, ["Table"]);
            var current = destination["Table|dbo|T"];
            var order = new[] { "Id", "Description", "ParentId", "Source" };
            var source = current with
            {
                Columns = order.Select(name => current.Columns!.Single(column => column.Name == name)).ToArray(),
                Indexes = current.Indexes!.Where(index => index.Contains("[IX_Keep]")).ToArray()
            };
            var guarded = Script(source, current, MatchOrder with { BlockOnPossibleDataLoss = true }, includeDrops: true);
            var blocked = await Assert.ThrowsAsync<SqlException>(() => RunBatches(connection, guarded));
            Assert.Contains("data loss might occur", blocked.Message);

            var script = Script(source, current, MatchOrder, includeDrops: true);
            await Run(connection, "CREATE INDEX IX_Unexpected ON dbo.T (Description) INCLUDE (Old);");
            await Assert.ThrowsAsync<SqlException>(() => RunBatches(connection, script));
            Assert.Equal("2", await Scalar(connection, "SELECT COUNT(*) FROM dbo.T WHERE Old = 0;"));
            Assert.Equal("1", await Scalar(connection, "SELECT COUNT(*) FROM sys.indexes WHERE name = 'IX_Old' AND object_id = OBJECT_ID('dbo.T');"));
            Assert.Equal("0", await Scalar(connection, "SELECT @@TRANCOUNT;"));

            await Run(connection, "DROP INDEX IX_Unexpected ON dbo.T;");
            await RunBatches(connection, script);
            Assert.Equal(string.Join(",", order), await Scalar(connection, "SELECT STRING_AGG(name, ',') WITHIN GROUP (ORDER BY column_id) FROM sys.columns WHERE object_id = OBJECT_ID('dbo.T');"));
            Assert.Equal("original", await Scalar(connection, "SELECT Description FROM dbo.T WHERE Id = 1 AND Source = N'primary';"));
            Assert.Equal("1", await Scalar(connection, "SELECT COUNT(*) FROM dbo.T WHERE Id = 2 AND ParentId = 1 AND Description IS NULL;"));
            Assert.Equal("1", await Scalar(connection, "SELECT COUNT(*) FROM dbo.Child WHERE ParentId = 2;"));
            Assert.Equal("2", await Scalar(connection, "SELECT COUNT(*) FROM sys.foreign_keys WHERE referenced_object_id = OBJECT_ID('dbo.T');"));
            Assert.Equal("IX_Keep,PK_T", await Scalar(connection, "SELECT STRING_AGG(name, ',') WITHIN GROUP (ORDER BY name) FROM sys.indexes WHERE object_id = OBJECT_ID('dbo.T');"));
            Assert.Equal("51", await Scalar(connection, "INSERT dbo.T DEFAULT VALUES; SELECT SCOPE_IDENTITY();"));
        }
        finally
        {
            await Run(master, $"ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}];");
        }
    }

    private static async Task RunBatches(SqlConnection connection, string script)
    {
        foreach (var batch in SqlBatchSplitter.Split(script)) await Run(connection, batch);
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
