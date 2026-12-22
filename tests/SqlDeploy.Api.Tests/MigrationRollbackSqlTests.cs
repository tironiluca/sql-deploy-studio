using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;
using Database = SqlDeploy.Api.Tests.MigrationIntegritySqlTests.Database;

namespace SqlDeploy.Api.Tests;

// A failed script ends as Failed only when the server provably undid all of it.
// Everything else keeps the database on hold for a person.
public sealed class MigrationRollbackSqlTests
{
    private const string Schema = """
        CREATE TABLE dbo.Items(Id int PRIMARY KEY, Name varchar(3) NOT NULL);
        INSERT dbo.Items VALUES(1, 'a');
        CREATE TABLE dbo.Children(ItemId int NOT NULL REFERENCES dbo.Items(Id));
        CREATE TABLE dbo.Refused(Id int); CREATE TABLE dbo.RefusedAndLogged(Id int); CREATE TABLE dbo.RaisedAndLogged(Id int);
        CREATE TABLE dbo.Audit(Note varchar(50));
        """;
    private static readonly string[] Modules =
    [
        "CREATE TRIGGER dbo.Refuse ON dbo.Refused AFTER INSERT AS THROW 50001, 'refused', 1;",
        "CREATE TRIGGER dbo.RefuseAndLog ON dbo.RefusedAndLogged AFTER INSERT AS BEGIN SET NOCOUNT ON; ROLLBACK; INSERT dbo.Audit VALUES('trigger'); THROW 50001, 'refused', 1; END",
        "CREATE TRIGGER dbo.RaiseAndLog ON dbo.RaisedAndLogged AFTER INSERT AS BEGIN SET NOCOUNT ON; RAISERROR('refused', 16, 1); ROLLBACK; INSERT dbo.Audit VALUES('trigger'); END",
        "CREATE PROCEDURE dbo.LogAndThrow AS BEGIN SET NOCOUNT ON; BEGIN TRY SELECT 1 / 0; END TRY BEGIN CATCH ROLLBACK; BEGIN TRAN; INSERT dbo.Audit VALUES('handler'); COMMIT; THROW; END CATCH END",
        "CREATE PROCEDURE dbo.RaiseAndLogLater AS BEGIN SET NOCOUNT ON; SET XACT_ABORT OFF; RAISERROR('x', 16, 1); ROLLBACK; INSERT dbo.Audit VALUES('late'); RAISERROR('x', 16, 1); END"
    ];

    [SqlServerTheory]
    [Trait("Qualification", "SqlServer")]
    [InlineData(DryRunMode.None)]
    [InlineData(DryRunMode.TransactionSimulated)]
    public async Task AnErrorThatUndidTheWholeScriptIsAPlainFailure(DryRunMode mode)
    {
        await using var fixture = await Fixture.StartAsync();
        var scripts = new Dictionary<string, string>
        {
            ["object exists"] = "CREATE TABLE dbo.Items(Id int);",
            ["duplicate key"] = "INSERT dbo.Items VALUES(1, 'b');",
            ["missing value"] = "INSERT dbo.Items VALUES(2, NULL);",
            ["missing parent"] = "INSERT dbo.Children VALUES(99);",
            ["too long"] = "INSERT dbo.Items VALUES(3, 'abcdef');",
            ["conversion"] = "SELECT CAST('a' AS int);",
            ["error between rows"] = "SELECT 10 / (3 - column_id) FROM sys.all_columns WHERE object_id = OBJECT_ID('sys.all_columns') ORDER BY column_id;",
            ["error after many rows"] = "SELECT TOP 5000 name FROM sys.all_columns; SELECT 1 / 0;",
            ["missing table"] = "INSERT dbo.Nowhere VALUES(1);",
            ["missing column"] = "SELECT Nowhere FROM dbo.Items;",
            ["syntax"] = "CREATE TABLE dbo.Broken(;",
            ["two errors"] = "CREATE TABLE dbo.Orphan(Id int REFERENCES dbo.Nowhere(Id));",
            ["throw"] = "THROW 50001, 'stop', 1;",
            ["raiserror"] = "RAISERROR('stop', 16, 1);",
            ["raiserror after a message"] = "RAISERROR('working', 0, 1) WITH NOWAIT; RAISERROR('stop', 16, 1);",
            ["dynamic SQL"] = "EXEC('SELECT 1 / 0');",
            ["trigger without rollback"] = "INSERT dbo.Refused VALUES(1);",
            ["second batch"] = "INSERT dbo.Items VALUES(4, 'd');\nGO\nCREATE TABLE dbo.Items(Id int);"
        };
        foreach (var (name, script) in scripts)
        {
            var outcome = await fixture.RunAsync("CREATE TABLE dbo.LeftBehind(Id int);\nGO\n" + script, mode);
            Assert.True(outcome.Error is InvalidOperationException and not MigrationOutcomeUnknownException, $"{name}: {outcome.Error}");
            Assert.Equal((name, StepStates.Failed), (name, outcome.State));
            Assert.Equal((name, 0), (name, await fixture.Database.ScalarAsync("SELECT COUNT(*) FROM sys.tables WHERE name = 'LeftBehind'")));
            Assert.Equal((name, 1), (name, await fixture.Database.ScalarAsync("SELECT COUNT(*) FROM dbo.Items")));
            if (mode == DryRunMode.None) Assert.Equal((name, StepStates.Failed), (name, await fixture.ReceiptAsync()));
        }
        // The database accepts the next migration without a review.
        Assert.Null((await fixture.RunAsync("CREATE TABLE dbo.Corrected(Id int);", DryRunMode.None)).Error);
        Assert.Equal(1, await fixture.Database.ScalarAsync("SELECT COUNT(*) FROM sys.tables WHERE name = 'Corrected'"));
    }

