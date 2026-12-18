using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SqlDeploy.Api.Controllers;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class SchemaCompareExportTests : IDisposable
{
    private static readonly SchemaCompareOptions Strict = new(false, false, false, false, "dbo", false);

    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly AppDbContext _db;
    private readonly SchemaCompareController _controller;

    public SchemaCompareExportTests()
    {
        _connection.Open();
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);
        _db.Database.EnsureCreated();
        var keyName = "SQLDEPLOY_EXPORT_TEST_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(keyName, Convert.ToBase64String(new byte[32]));
        CryptoService crypto;
        try {
            crypto = new CryptoService(new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["Crypto:KeyEnvVar"] = keyName }).Build());
        } finally { Environment.SetEnvironmentVariable(keyName, null); }
        _controller = new SchemaCompareController(_db, crypto);
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); }

    private static SchemaSnapshotObject Table(string name, params string[] columns)
    {
        var parts = new SchemaCompareService.TableParts(columns.Select(column => new SchemaSnapshotColumn(column[1..column.IndexOf(']')], column)).ToList(), [], [], [], []);
        return new($"Table|dbo|{name}", "dbo", name, "Table", SchemaCompareService.TableDefinition("dbo", name, parts), SchemaCompareService.TableCreateScript("dbo", name, parts),
            parts.Columns, parts.Keys, parts.Checks, parts.ForeignKeys, parts.Indexes);
    }

    private SchemaSnapshot AddSnapshot(string environment, params SchemaSnapshotObject[] objects)
    {
        var snapshot = new SchemaSnapshot
        {
            SourceTargetName = "Orders DB", Environment = environment, ObjectTypes = ["Table"],
            Content = JsonSerializer.Serialize(objects), ObjectCount = objects.Length, CapturedBy = "tester"
        };
        _db.SchemaSnapshots.Add(snapshot);
        return snapshot;
    }

    [Fact]
    public async Task TheExportDescribesTheCompareAndLoadsBackAsTwoSnapshots()
    {
        var shared = Table("Shared", "[Id] int NOT NULL", "[Name] nvarchar(10) NULL");
        var source = AddSnapshot("Dev", shared, Table("NewOnly", "[Id] int NOT NULL"));
        var destination = AddSnapshot("Test", shared with { Columns = [.. shared.Columns!, new("Extra", "[Extra] int NULL")] }, Table("OldOnly", "[Id] int NOT NULL"));
        await _db.SaveChangesAsync();

        var request = new BuildSchemaUpdateScriptRequest(new(null, source.Id), new(null, destination.Id), null, true, ["Table"], Strict with { BlockOnPossibleDataLoss = true });
        var file = Assert.IsType<FileContentResult>(await _controller.Export(request));
        Assert.Equal("application/json", file.ContentType);
        Assert.Matches(@"^schema-compare-.+-to-.+-\d{8}-\d{6}\.json$", file.FileDownloadName);

        using var document = JsonDocument.Parse(file.FileContents);
        var root = document.RootElement;
        Assert.Equal(SchemaCompareExport.Format, root.GetProperty("format").GetString());
        Assert.Equal("snapshot", root.GetProperty("request").GetProperty("source").GetProperty("kind").GetString());
        Assert.True(root.GetProperty("request").GetProperty("options").GetProperty("blockOnPossibleDataLoss").GetBoolean());
        var summary = root.GetProperty("summary");
        Assert.Equal(1, summary.GetProperty("sourceOnly").GetInt32()); Assert.Equal(1, summary.GetProperty("destinationOnly").GetInt32()); Assert.Equal(1, summary.GetProperty("different").GetInt32());

        var script = root.GetProperty("updateScript");
        Assert.Contains("CREATE TABLE [dbo].[NewOnly]", script.GetProperty("text").GetString());
        Assert.Contains("DROP TABLE [dbo].[OldOnly];", script.GetProperty("text").GetString());
        Assert.Equal(JsonValueKind.Null, script.GetProperty("error").ValueKind);
        Assert.Contains("data-loss-check", script.GetProperty("issues").EnumerateArray().Select(issue => issue.GetProperty("code").GetString()));
        Assert.Equal(["Table|dbo|OldOnly"], script.GetProperty("dropOrder").EnumerateArray().Select(key => key.GetString()));
        Assert.Equal(JsonValueKind.Null, root.GetProperty("liveCatalog").GetProperty("source").ValueKind);

        // Each side loads back with the code that reads a stored snapshot, so a reported problem can be replayed.
        var replayed = JsonSerializer.Deserialize<List<SchemaSnapshotObject>>(root.GetProperty("destination").GetProperty("objects").GetRawText())!;
        Assert.Equal(["Table|dbo|OldOnly", "Table|dbo|Shared"], replayed.Select(item => item.Key));
        Assert.Contains(replayed, item => item.Columns?.Any(column => column.Name == "Extra") == true);
        Assert.Equal(root.GetProperty("updateScript").GetProperty("text").GetString(),
            SchemaCompareService.BuildUpdateScript(
                JsonSerializer.Deserialize<List<SchemaSnapshotObject>>(root.GetProperty("source").GetProperty("objects").GetRawText())!.ToDictionary(item => item.Key, StringComparer.OrdinalIgnoreCase),
                replayed.ToDictionary(item => item.Key, StringComparer.OrdinalIgnoreCase), null, true, Strict with { BlockOnPossibleDataLoss = true }));
    }

    [Fact]
    public async Task TheExportNeedsTwoDifferentAvailableSides()
    {
        var snapshot = AddSnapshot("Dev", Table("T", "[Id] int NOT NULL"));
        await _db.SaveChangesAsync();
        Assert.IsType<BadRequestObjectResult>(await _controller.Export(new(new(null, snapshot.Id), new(null, snapshot.Id), null, false, null, null)));
        Assert.IsType<BadRequestObjectResult>(await _controller.Export(new(new(null, snapshot.Id), new(null, Guid.NewGuid()), null, false, null, null)));
        Assert.IsType<BadRequestObjectResult>(await _controller.Export(new(new(null, snapshot.Id), new(null, null), null, false, null, null)));
    }

    // Opt in with SQLDEPLOY_TEST_SQL_CONNECTION. Creates and drops only its own uniquely named databases.
    [Fact]
    public async Task ALiveDatabaseIsReadNextToWhatTheCompareCaptured()
    {
        var configured = Environment.GetEnvironmentVariable("SQLDEPLOY_TEST_SQL_CONNECTION");
        if (string.IsNullOrEmpty(configured)) return;
        var builder = new SqlConnectionStringBuilder(configured) { InitialCatalog = "master", Pooling = false };
        var database = "SqlDeploy_Export_" + Guid.NewGuid().ToString("N");
        await using var master = new SqlConnection(builder.ConnectionString); await master.OpenAsync();
        await Run(master, $"CREATE DATABASE [{database}];");
        try
        {
            builder.InitialCatalog = database;
            await using var connection = new SqlConnection(builder.ConnectionString); await connection.OpenAsync();
            await Run(connection, """
                CREATE TABLE dbo.Parent (Id int NOT NULL PRIMARY KEY);
                CREATE TABLE dbo.Late (Id int NOT NULL PRIMARY KEY, ParentId int NULL);
                CREATE TABLE dbo.Hist (Id int NOT NULL PRIMARY KEY CLUSTERED, ValidFrom datetime2 GENERATED ALWAYS AS ROW START NOT NULL, ValidTo datetime2 GENERATED ALWAYS AS ROW END NOT NULL,
                    PERIOD FOR SYSTEM_TIME (ValidFrom, ValidTo)) WITH (SYSTEM_VERSIONING = ON (HISTORY_TABLE = dbo.HistHistory));
                """);
            var captured = await SchemaCompareService.CaptureSchemaAsync(builder.ConnectionString, null);
            // The compare never saw this key, which is what would make DROP TABLE [dbo].[Parent] fail.
            await Run(connection, "ALTER TABLE dbo.Late ADD CONSTRAINT FK_Late_Parent FOREIGN KEY (ParentId) REFERENCES dbo.Parent(Id);");

            var live = await SchemaCompareLiveCatalog.ReadAsync(builder.ConnectionString);
            Assert.NotEmpty(live.ServerVersion); Assert.True(live.CompatibilityLevel > 0);
            Assert.Contains(live.ForeignKeys, key => key is { Name: "FK_Late_Parent", ReferencedTable: "Parent", Table: "Late" });
            Assert.Contains(live.TableFeatures, feature => feature.Table == "dbo.Hist" && feature.Feature.StartsWith("system-versioned temporal table", StringComparison.Ordinal));
            Assert.Equal(["FK_Late_Parent"], SchemaCompareService.ForeignKeysMissingFromSnapshot(captured, live).Select(key => key.Name));

            var bytes = SchemaCompareExport.Build(new("Empty", "snapshot", new Dictionary<string, SchemaSnapshotObject>()), new("Live", "connection", captured, live), null, true, null, Strict, null, "tester", DateTime.UtcNow);
            using var document = JsonDocument.Parse(bytes);
            var missing = document.RootElement.GetProperty("diagnostics").GetProperty("destinationForeignKeysNotCaptured");
            Assert.Equal("FK_Late_Parent", Assert.Single(missing.EnumerateArray()).GetProperty("name").GetString());
            Assert.DoesNotContain(configured, System.Text.Encoding.UTF8.GetString(bytes), StringComparison.OrdinalIgnoreCase);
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
}
