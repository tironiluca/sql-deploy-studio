using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

// Opt in with SQLDEPLOY_TEST_SQL_CONNECTION (for example
// "Server=(localdb)\MSSQLLocalDB;Integrated Security=true;TrustServerCertificate=True").
// Each test creates and removes only its own uniquely named databases.
public sealed class FleetSqlIntegrationTests
{
    private static string Configured => SqlServerQualification.Connection;

    private const string OrdersMigration = "-- +migrate Up\nCREATE TABLE dbo.Orders (Id int NOT NULL CONSTRAINT PK_Orders PRIMARY KEY, Total decimal(18,2) NOT NULL);\n-- +migrate Down\nDROP TABLE dbo.Orders;";
    // Its Down script forgets to drop the table.
    private const string BadDownMigration = "-- +migrate Up\nCREATE TABLE dbo.Lines (Id int NOT NULL CONSTRAINT PK_Lines PRIMARY KEY);\n-- +migrate Down\nSELECT 1;";
    // The second batch fails after the first has already created a table.
    private const string FailingUpMigration = "-- +migrate Up\nCREATE TABLE dbo.Partial (Id int);\nGO\nINSERT INTO dbo.DoesNotExist VALUES (1);\n-- +migrate Down\nDROP TABLE dbo.Partial;";