    [SqlServerTheory]
    [Trait("Qualification", "SqlServer")]
    [InlineData("write after its own rollback", "EXEC('ROLLBACK'); INSERT dbo.Audit VALUES('x'); SELECT 1 / 0;")]
    [InlineData("commit, then an error", "INSERT dbo.Audit VALUES('x'); EXEC('COMMIT'); SELECT 1 / 0;")]
    [InlineData("commit, new transaction, then an error", "INSERT dbo.Audit VALUES('x'); EXEC('COMMIT; BEGIN TRAN'); SELECT 1 / 0;")]
    [InlineData("rollback, separate commit, then an error", "EXEC('ROLLBACK; BEGIN TRAN; INSERT dbo.Audit VALUES(''x''); COMMIT; BEGIN TRAN'); SELECT 1 / 0;")]
    [InlineData("commit after the error", "INSERT dbo.Audit VALUES('x'); RAISERROR('x', 16, 1); EXEC('COMMIT');")]
    [InlineData("write after the error", "RAISERROR('x', 16, 1); EXEC('ROLLBACK'); INSERT dbo.Audit VALUES('x');")]
    [InlineData("hidden commit after the error", "INSERT dbo.Audit VALUES('x'); RAISERROR('x', 16, 1); BEGIN TRY EXEC('COMMIT') END TRY BEGIN CATCH END CATCH")]
    [InlineData("hidden rollback and write after the error", "RAISERROR('x', 16, 1); BEGIN TRY EXEC('ROLLBACK') END TRY BEGIN CATCH END CATCH; INSERT dbo.Audit VALUES('x');")]
    [InlineData("trigger logs the refusal", "INSERT dbo.RefusedAndLogged VALUES(1);")]
    [InlineData("trigger raises, then logs", "INSERT dbo.RaisedAndLogged VALUES(1);")]
    [InlineData("handler logs the error", "EXEC dbo.LogAndThrow;")]
    [InlineData("procedure repeats the same error", "EXEC dbo.RaiseAndLogLater;")]
    public async Task AScriptThatEndsItsTransactionStillNeedsReconciliation(string name, string script)
    {
        await using var fixture = await Fixture.StartAsync();
        var outcome = await fixture.RunAsync(script, DryRunMode.TransactionSimulated);
        Assert.IsType<MigrationOutcomeUnknownException>(outcome.Error);
        Assert.Equal(StepStates.NeedsReconciliation, outcome.State);
        Assert.True(await fixture.Database.ScalarAsync("SELECT COUNT(*) FROM dbo.Audit") > 0, name + " left nothing behind, so it does not test the hold");

        outcome = await fixture.RunAsync(script, DryRunMode.None);
        Assert.IsType<MigrationOutcomeUnknownException>(outcome.Error);
        Assert.Equal(StepStates.NeedsReconciliation, outcome.State);
        Assert.Equal("Running", await fixture.ReceiptAsync());
        var blocked = await fixture.RunAsync("CREATE TABLE dbo.Later(Id int);", DryRunMode.None);
        Assert.Contains("unresolved migration step", blocked.Error!.Message);
    }

