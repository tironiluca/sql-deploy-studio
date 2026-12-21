using Microsoft.Data.SqlClient;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class SchemaCompareIndexChangeTests
{
    private static readonly SchemaCompareOptions Strict = new(false, false, false, false, "dbo", false);

    private static SchemaSnapshotObject Table(string[] columns, params string[] indexes)
    {
        var parts = new SchemaCompareService.TableParts(columns.Select(column => new SchemaSnapshotColumn(column[1..column.IndexOf(']')], column)).ToList(),
            ["CONSTRAINT [PK_T] PRIMARY KEY CLUSTERED ([Id] ASC)"], [], [], indexes.ToList());
        return new("Table|dbo|T", "dbo", "T", "Table", SchemaCompareService.TableDefinition("dbo", "T", parts), SchemaCompareService.TableCreateScript("dbo", "T", parts),
            parts.Columns, parts.Keys, parts.Checks, parts.ForeignKeys, parts.Indexes);
    }
    private static readonly string[] Columns = ["[Id] int NOT NULL", "[A] int NOT NULL", "[B] int NOT NULL", "[C] int NULL", "[D] int NULL"];
    private static string Script(SchemaSnapshotObject source, SchemaSnapshotObject destination, bool includeDrops = false)
        => SchemaCompareService.BuildUpdateScript(new Dictionary<string, SchemaSnapshotObject> { [source.Key] = source }, new Dictionary<string, SchemaSnapshotObject> { [destination.Key] = destination }, null, includeDrops, Strict);

    [Fact]
    public void AnIndexWithOtherKeyColumnsIsRebuiltInPlaceFromTheSourceDefinition()
    {
        var script = Script(Table(Columns, "UNIQUE NONCLUSTERED INDEX [IX_T] ([A] ASC, [B] DESC, [D] ASC)"), Table(Columns, "UNIQUE NONCLUSTERED INDEX [IX_T] ([A] ASC, [B] DESC)"));

        Assert.DoesNotContain("-- Review the existing index", script);
        Assert.Contains("N'CREATE UNIQUE NONCLUSTERED INDEX [IX_T] ON [dbo].[T] ([A] ASC, [B] DESC, [D] ASC)'", script);
        Assert.Contains("DROP_EXISTING = ON", script);
        // Included columns are part of the catalog text, so neither side has any and none are read at run time.
        Assert.DoesNotContain("INCLUDE", script);
        Assert.DoesNotContain("is_included_column", script);
        // What the catalog text does not carry is read from the destination index at run time and kept.
        Assert.Contains("FILLFACTOR", script); Assert.Contains("ALLOW_PAGE_LOCKS", script); Assert.Contains("QUOTENAME(ds.name)", script);
        // All of it is one transaction, and an index that cannot be rebuilt faithfully is refused rather than changed.
        Assert.Contains("BEGIN TRANSACTION;", script); Assert.Contains("ROLLBACK TRANSACTION", script);
        Assert.Contains("partitioned or compressed", script); Assert.Contains("sequential key optimisation", script);
    }

    [Fact]
    public void ABrokenOutFilterAndUniquenessComeFromTheSource()
    {
        var script = Script(Table(Columns, "NONCLUSTERED INDEX [IX_T] ([A] ASC) WHERE ([C] IS NOT NULL)"), Table(Columns, "UNIQUE NONCLUSTERED INDEX [IX_T] ([A] ASC)"));
        Assert.Contains("N'CREATE NONCLUSTERED INDEX [IX_T] ON [dbo].[T] ([A] ASC)'", script);
        Assert.Contains("+ N' WHERE ([C] IS NOT NULL)'", script);
        Assert.DoesNotContain("CREATE UNIQUE", script);
    }

    [Theory]
    [InlineData("NONCLUSTERED INDEX [IX_T] ([A] ASC) INCLUDE ([C], [D])", "NONCLUSTERED INDEX [IX_T] ([A] ASC) INCLUDE ([C])")]
    [InlineData("NONCLUSTERED INDEX [IX_T] ([A] ASC) INCLUDE ([C], [D])", "NONCLUSTERED INDEX [IX_T] ([A] ASC)")]
    [InlineData("NONCLUSTERED INDEX [IX_T] ([A] ASC) INCLUDE ([C], [D])", "NONCLUSTERED INDEX [IX_T] ([A] ASC, [B] ASC) INCLUDE ([D])")]
    public void IncludedColumnsComeFromTheSource(string wanted, string current)
    {
        var script = Script(Table(Columns, wanted), Table(Columns, current));
        Assert.DoesNotContain("-- Review the", script);
        Assert.Contains("N'CREATE NONCLUSTERED INDEX [IX_T] ON [dbo].[T] ([A] ASC) INCLUDE ([C], [D])'", script);
        Assert.Contains("DROP_EXISTING = ON", script);
        Assert.DoesNotContain("is_included_column", script);
    }

    [Fact]
    public void IncludedColumnsAndAFilterAreBothTakenFromTheSource()
    {
        var script = Script(Table(Columns, "UNIQUE NONCLUSTERED INDEX [IX_T] ([A] ASC) INCLUDE ([C]) WHERE ([C] IS NOT NULL)"),
            Table(Columns, "UNIQUE NONCLUSTERED INDEX [IX_T] ([A] ASC) INCLUDE ([C])"));
        Assert.Contains("N'CREATE UNIQUE NONCLUSTERED INDEX [IX_T] ON [dbo].[T] ([A] ASC) INCLUDE ([C])'", script);
        Assert.Contains("+ N' WHERE ([C] IS NOT NULL)'", script);
    }

    [Theory]
    [InlineData("NONCLUSTERED INDEX [IX_T] ([A] ASC)")]
    [InlineData("NONCLUSTERED INDEX [IX_T] ([A] ASC, [B] ASC)")]
    public void IncludedColumnsOnlyTheDestinationHasAreAReviewStep(string wanted)
    {
        // A snapshot captured before included columns were recorded cannot tell "none" from "not read".
        var script = Script(Table(Columns, wanted), Table(Columns, "NONCLUSTERED INDEX [IX_T] ([A] ASC) INCLUDE ([C])"));
        Assert.Contains("-- Review the included columns: the destination index has them and the source definition does not.", script);
        Assert.DoesNotContain("DROP_EXISTING", script);
    }

    [Fact]
    public void AnIndexIncludingAColumnThatNeedsAReviewIsNotChangedYet()
    {
        var wanted = Table([.. Columns, "[E] int NOT NULL"], "NONCLUSTERED INDEX [IX_T] ([A] ASC) INCLUDE ([E])");
        var script = Script(wanted, Table(Columns, "NONCLUSTERED INDEX [IX_T] ([A] ASC)"));
        Assert.Contains("-- Review column changes before changing this index.", script);
        Assert.DoesNotContain("DROP_EXISTING", script);
    }

    [Fact]
    public void SeveralChangedIndexesDoNotShareAVariable()
    {
        var script = Script(Table(Columns, "NONCLUSTERED INDEX [IX_1] ([A] ASC, [B] ASC)", "NONCLUSTERED INDEX [IX_2] ([B] ASC, [C] ASC)"),
            Table(Columns, "NONCLUSTERED INDEX [IX_1] ([A] ASC)", "NONCLUSTERED INDEX [IX_2] ([B] ASC)"));
        Assert.Contains("DECLARE @index1 nvarchar(max);", script); Assert.Contains("DECLARE @index2 nvarchar(max);", script);
    }

    [Theory]
    [InlineData("CLUSTERED INDEX [IX_T] ([A] ASC)", "NONCLUSTERED INDEX [IX_T] ([A] ASC)")]
    [InlineData("NONCLUSTERED COLUMNSTORE INDEX [IX_T] ([A] ASC)", "NONCLUSTERED COLUMNSTORE INDEX [IX_T] ([A] ASC, [B] ASC)")]
    public void AChangeOfKindOrAColumnstoreIndexStaysAReviewStep(string wanted, string current)
    {
        var script = Script(Table(Columns, wanted), Table(Columns, current));
        Assert.Contains("-- Review the existing index before changing or removing it.", script);
        Assert.DoesNotContain("DROP_EXISTING", script);
    }

    [Fact]
    public void AnIndexOnAColumnThatNeedsAReviewIsNotChangedYet()
    {
        var wanted = Table([.. Columns, "[E] int NOT NULL"], "NONCLUSTERED INDEX [IX_T] ([A] ASC, [E] ASC)");
        var script = Script(wanted, Table(Columns, "NONCLUSTERED INDEX [IX_T] ([A] ASC)"));
        // A NOT NULL column without a default needs a data plan, so it is not added and the index waits for it.
        Assert.Contains("-- Review column changes before changing this index.", script);
        Assert.DoesNotContain("DROP_EXISTING", script);
    }

    [Theory]
    [InlineData("NONCLUSTERED INDEX [IX_Old] ([A] ASC)")]
    [InlineData("UNIQUE NONCLUSTERED INDEX [IX_Old] ([A] ASC, [B] ASC) WHERE ([B] IS NOT NULL)")]
    [InlineData("NONCLUSTERED INDEX [IX_Old] ([A] ASC) INCLUDE ([C], [D]) WHERE ([C] IS NOT NULL)")]
    public void ADestinationOnlyRowstoreIndexProducesADropWhenEnabled(string index)
    {
        var source = Table(Columns);
        var destination = Table(Columns, index);
        var script = Script(source, destination, includeDrops: true);
        Assert.Contains(script.Split('\n'), line => line.Trim() == "DROP INDEX [IX_Old] ON [dbo].[T];");
        Assert.DoesNotContain("-- Review the existing index before changing or removing it.", script);
        Assert.DoesNotContain("DROP_EXISTING", script);
        Assert.DoesNotContain("IX_Old", Script(source, destination));
    }

    [Fact]
    public void AnIdenticalIndexProducesNothing() =>
        Assert.DoesNotContain("-- Table", Script(Table(Columns, "UNIQUE NONCLUSTERED INDEX [IX_T] ([A] ASC)"), Table(Columns, "UNIQUE NONCLUSTERED INDEX [IX_T] ([A] ASC)")));

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task DroppingAnObsoleteFilteredIndexPreservesRowsAndRetainedIndexes()
    {
        var configured = SqlServerQualification.Connection;
        var builder = new SqlConnectionStringBuilder(configured) { InitialCatalog = "master", Pooling = false };
        var database = "SqlDeploy_IndexDrop_" + Guid.NewGuid().ToString("N");
        await using var master = new SqlConnection(builder.ConnectionString); await master.OpenAsync();
        await Run(master, $"CREATE DATABASE [{database}];");
        try
        {
            builder.InitialCatalog = database;
            await using var connection = new SqlConnection(builder.ConnectionString); await connection.OpenAsync();
            await Run(connection, """
                CREATE TABLE dbo.T (Id int NOT NULL CONSTRAINT PK_T PRIMARY KEY, A int NOT NULL, B int NULL);
                CREATE INDEX IX_Keep ON dbo.T (A);
                CREATE UNIQUE INDEX IX_Old ON dbo.T (A, B) WHERE B IS NOT NULL;
                INSERT dbo.T (Id, A, B) VALUES (1, 10, 20), (2, 10, NULL);
                """);
            var destination = await SchemaCompareService.CaptureSchemaAsync(builder.ConnectionString, ["Table"]);
            var current = destination["Table|dbo|T"];
            var wanted = current with { Indexes = current.Indexes!.Where(index => index.Contains("[IX_Keep]", StringComparison.Ordinal)).ToArray() };
            var source = new Dictionary<string, SchemaSnapshotObject> { [wanted.Key] = wanted };
            var script = SchemaCompareService.BuildUpdateScript(source, destination, null, true, Strict);
            async Task Apply()
            {
                foreach (var batch in SqlBatchSplitter.Split(script)) await Run(connection, batch);
            }

            // An index recreated under the same name since comparison is a different object to review.
            await Run(connection, "DROP INDEX IX_Old ON dbo.T; CREATE INDEX IX_Old ON dbo.T (B);");
            var changed = await Assert.ThrowsAsync<SqlException>(Apply);
            Assert.Contains("index to drop changed since comparison", changed.Message);
            Assert.Equal("IX_Keep,IX_Old,PK_T", await Scalar(connection, "SELECT STRING_AGG(name, ',') WITHIN GROUP (ORDER BY name) FROM sys.indexes WHERE object_id = OBJECT_ID('dbo.T');"));
            await Run(connection, "DROP INDEX IX_Old ON dbo.T; CREATE UNIQUE INDEX IX_Old ON dbo.T (A, B) WHERE B IS NOT NULL;");

            await Apply();

            Assert.Equal("2", await Scalar(connection, "SELECT COUNT(*) FROM dbo.T WHERE A = 10 AND (B = 20 OR B IS NULL);"));
            Assert.Equal("IX_Keep,PK_T", await Scalar(connection, "SELECT STRING_AGG(name, ',') WITHIN GROUP (ORDER BY name) FROM sys.indexes WHERE object_id = OBJECT_ID('dbo.T');"));
            Assert.Equal("0", await Scalar(connection, "SELECT @@TRANCOUNT;"));
            var after = await SchemaCompareService.CaptureSchemaAsync(builder.ConnectionString, ["Table"]);
            Assert.Equal("Identical", Assert.Single(SchemaCompareService.Compare(source, after, Strict)).Status);
        }
        finally
        {
            await Run(master, $"ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}];");
        }
    }

    // Opt in with SQLDEPLOY_TEST_SQL_CONNECTION. Creates and drops only its own uniquely named database.
    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task TheRebuiltIndexTakesTheSourceIncludesKeepsItsOptionsAndAFailedBuildLeavesTheOldOne()
    {
        var configured = SqlServerQualification.Connection;
        var builder = new SqlConnectionStringBuilder(configured) { InitialCatalog = "master", Pooling = false };
        var database = "SqlDeploy_IndexChange_" + Guid.NewGuid().ToString("N");
        await using var master = new SqlConnection(builder.ConnectionString); await master.OpenAsync();
        await Run(master, $"CREATE DATABASE [{database}];");
        try
        {
            builder.InitialCatalog = database;
            await using var connection = new SqlConnection(builder.ConnectionString); await connection.OpenAsync();
            await Run(connection, """
                CREATE TABLE dbo.T (Id int NOT NULL PRIMARY KEY, A int NOT NULL, B int NOT NULL, C int NULL, D int NULL);
                CREATE UNIQUE INDEX IX_T ON dbo.T (A, B) INCLUDE (C) WITH (FILLFACTOR = 70, PAD_INDEX = ON, ALLOW_PAGE_LOCKS = OFF);
                CREATE INDEX IX_Old ON dbo.T (D);
                INSERT dbo.T (Id, A, B, C, D) VALUES (1, 1, 1, 10, 5), (2, 1, 2, 20, 5), (3, 2, 1, 30, 6);
                """);
            string Indexes() => "SELECT STRING_AGG(i.name + ':' + CASE WHEN i.is_unique = 1 THEN 'U' ELSE 'N' END + '(' + ISNULL(k.keys, '') + ')[' + ISNULL(n.included, '') + ']', '; ') WITHIN GROUP (ORDER BY i.name) "
                + "FROM sys.indexes i OUTER APPLY (SELECT STRING_AGG(c.name, ',') WITHIN GROUP (ORDER BY ic.key_ordinal) keys FROM sys.index_columns ic JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 0) k "
                + "OUTER APPLY (SELECT STRING_AGG(c.name, ',') included FROM sys.index_columns ic JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.is_included_column = 1) n "
                + "WHERE i.object_id = OBJECT_ID('dbo.T') AND i.type = 2;";
            var destination = await SchemaCompareService.CaptureSchemaAsync(builder.ConnectionString, ["Table"]);
            var current = destination["Table|dbo|T"];
            Assert.Equal("IX_Old:N(D)[]; IX_T:U(A,B)[C]", await Scalar(connection, Indexes()));
            // The capture records included columns, so the table's Git export and comparisons see them.
            Assert.Contains("UNIQUE NONCLUSTERED INDEX [IX_T] ([A] ASC, [B] ASC) INCLUDE ([C])", current.Indexes!);
            Assert.Contains("CREATE UNIQUE NONCLUSTERED INDEX [IX_T] ON [dbo].[T] ([A] ASC, [B] ASC) INCLUDE ([C]);", current.CreateScript);

            // The source wants the unique index on (A, B, C) including D, and still has IX_Old as it is.
            var wanted = current with { Indexes = ["UNIQUE NONCLUSTERED INDEX [IX_T] ([A] ASC, [B] ASC, [C] ASC) INCLUDE ([D])", "NONCLUSTERED INDEX [IX_Old] ([D] ASC)"] };
            var source = new Dictionary<string, SchemaSnapshotObject> { [wanted.Key] = wanted };
            var script = SchemaCompareService.BuildUpdateScript(source, destination, null, false, Strict);
            foreach (var batch in SqlBatchSplitter.Split(script)) await Run(connection, batch);

            // Key and included columns from the source; fill factor, padding and lock setting are the destination's.
            Assert.Equal("IX_Old:N(D)[]; IX_T:U(A,B,C)[D]", await Scalar(connection, Indexes()));
            Assert.Equal("70", await Scalar(connection, "SELECT fill_factor FROM sys.indexes WHERE name = 'IX_T';"));
            Assert.Equal("1", await Scalar(connection, "SELECT CONVERT(int, is_padded) FROM sys.indexes WHERE name = 'IX_T';"));
            Assert.Equal("0", await Scalar(connection, "SELECT CONVERT(int, allow_page_locks) FROM sys.indexes WHERE name = 'IX_T';"));
            Assert.Equal("3", await Scalar(connection, "SELECT COUNT(*) FROM dbo.T;"));
            Assert.All(SchemaCompareService.Compare(source, await SchemaCompareService.CaptureSchemaAsync(builder.ConnectionString, ["Table"]), Strict), item => Assert.Equal("Identical", item.Status));

            // A unique key that existing rows break (rows 1 and 2 share A = 1): the build fails and the previous index is still there.
            var before = await Scalar(connection, Indexes());
            var duplicates = current with { Indexes = ["UNIQUE NONCLUSTERED INDEX [IX_T] ([A] ASC) INCLUDE ([D])"] };
            var narrow = SchemaCompareService.BuildUpdateScript(new Dictionary<string, SchemaSnapshotObject> { [duplicates.Key] = duplicates },
                await SchemaCompareService.CaptureSchemaAsync(builder.ConnectionString, ["Table"]), null, false, Strict);
            await Assert.ThrowsAsync<SqlException>(async () => { foreach (var batch in SqlBatchSplitter.Split(narrow)) await Run(connection, batch); });
            Assert.Equal(before, await Scalar(connection, Indexes()));
            Assert.Equal("0", await Scalar(connection, "SELECT @@TRANCOUNT;"));
        }
        finally
        {
            await Run(master, $"ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}];");
        }
    }

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task ACompressedIndexIsRefusedAndLeftAsItWas()
    {
        var configured = SqlServerQualification.Connection;
        var builder = new SqlConnectionStringBuilder(configured) { InitialCatalog = "master", Pooling = false };
        var database = "SqlDeploy_IndexChange_" + Guid.NewGuid().ToString("N");
        await using var master = new SqlConnection(builder.ConnectionString); await master.OpenAsync();
        await Run(master, $"CREATE DATABASE [{database}];");
        try
        {
            builder.InitialCatalog = database;
            await using var connection = new SqlConnection(builder.ConnectionString); await connection.OpenAsync();
            await Run(connection, "CREATE TABLE dbo.T (Id int NOT NULL PRIMARY KEY, A int NOT NULL, B int NOT NULL, C int NULL, D int NULL); CREATE INDEX IX_T ON dbo.T (A) WITH (DATA_COMPRESSION = PAGE);");
            var destination = await SchemaCompareService.CaptureSchemaAsync(builder.ConnectionString, ["Table"]);
            var wanted = destination["Table|dbo|T"] with { Indexes = ["NONCLUSTERED INDEX [IX_T] ([A] ASC, [B] ASC)"] };
            var script = SchemaCompareService.BuildUpdateScript(new Dictionary<string, SchemaSnapshotObject> { [wanted.Key] = wanted }, destination, null, false, Strict);

            var failure = await Assert.ThrowsAsync<SqlException>(async () => { foreach (var batch in SqlBatchSplitter.Split(script)) await Run(connection, batch); });
            Assert.Contains("partitioned or compressed", failure.Message);
            Assert.Equal("1", await Scalar(connection, "SELECT COUNT(*) FROM sys.index_columns ic JOIN sys.indexes i ON i.object_id = ic.object_id AND i.index_id = ic.index_id WHERE i.name = 'IX_T' AND ic.key_ordinal > 0;"));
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