    private static MigrationVerifyService Verifier(out MigrationRunner runner)
    {
        runner = new MigrationRunner(new SqlExecutor());
        return new MigrationVerifyService(runner);
    }

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task DiscoveryListsOnlineUserDatabasesOnTheSelectedServer()
    {
        await using var database = await TempDatabase.CreateAsync(Configured);
        var settings = DatabaseDiscovery.ConnectionSettings(database.ConnectionString);

        var catalog = await DatabaseDiscovery.DiscoverAsync(settings, CancellationToken.None);

        Assert.False(catalog.CurrentDatabaseOnly);
        Assert.Equal(settings.InitialCatalog, catalog.CurrentDatabase);
        Assert.Contains(catalog.Databases, entry => entry.Name == settings.InitialCatalog);
        Assert.DoesNotContain(catalog.Databases, entry => entry.Name is "master" or "model" or "tempdb" or "msdb");
    }

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task ACorrectDownScriptVerifiesAndTheCheckCanBeRepeated()
    {
        await using var db = await TempDatabase.CreateAsync(Configured);
        using var folder = new TempFolder();
        folder.Write("0001_orders.sql", OrdersMigration);
        var all = new MigrationParser().Load(folder.Migrations);
        var verifier = Verifier(out var runner);

        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var result = await verifier.VerifyAsync(db.ConnectionString, "Sandbox", all, ["0001"], "tester");
            Assert.True(result.Passed, string.Join("\n", result.Steps.Select(s => $"{s.Name}: {s.Status} {s.Detail}")));
            Assert.Empty(result.Differences);
            Assert.True(result.UpChangedObjects >= 1);
            Assert.Equal(VerifyStatuses.Passed, result.Steps.Single(s => s.Name == "Compare schema").Status);
        }
        Assert.Empty(await runner.GetAppliedVersionsAsync(db.ConnectionString));
        Assert.Equal(0, await db.ScalarAsync("SELECT COUNT(*) FROM sys.tables WHERE name = 'Orders'"));
    }

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task ADownScriptThatLeavesSomethingBehindFailsAndNamesIt()
    {
        await using var db = await TempDatabase.CreateAsync(Configured);
        using var folder = new TempFolder();
        folder.Write("0002_lines.sql", BadDownMigration);
        var verifier = Verifier(out _);

        var result = await verifier.VerifyAsync(db.ConnectionString, "Sandbox", new MigrationParser().Load(folder.Migrations), ["0002"], "tester");

        Assert.False(result.Passed);
        var difference = Assert.Single(result.Differences);
        Assert.Equal("Table|dbo|Lines", difference.Key);
        Assert.StartsWith("Left behind by Down", difference.Status);
        Assert.Equal(VerifyStatuses.Failed, result.Steps.Single(s => s.Name == "Compare schema").Status);
    }

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task AFailingUpIsReportedAndNothingStaysRecordedAsApplied()
    {
        await using var db = await TempDatabase.CreateAsync(Configured);
        using var folder = new TempFolder();
        folder.Write("0003_partial.sql", FailingUpMigration);
        var verifier = Verifier(out var runner);

        var result = await verifier.VerifyAsync(db.ConnectionString, "Sandbox", new MigrationParser().Load(folder.Migrations), ["0003"], "tester");

        Assert.False(result.Passed);
        Assert.Equal(VerifyStatuses.Failed, result.Steps.Single(s => s.Name == "Apply Up").Status);
        Assert.Empty(await runner.GetAppliedVersionsAsync(db.ConnectionString));
    }

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task AFailingOrMissingDownIsNeverReportedAsVerified()
    {
        await using var db = await TempDatabase.CreateAsync(Configured);
        using var folder = new TempFolder();
        folder.Write("0004_no_down.sql", "-- +migrate Up\nCREATE TABLE dbo.NoDown (Id int);");
        folder.Write("0005_bad_down.sql", "-- +migrate Up\nCREATE TABLE dbo.Kept (Id int);\n-- +migrate Down\nDROP TABLE dbo.Kept;\nGO\nDROP TABLE dbo.NeverExisted;");
        var all = new MigrationParser().Load(folder.Migrations);
        var verifier = Verifier(out var runner);

        var missing = await verifier.VerifyAsync(db.ConnectionString, "Sandbox", all, ["0004"], "tester");
        Assert.False(missing.Passed);
        Assert.Contains("no Down script", Assert.Single(missing.Steps).Detail);
        Assert.Equal(0, await db.ScalarAsync("SELECT COUNT(*) FROM sys.tables WHERE name = 'NoDown'"));

        // The failed Down rolls back as a whole, so the applied migration stays recorded with its table.
        var failing = await verifier.VerifyAsync(db.ConnectionString, "Sandbox", all, ["0005"], "tester");
        Assert.False(failing.Passed);
        Assert.Contains(failing.Steps, step => step.Status == VerifyStatuses.Failed);
        Assert.DoesNotContain(failing.Steps, step => step.Name == "Compare schema" && step.Status == VerifyStatuses.Passed);
        Assert.Equal(["0005"], await runner.GetAppliedVersionsAsync(db.ConnectionString));
        Assert.Equal(1, await db.ScalarAsync("SELECT COUNT(*) FROM sys.tables WHERE name = 'Kept'"));
        Assert.False((await verifier.VerifyAsync(db.ConnectionString, "Sandbox", all, ["0005"], "tester")).Passed);
    }

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task AMigrationAlreadyAppliedOnTheScratchDatabaseIsRefused()
    {
        await using var db = await TempDatabase.CreateAsync(Configured);
        using var folder = new TempFolder();
        folder.Write("0001_orders.sql", OrdersMigration);
        var all = new MigrationParser().Load(folder.Migrations);
        var verifier = Verifier(out var runner);
        await runner.RunUpAsync(db.ConnectionString, all, null, DryRunMode.None, "tester");

        var result = await verifier.VerifyAsync(db.ConnectionString, "Sandbox", all, ["0001"], "tester");

        Assert.False(result.Passed);
        Assert.Contains("Already applied", result.Steps.Single(s => s.Name == "Check migrations").Detail);
        // Nothing was rolled back or changed.
        Assert.Equal(["0001"], await runner.GetAppliedVersionsAsync(db.ConnectionString));
    }

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task StatusShowsAppliedPendingDriftedAndOrphanedFromARealHistoryTable()
    {
        await using var withHistory = await TempDatabase.CreateAsync(Configured);
        await using var neverDeployed = await TempDatabase.CreateAsync(Configured);
        using var folder = new TempFolder();
        folder.Write("0001_orders.sql", OrdersMigration);
        folder.Write("0002_lines.sql", BadDownMigration);
        var runner = new MigrationRunner(new SqlExecutor());
        var parser = new MigrationParser();
        await runner.RunUpAsync(withHistory.ConnectionString, parser.Load(folder.Migrations), ["0001"], DryRunMode.None, "alice");
        await withHistory.ExecuteAsync("INSERT INTO dbo.__schema_migrations(version, hash, applied_by) VALUES ('0000', 0x00, 'bob')");

        var crypto = TestAppDb.NewCrypto();
        var service = new MigrationStatusService(crypto, new ConfigurationBuilder().Build());
        var a = new Target { Name = "A", EncryptedConnectionString = crypto.Encrypt(withHistory.ConnectionString) };
        var b = new Target { Name = "B", EncryptedConnectionString = crypto.Encrypt(neverDeployed.ConnectionString) };

        var report = await service.BuildAsync([a, b], parser.Load(folder.Migrations));

        Assert.Equal(["0000", "0001", "0002"], report.Migrations.Select(m => m.Version));
        Assert.True(report.Migrations[0].MissingFile);
        var rowA = report.Targets.Single(t => t.TargetName == "A");
        Assert.True(rowA.HasHistoryTable);
        Assert.Equal(MigrationStates.Orphaned, rowA.Cells["0000"].State);
        Assert.Equal(MigrationStates.Applied, rowA.Cells["0001"].State);
        Assert.Equal("alice", rowA.Cells["0001"].AppliedBy);
        Assert.Equal(MigrationStates.Pending, rowA.Cells["0002"].State);
        var rowB = report.Targets.Single(t => t.TargetName == "B");
        Assert.False(rowB.HasHistoryTable);
        Assert.Null(rowB.Error);
        Assert.All(rowB.Cells.Values.Where(c => c.State != MigrationStates.Orphaned), c => Assert.Equal(MigrationStates.Pending, c.State));
        // Reading status never creates the history table on a target that has none.
        Assert.Equal(0, await neverDeployed.ScalarAsync("SELECT COUNT(*) FROM sys.tables WHERE name = '__schema_migrations'"));

        // Editing the Up script after it was applied is drift.
        folder.Write("0001_orders.sql", OrdersMigration.Replace("decimal(18,2)", "decimal(19,4)"));
        var drifted = await service.BuildAsync([a], parser.Load(folder.Migrations));
        Assert.Equal(MigrationStates.Drifted, drifted.Targets.Single().Cells["0001"].State);
    }

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task DriftAgainstABaselineSnapshotFindsMissingExtraAndDifferentObjects()
    {
        await using var golden = await TempDatabase.CreateAsync(Configured);
        await using var same = await TempDatabase.CreateAsync(Configured);
        await using var wandered = await TempDatabase.CreateAsync(Configured);
        const string Common = "CREATE TABLE dbo.Shared (Id int NOT NULL CONSTRAINT PK_Shared PRIMARY KEY, Name nvarchar(20) NULL);";
        await golden.ExecuteAsync(Common + " CREATE TABLE dbo.OnlyInGolden (Id int);");
        await same.ExecuteAsync(Common + " CREATE TABLE dbo.OnlyInGolden (Id int);");
        await wandered.ExecuteAsync("CREATE TABLE dbo.Shared (Id int NOT NULL CONSTRAINT PK_Shared PRIMARY KEY, Name nvarchar(50) NULL); CREATE TABLE dbo.Surprise (Id int);");

        var captured = await SchemaCompareService.CaptureSchemaAsync(golden.ConnectionString, ["Table"]);
        var snapshot = new SchemaSnapshot { SourceTargetName = "Golden", Environment = "Prod", ObjectTypes = ["Table"], Content = JsonSerializer.Serialize(captured.Values), ObjectCount = captured.Count };
        var crypto = TestAppDb.NewCrypto();
        var targets = new[]
        {
            new Target { Name = "Same", EncryptedConnectionString = crypto.Encrypt(same.ConnectionString) },
            new Target { Name = "Wandered", EncryptedConnectionString = crypto.Encrypt(wandered.ConnectionString) },
            new Target { Name = "Unreachable", EncryptedConnectionString = crypto.Encrypt("Server=unreachable.invalid;Connect Timeout=1") },
        };

        var report = await new SchemaDriftService(crypto, new ConfigurationBuilder().Build()).BuildAsync(snapshot, targets, null, null, null);

        Assert.Equal(["Table"], report.ObjectTypes);
        Assert.Equal("Golden · Prod", report.SnapshotLabel);
        Assert.True(report.Targets.Single(t => t.TargetName == "Same").InSync);
        var bad = report.Targets.Single(t => t.TargetName == "Wandered");
        Assert.False(bad.InSync);
        Assert.Equal((1, 1, 1), (bad.Different, bad.Missing, bad.Extra));
        Assert.Equal([("Table|dbo|Shared", "Different"), ("Table|dbo|OnlyInGolden", "Missing"), ("Table|dbo|Surprise", "Extra")], bad.Objects.Select(o => (o.Key, o.Status)));
        Assert.NotNull(report.Targets.Single(t => t.TargetName == "Unreachable").Error);
        // Drifted connections sort before the ones in sync.
        Assert.False(report.Targets[0].InSync);
    }

    private sealed class TempDatabase : IAsyncDisposable
    {
        private readonly string _master;
        private readonly string _name;
        public string ConnectionString { get; }

        private TempDatabase(string master, string name, string connectionString) { _master = master; _name = name; ConnectionString = connectionString; }

        public static async Task<TempDatabase> CreateAsync(string configured)
        {
            var name = "SqlDeploy_FleetTests_" + Guid.NewGuid().ToString("N");
            var builder = new SqlConnectionStringBuilder(configured) { InitialCatalog = "master", Pooling = false };
            var master = builder.ConnectionString;
            await using (var connection = new SqlConnection(master))
            {
                await connection.OpenAsync();
                await using var create = new SqlCommand($"CREATE DATABASE [{name}];", connection);
                await create.ExecuteNonQueryAsync();
            }
            builder.InitialCatalog = name;
            return new TempDatabase(master, name, builder.ConnectionString);
        }

        public async Task ExecuteAsync(string sql)
        {
            await using var connection = new SqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new SqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync();
        }

        public async Task<int> ScalarAsync(string sql)
        {
            await using var connection = new SqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new SqlCommand(sql, connection);
            return Convert.ToInt32(await command.ExecuteScalarAsync());
        }

        public async ValueTask DisposeAsync()
        {
            await using var connection = new SqlConnection(_master);
            await connection.OpenAsync();
            await using var drop = new SqlCommand($"ALTER DATABASE [{_name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{_name}];", connection);
            await drop.ExecuteNonQueryAsync();
        }
    }
}