    [SqlServerTheory]
    [Trait("Qualification", "SqlServer")]
    [InlineData("WAITFOR DELAY '00:00:30';")]
    [InlineData("RAISERROR('x', 16, 1); WAITFOR DELAY '00:00:30';")]
    public async Task ALostConnectionStillNeedsReconciliation(string script)
    {
        await using var fixture = await Fixture.StartAsync();
        var run = fixture.RunAsync("CREATE TABLE dbo.LeftBehind(Id int); " + script, DryRunMode.None);
        await using var admin = new SqlConnection(new SqlConnectionStringBuilder(fixture.Database.ConnectionString) { InitialCatalog = "master" }.ConnectionString);
        await admin.OpenAsync();
        var database = new SqlConnectionStringBuilder(fixture.Database.ConnectionString).InitialCatalog;
        short? session = null;
        for (var i = 0; i < 100 && session is null; i++)
        {
            await Task.Delay(100);
            session = await admin.QueryFirstOrDefaultAsync<short?>("SELECT session_id FROM sys.dm_exec_requests WHERE database_id = DB_ID(@database) AND wait_type = 'WAITFOR'", new { database });
        }
        Assert.NotNull(session);
        await admin.ExecuteAsync($"KILL {session}");

        var outcome = await run.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.IsType<MigrationOutcomeUnknownException>(outcome.Error);
        Assert.Equal(StepStates.NeedsReconciliation, outcome.State);
        Assert.Equal("Running", await fixture.ReceiptAsync());
    }

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task AReviewedDeploymentThatWasUndoneFailsAndTheNextOneNeedsNoReconciliation()
    {
        await using var pipeline = await ReviewedPipeline.StartAsync();
        var (free, _) = await pipeline.TargetAsync("Free");
        var (taken, occupied) = await pipeline.TargetAsync("Taken");
        await occupied.ExecuteAsync("CREATE TABLE dbo.Orders(Id int);");
        await pipeline.MigrationAsync("0100_orders.sql", "CREATE TABLE dbo.OrderLines(Id int);\nGO\nCREATE TABLE dbo.Orders(Id int);", "DROP TABLE dbo.Orders; DROP TABLE dbo.OrderLines;");
        await pipeline.StartWorkerAsync();

        var failed = await pipeline.SubmitAsync("Orders", null, taken);
        await pipeline.ApproveAsync(failed);
        Assert.Equal("Failed", await pipeline.FinishAsync(failed));
        Assert.Equal(0, await occupied.ScalarAsync("SELECT COUNT(*) FROM sys.tables WHERE name = 'OrderLines'"));

        // With another target the committed one stays visible and nothing is unknown.
        var both = await pipeline.SubmitAsync("Orders on both", null, free, taken);
        await pipeline.ApproveAsync(both);
        Assert.Equal("PartiallyApplied", await pipeline.FinishAsync(both));
        var states = await pipeline.ReadAsync(db => db.DeploymentTargetStatuses.Where(status => status.DeploymentId == both).ToDictionaryAsync(status => status.TargetId, status => status.Status));
        Assert.Equal(("PartiallyApplied", "Failed"), (states[free], states[taken]));
    }

    private sealed record Outcome(Exception? Error, string? State);

    private sealed class Fixture(Database database) : IAsyncDisposable
    {
        private readonly MigrationRunner runner = new(new SqlExecutor());
        private int version;
        public Database Database => database;

        public static async Task<Fixture> StartAsync()
        {
            var database = await Database.CreateAsync(SqlServerQualification.Connection);
            await database.ExecuteAsync(Schema);
            foreach (var module in Modules) await database.ExecuteAsync(module);
            return new(database);
        }

        public async Task<Outcome> RunAsync(string script, DryRunMode mode)
        {
            using var folder = new TempFolder();
            folder.Write($"{++version:0000}_script.sql", script);
            string? state = null;
            var observer = new MigrationRunObserver(Guid.NewGuid(), (_, _, _) => Task.FromResult(Guid.NewGuid()), (_, result, _) => { state = result; return Task.CompletedTask; });
            var error = await Record.ExceptionAsync(() => runner.RunUpAsync(database.ConnectionString, new MigrationParser().Load(folder.Migrations), null, mode, "tester", observer: observer));
            return new(error, state);
        }

        // The hold that every later write to this database looks for.
        public async Task<string?> ReceiptAsync()
        {
            await using var connection = new SqlConnection(database.ConnectionString);
            return await connection.ExecuteScalarAsync<string>("SELECT TOP 1 state FROM dbo.__schema_migration_steps ORDER BY started_at DESC");
        }

        public ValueTask DisposeAsync() => database.DisposeAsync();
    }
}
