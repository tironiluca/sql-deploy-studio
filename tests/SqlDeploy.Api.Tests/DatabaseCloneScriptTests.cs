using Microsoft.Data.SqlClient;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;
using Database = SqlDeploy.Api.Tests.MigrationIntegritySqlTests.Database;

namespace SqlDeploy.Api.Tests;

public sealed class DatabaseCloneScriptTests
{
    private static readonly string? Configured = Environment.GetEnvironmentVariable("SQLDEPLOY_TEST_SQL_CONNECTION");
    private readonly DatabaseCloneService service = new(new SchemaCompareService());

    private async Task<string> Export(Database source, CloneScriptRequest request)
    {
        using var file = new MemoryStream();
        await service.WriteScriptAsync(source.ConnectionString, request, file, default);
        file.Position = 0;
        using var reader = new StreamReader(file);
        return await reader.ReadToEndAsync();
    }

    private static async Task Replay(Database database, string script)
    {
        await using var connection = new SqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        foreach (var batch in SqlBatchSplitter.Split(script))
        {
            await using var command = new SqlCommand(batch, connection);
            await command.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task CopyAndReplayPreserveTypesIdentityNullsAndDependenciesWhileSourceIsBeingUpdated()
    {
        if (string.IsNullOrEmpty(Configured)) return;
        await using var source = await Database.CreateAsync(Configured);
        await using var destination = await Database.CreateAsync(Configured);
        await using var scripted = await Database.CreateAsync(Configured);
        await source.ExecuteAsync("ALTER DATABASE CURRENT SET ALLOW_SNAPSHOT_ISOLATION ON");
        await source.ExecuteAsync("CREATE SCHEMA demo");
        await source.ExecuteAsync("CREATE TYPE demo.Code FROM nvarchar(30) NULL");
        await source.ExecuteAsync("CREATE TYPE demo.CodeList AS TABLE (Id int PRIMARY KEY, Code demo.Code, INDEX ix_code NONCLUSTERED (Code))");
        await source.ExecuteAsync("""
            CREATE TABLE demo.Parent(Id int IDENTITY(10,5) PRIMARY KEY, Code demo.Code, Label nvarchar(100) DEFAULT N'default',
                Amount decimal(38,2), Blob varbinary(10), Stamp rowversion, NextId AS Id+1, LegacyDate datetime DEFAULT '2026-01-02T12:34:56.123');
            CREATE UNIQUE INDEX UX_Code ON demo.Parent(Code);
            CREATE TABLE demo.Child(Id int PRIMARY KEY, Code demo.Code REFERENCES demo.Parent(Code));
            CREATE TABLE demo.EmptyCopy(Id int);
            CREATE TABLE demo.Omitted(Id int PRIMARY KEY);
            CREATE TABLE demo.Keep(Id int REFERENCES demo.Omitted(Id));
            INSERT demo.Parent(Code,Label,Amount,Blob) VALUES(N'quoted''é',NULL,123456789012345678901234567890123456.78,0x0100FF),(N'deleted',NULL,0,NULL);
            DELETE demo.Parent WHERE Id=15;
            INSERT demo.Child VALUES (1,N'quoted''é');
            INSERT demo.EmptyCopy VALUES (1);
            """);
        await source.ExecuteAsync("CREATE VIEW demo.ZParent AS SELECT Code FROM demo.Parent;");
        await source.ExecuteAsync("CREATE VIEW demo.AParent AS SELECT Code FROM demo.ZParent;");
        await source.ExecuteAsync("CREATE PROCEDURE demo.Codes @ids demo.CodeList READONLY AS SELECT Code FROM @ids;");
        await source.ExecuteAsync("CREATE VIEW demo.OmittedView AS SELECT Id FROM demo.Omitted;");
        var data = new CloneTableKey[] {new("demo","Parent"), new("demo","Child")};
        var excluded = new CloneTableKey[] {new("demo","Omitted")};
        var request = new CloneScriptRequest(Guid.NewGuid(), data, [], [], excluded);
        var job = new CreateCloneJobRequest(request.SourceTargetId, Guid.NewGuid(), data, [], [], DateTime.UtcNow.AddDays(1), true, ExcludedTables:excluded);

        await using var writer = new SqlConnection(source.ConnectionString);
        await writer.OpenAsync();
        await using var tx = (SqlTransaction)await writer.BeginTransactionAsync();
        await using var update = new SqlCommand("UPDATE demo.Parent SET Label=N'uncommitted' WHERE Id=10", writer, tx);
        await update.ExecuteNonQueryAsync();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var result = await service.CloneAsync(source.ConnectionString, destination.ConnectionString,
            data.Select(t => (t.Schema,t.Name)).ToArray(), timeout.Token, new(Guid.NewGuid(), CloneCopyRules.CreateSpec(job)));
        Assert.Equal(2, result.RowCount);
        var script = await Export(source, request).WaitAsync(timeout.Token);
        await tx.RollbackAsync();
        Assert.DoesNotContain("uncommitted", script);
        Assert.DoesNotContain("CREATE TABLE [demo].[Omitted]", script);
        Assert.True(script.IndexOf("IDENTITY_INSERT", StringComparison.Ordinal) < script.IndexOf("FOREIGN KEY", StringComparison.Ordinal));
        Assert.True(script.IndexOf("FOREIGN KEY", StringComparison.Ordinal) < script.IndexOf("VIEW [demo].[ZParent]", StringComparison.Ordinal));
        await Replay(scripted, script);
        foreach (var copy in new[]{destination, scripted})
        {
            Assert.Equal(1, await copy.ScalarAsync("SELECT COUNT(*) FROM demo.Parent WHERE Id=10 AND NextId=11 AND Label IS NULL AND Code=N'quoted''é' AND Amount=123456789012345678901234567890123456.78 AND Blob=0x0100FF AND LegacyDate='2026-01-02T12:34:56.123'"));
            Assert.Equal(1, await copy.ScalarAsync("SELECT COUNT(*) FROM demo.AParent"));
            Assert.Equal(0, await copy.ScalarAsync("SELECT COUNT(*) FROM demo.EmptyCopy"));
            Assert.Equal(0, await copy.ScalarAsync("SELECT COUNT(*) FROM sys.objects WHERE name IN ('Omitted','OmittedView')"));
            Assert.Equal(1, await copy.ScalarAsync("SELECT COUNT(*) FROM sys.foreign_keys WHERE parent_object_id=OBJECT_ID('demo.Child') AND is_not_trusted=0"));
            Assert.Equal(1, await copy.ScalarAsync("SELECT COUNT(*) FROM sys.table_types t JOIN sys.indexes i ON i.object_id=t.type_table_object_id WHERE t.name='CodeList' AND i.is_primary_key=1"));
            Assert.Equal(1, await copy.ScalarAsync("SELECT COUNT(*) FROM sys.table_types t JOIN sys.indexes i ON i.object_id=t.type_table_object_id WHERE t.name='CodeList' AND i.name='ix_code'"));
            Assert.Equal(20, await copy.ScalarAsync("INSERT demo.Parent(Code) VALUES (N'new'); SELECT SCOPE_IDENTITY()"));
        }
        Assert.Equal(1, await source.ScalarAsync("SELECT COUNT(*) FROM demo.Parent WHERE Label IS NULL"));
        await Assert.ThrowsAsync<SqlException>(() => Replay(source, script));
        await Assert.ThrowsAsync<SqlException>(() => Replay(scripted, script));
    }

    [Fact]
    public async Task ScriptAppliesMasksAndRollsBackEarlierBatchesWhenSelectedRowsBreakAForeignKey()
    {
        if (string.IsNullOrEmpty(Configured)) return;
        await using var source = await Database.CreateAsync(Configured);
        await using var destination = await Database.CreateAsync(Configured);
        await source.ExecuteAsync("ALTER DATABASE CURRENT SET ALLOW_SNAPSHOT_ISOLATION ON");
        await source.ExecuteAsync("""
            CREATE TABLE dbo.Parent(Id int PRIMARY KEY);
            CREATE TABLE dbo.Child(ParentId int REFERENCES dbo.Parent(Id), Secret nvarchar(50), Payload nvarchar(max));
            INSERT dbo.Parent VALUES(1);
            INSERT dbo.Child VALUES(1,N'private value',REPLICATE(CAST(N'x' AS nvarchar(max)),150000));
            """);
        var request = new CloneScriptRequest(Guid.NewGuid(), [new("dbo","Child")], [],
            [new("dbo","Child","Secret","Redact")]);
        var script = await Export(source, request);
        Assert.DoesNotContain("private value", script);
        var batches = SqlBatchSplitter.Split(script).ToArray();
        Assert.True(batches.Length >= 4);
        // SSMS may continue with later GO batches after a constraint error.
        await using var connection = new SqlConnection(destination.ConnectionString);
        await connection.OpenAsync();
        var errors = new List<int>();
        foreach (var batch in batches)
        {
            await using var command = new SqlCommand(batch, connection);
            try { await command.ExecuteNonQueryAsync(); }
            catch (SqlException e) { errors.Add(e.Number); }
        }
        Assert.Contains(547, errors);
        Assert.Equal(0, await destination.ScalarAsync("SELECT COUNT(*) FROM sys.tables WHERE is_ms_shipped=0"));
        await Replay(destination, await Export(source, request with { DataTables=[new("dbo","Parent"),new("dbo","Child")] }));
        Assert.Equal(1, await destination.ScalarAsync("SELECT COUNT(*) FROM dbo.Child WHERE Secret=N'X' AND LEN(Payload)=150000"));
    }

    [Fact]
    public async Task ReadCommittedScriptRecreatesLocalSynonymsAndTheirDependencies()
    {
        if (string.IsNullOrEmpty(Configured)) return;
        await using var source = await Database.CreateAsync(Configured);
        await using var destination = await Database.CreateAsync(Configured);
        var databaseName = new SqlConnectionStringBuilder(source.ConnectionString).InitialCatalog;
        await source.ExecuteAsync("""
            CREATE TABLE dbo.Example(Id int, Secret nvarchar(50));
            INSERT dbo.Example VALUES(7, N'private value');
            CREATE SYNONYM dbo.ExampleAlias FOR dbo.Example;
            CREATE SYNONYM dbo.UnqualifiedAlias FOR Example;
            """);
        await source.ExecuteAsync("CREATE VIEW dbo.ZBase AS SELECT Id, Secret FROM dbo.ExampleAlias;");
        await source.ExecuteAsync($"CREATE SYNONYM dbo.ViewAlias FOR [{databaseName}].dbo.ZBase;");
        await source.ExecuteAsync("CREATE VIEW dbo.ADependent AS SELECT Id, Secret FROM dbo.ViewAlias;");

        var request = new CloneScriptRequest(Guid.NewGuid(), [new("dbo", "Example")], [],
            [new("dbo", "Example", "Secret", "Redact")], UseReadCommitted: true);
        var script = await Export(source, request);
        Assert.Contains("CREATE SYNONYM [dbo].[ViewAlias] FOR [dbo].[ZBase];", script);
        Assert.DoesNotContain("private value", script);
        await Replay(destination, script);
        Assert.Equal(7, await destination.ScalarAsync("SELECT Id FROM dbo.ADependent WHERE Secret=N'X';"));
        Assert.Equal(7, await destination.ScalarAsync("SELECT Id FROM dbo.UnqualifiedAlias WHERE Secret=N'X';"));

        var excludedScript = await Export(source, request with
        {
            DataTables = [], Masks = [], ExcludedTables = [new("dbo", "Example")]
        });
        Assert.DoesNotContain("ExampleAlias", excludedScript);
        Assert.DoesNotContain("UnqualifiedAlias", excludedScript);
        Assert.DoesNotContain("ViewAlias", excludedScript);
        Assert.DoesNotContain("ADependent", excludedScript);
    }

    [Theory]
    [InlineData("[other_database].[dbo].[Example]")]
    [InlineData("[linked_server].[other_database].[dbo].[Example]")]
    [InlineData("[dbo].[MissingObject]")]
    public async Task ScriptReportsSynonymsWithoutACloneableLocalTarget(string target)
    {
        if (string.IsNullOrEmpty(Configured)) return;
        await using var source = await Database.CreateAsync(Configured);
        await source.ExecuteAsync("CREATE TABLE dbo.Example(Id int);");
        await source.ExecuteAsync($"CREATE SYNONYM dbo.UnavailableAlias FOR {target};");
        var request = new CloneScriptRequest(Guid.NewGuid(), [new("dbo", "Example")], [], [], UseReadCommitted: true);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Export(source, request));
        Assert.Contains("[dbo].[UnavailableAlias]", error.Message);
    }

    [Fact]
    public async Task SnapshotDisabledSourceIsLeftUntouchedAndSchemaOnlyStillWorks()
    {
        if (string.IsNullOrEmpty(Configured)) return;
        await using var source = await Database.CreateAsync(Configured);
        await using var destination = await Database.CreateAsync(Configured);
        await source.ExecuteAsync("CREATE TABLE dbo.Example(Id int); INSERT dbo.Example VALUES(7)");
        var request = new CloneScriptRequest(Guid.NewGuid(), [new("dbo","Example")], [], []);
        Assert.Contains("ALLOW_SNAPSHOT_ISOLATION", (await Assert.ThrowsAsync<InvalidOperationException>(()=>Export(source,request))).Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CloneAsync(source.ConnectionString, destination.ConnectionString));
        var preview = await service.PreviewAsync(source.ConnectionString, destination.ConnectionString);
        Assert.True(preview.DestinationIsEmpty);
        Assert.Equal(1, Assert.Single(preview.Tables).RowCount);
        await Replay(destination, await Export(source, request with {DataTables=[]}));
        Assert.Equal(0, await destination.ScalarAsync("SELECT COUNT(*) FROM dbo.Example"));
        Assert.Equal(7, await source.ScalarAsync("SELECT Id FROM dbo.Example"));
        Assert.Equal(0, await source.ScalarAsync("SELECT snapshot_isolation_state FROM sys.databases WHERE database_id=DB_ID()"));
    }
}
