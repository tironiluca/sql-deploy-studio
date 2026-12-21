using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;
using SqlDatabase = SqlDeploy.Api.Tests.MigrationIntegritySqlTests.Database;

namespace SqlDeploy.Api.Tests;

// Bounded SQL output and per-server limits. The SQL-backed tests opt in with
// SQLDEPLOY_TEST_SQL_CONNECTION and only use their own disposable databases.
public sealed class ExecutionControlsTests
{
    private static string Configured => SqlServerQualification.Connection;

    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value)).Build();

    // ---- SqlOutputBuffer ----

    [Fact]
    public void OutputWithinTheLimitsIsKeptAndNotMarkedTruncated()
    {
        var buffer = new SqlOutputBuffer(null);
        buffer.Add("one"); buffer.Row("two");
        Assert.Equal(["one", "two"], buffer.Finish());
        Assert.False(buffer.Truncated);
    }

    [Fact]
    public void RowsStopBeingCapturedAtTheConfiguredLimitAndTheTruncationIsReported()
    {
        var buffer = new SqlOutputBuffer(Config(("Deployment:MaxOutputRowsPerStep", "3")));
        var captured = 0;
        while (buffer.CanCaptureRow) { buffer.Row("row " + captured++); }
        buffer.Omitted();

        Assert.Equal(3, captured);
        var lines = buffer.Finish();
        Assert.Equal(4, lines.Count);
        Assert.Contains("truncated", lines[^1]);
        Assert.True(buffer.Truncated);
    }

    [Fact]
    public void ALongLineIsShortenedAndMarked()
    {
        var buffer = new SqlOutputBuffer(null);
        buffer.Add(new string('x', 10000));
        var line = buffer.Snapshot().Single();
        Assert.EndsWith(" [truncated]", line);
        Assert.True(line.Length < 5000);
        Assert.True(buffer.Truncated);
    }

    [Fact]
    public void TheCharacterBudgetAppliesAcrossLines()
    {
        var buffer = new SqlOutputBuffer(Config(("Deployment:MaxOutputCharactersPerStep", "1024")));
        for (var i = 0; i < 100; i++) buffer.Add(new string('y', 100));
        Assert.True(buffer.Snapshot().Sum(line => line.Length) <= 1024 + " [truncated]".Length);
        Assert.False(buffer.CanCaptureRow);
        Assert.True(buffer.Truncated);
    }

    [Fact]
    public void AtMostTwoThousandLinesAreKept()
    {
        var buffer = new SqlOutputBuffer(null);
        for (var i = 0; i < 3000; i++) buffer.Add("x");
        Assert.Equal(2000, buffer.Snapshot().Count);
        Assert.Equal(2001, buffer.Finish().Count);
    }

    // ---- ServerExecutionLimiter ----

    [Fact]
    public async Task ASlotBeyondTheLimitWaitsUntilAnotherIsReleased()
    {
        var limiter = new ServerExecutionLimiter(2);
        var first = await limiter.AcquireAsync("sql1", CancellationToken.None);
        await using var second = await limiter.AcquireAsync("sql1", CancellationToken.None);

        var third = limiter.AcquireAsync("sql1", CancellationToken.None);
        await Task.Delay(200);
        Assert.False(third.IsCompleted);

        await first.DisposeAsync();
        await using var granted = await third.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task ServersAreLimitedIndependentlyAndWithoutRegardToCase()
    {
        var limiter = new ServerExecutionLimiter(1);
        await using var held = await limiter.AcquireAsync("SQL1", CancellationToken.None);

        await using var other = await limiter.AcquireAsync("sql2", CancellationToken.None);
        var sameServer = limiter.AcquireAsync("sql1", CancellationToken.None);
        await Task.Delay(200);
        Assert.False(sameServer.IsCompleted);

        await held.DisposeAsync();
        await using var granted = await sameServer.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task ReleasingASlotTwiceFreesOnlyOne()
    {
        var limiter = new ServerExecutionLimiter(1);
        var slot = await limiter.AcquireAsync("sql1", CancellationToken.None);
        await slot.DisposeAsync(); await slot.DisposeAsync();

        await using var again = await limiter.AcquireAsync("sql1", CancellationToken.None);
        var blocked = limiter.AcquireAsync("sql1", CancellationToken.None);
        await Task.Delay(200);
        Assert.False(blocked.IsCompleted);
    }

    [Fact]
    public async Task ACallerWaitingForASlotCanBeCancelledWithoutConsumingOne()
    {
        var limiter = new ServerExecutionLimiter(1);
        var held = await limiter.AcquireAsync("sql1", CancellationToken.None);
        using var cancel = new CancellationTokenSource();

        var waiting = limiter.AcquireAsync("sql1", cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);

        await held.DisposeAsync();
        await using var granted = await limiter.AcquireAsync("sql1", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
    }

    // ---- Real SQL Server ----

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task LargeResultSetsAreBoundedAndReportTruncation()
    {
        await using var database = await SqlDatabase.CreateAsync(Configured);
        var executor = new SqlExecutor(Config(("Deployment:MaxOutputRowsPerStep", "50")));

        var result = await executor.ExecuteAsync(database.ConnectionString,
            "SELECT TOP (5000) o.object_id AS id, o.name FROM sys.all_objects o CROSS JOIN sys.all_objects p", DryRunMode.None);

        Assert.True(result.Ok, result.Error);
        Assert.Equal(50, result.Output.Count(line => line.Contains(" | ") && !line.StartsWith("Result set")));
        Assert.Contains(result.Output, line => line.Contains("truncated by configured"));
        Assert.Equal("SQL completed successfully.", result.Output[^2]);
    }

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task UnusualColumnTypesAreFormattedAndOversizedValuesAreShortened()
    {
        await using var database = await SqlDatabase.CreateAsync(Configured);

        var executor = new SqlExecutor();

        var narrow = await executor.ExecuteAsync(database.ConnectionString,
            @"SELECT CAST(7 AS int) AS i, CAST('<a><b>1</b></a>' AS xml) AS x, CAST(0x0102 AS varbinary(max)) AS bin,
                     NEWID() AS g, SYSUTCDATETIME() AS dt, CAST(1.5 AS decimal(9,2)) AS d, CAST(1 AS bit) AS flag,
                     CAST(NULL AS int) AS nothing, CAST(42 AS sql_variant) AS v", DryRunMode.None);
        Assert.True(narrow.Ok, narrow.Error);
        var row = narrow.Output.Single(line => line.StartsWith("7 | "));
        Assert.Contains("<a><b>1</b></a>", row);
        Assert.Contains("| 0x0102 |", row);
        Assert.Contains("| 1.50 |", row);
        Assert.Contains("| NULL |", row);
        Assert.DoesNotContain(narrow.Output, line => line.Contains("truncated"));

        var wide = await executor.ExecuteAsync(database.ConnectionString,
            "SELECT REPLICATE(CONVERT(nvarchar(max), N'ab'), 5000) AS big_text, REPLICATE(CONVERT(varbinary(max), 0xAB), 5000) AS big_bin", DryRunMode.None);
        Assert.True(wide.Ok, wide.Error);
        Assert.Contains(wide.Output, line => line.Contains("[truncated]"));
        Assert.All(wide.Output, line => Assert.True(line.Length <= 4096 + " [truncated]".Length));
        Assert.Contains(wide.Output, line => line.Contains("truncated by configured"));
    }

    [SqlServerTheory]
    [Trait("Qualification", "SqlServer")]
    [InlineData(1, false)]
    [InlineData(2, true)]
    public async Task ServerLimitsHoldLaterRunsOnTheSameServerUntilThereIsCapacity(int limit, bool secondRunsAlongside)
    {
        await using var first = await SqlDatabase.CreateAsync(Configured);
        await using var second = await SqlDatabase.CreateAsync(Configured);
        using var slow = new TempFolder(); using var quick = new TempFolder();
        slow.Write("0001_slow.sql", "CREATE TABLE dbo.Slow(Id int); WAITFOR DELAY '00:00:03';");
        quick.Write("0001_quick.sql", "CREATE TABLE dbo.Quick(Id int);");
        var runner = new MigrationRunner(new SqlExecutor(), Config(("Deployment:MaxConcurrentTargetsPerServer", limit.ToString())));
        var parser = new MigrationParser();
        var firstApplying = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondApplying = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var firstRun = runner.RunUpAsync(first.ConnectionString, parser.Load(slow.Migrations), null, DryRunMode.None, "a",
            message => { if (message.StartsWith("Applying")) firstApplying.TrySetResult(); return Task.CompletedTask; });
        await firstApplying.Task.WaitAsync(TimeSpan.FromSeconds(15));
        var secondRun = runner.RunUpAsync(second.ConnectionString, parser.Load(quick.Migrations), null, DryRunMode.None, "b",
            message => { if (message.StartsWith("Applying")) secondApplying.TrySetResult(); return Task.CompletedTask; });

        var startedWhileFirstRuns = await Task.WhenAny(secondApplying.Task, Task.Delay(1500)) == secondApplying.Task;
        Assert.Equal(secondRunsAlongside, startedWhileFirstRuns);

        await Task.WhenAll(firstRun, secondRun);
        Assert.Equal(1, await second.ScalarAsync("SELECT COUNT(*) FROM sys.tables WHERE name='Quick'"));
    }

    // The test connection holds the gate until the migration is cancelled. The
    // migration takes a second lock after its DDL, in the same batch that waits
    // on the gate. APPLOCK_TEST observes that checkpoint without server-wide DMV access.
    [SqlServerTheory]
    [Trait("Qualification", "SqlServer")]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task CancellingAnInFlightMigrationPreservesOnlyExternalEffectsAndRequiresReconciliation(
        bool external, int expectedTableCount)
    {
        await using var database = await SqlDatabase.CreateAsync(Configured);
        using var folder = new TempFolder();
        const string createTable = "CREATE TABLE dbo.CancellationEffect(Id int);";
        const string checkpoint = """
            DECLARE @result int;
            EXEC @result = sys.sp_getapplock @Resource = N'SqlDeploy.Tests.CancellationStarted',
                @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 0;
            IF @result < 0 THROW 51000, 'Could not signal the cancellation checkpoint.', 1;

            EXEC sys.sp_getapplock @Resource = N'SqlDeploy.Tests.CancellationGate',
                @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 30000;
            THROW 51001, 'The SQL command reached the end of the cancellation gate.', 1;
            """;
        var ddl = external ? $"-- +migrate Transaction External\n{createTable}\nGO" : createTable;
        folder.Write("0001_cancel.sql", $"{ddl}\n{checkpoint}");

        await using var gate = new SqlConnection(database.ConnectionString);
        await gate.OpenAsync();
        await using var acquireGate = gate.CreateCommand();
        acquireGate.CommandText = """
            DECLARE @result int;
            EXEC @result = sys.sp_getapplock @Resource = N'SqlDeploy.Tests.CancellationGate',
                @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 0;
            SELECT @result;
            """;
        Assert.Equal(0, Assert.IsType<int>(await acquireGate.ExecuteScalarAsync()));

        await using var observeCheckpoint = gate.CreateCommand();
        observeCheckpoint.CommandText = "SELECT APPLOCK_TEST('public', N'SqlDeploy.Tests.CancellationStarted', 'Exclusive', 'Session');";
        var states = new List<string>();
        using var cancel = new CancellationTokenSource();
        var runner = new MigrationRunner(new SqlExecutor());
        var migrations = new MigrationParser().Load(folder.Migrations);
        var run = runner.RunUpAsync(database.ConnectionString, migrations, null, DryRunMode.None, "tester",
            ct: cancel.Token, observer: Observer(states));

        try
        {
            using var checkpointDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (Assert.IsType<int>(await observeCheckpoint.ExecuteScalarAsync(checkpointDeadline.Token)) != 0)
            {
                Assert.False(run.IsCompleted, "The migration ended before reaching the SQL checkpoint.");
                await Task.Delay(TimeSpan.FromMilliseconds(50), checkpointDeadline.Token);
            }

            Assert.False(run.IsCompleted, "The migration must still be running when cancelled.");
            cancel.Cancel();
            await Assert.ThrowsAsync<MigrationOutcomeUnknownException>(() => run.WaitAsync(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            // Drain the run before disposing the database on assertion failure.
            cancel.Cancel();
            await ((Task)run).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        Assert.Equal([StepStates.NeedsReconciliation], states);
        Assert.Equal(expectedTableCount, await database.ScalarAsync("SELECT COUNT(*) FROM sys.tables WHERE name='CancellationEffect'"));
        Assert.Equal(0, await database.ScalarAsync("SELECT COUNT(*) FROM dbo.__schema_migrations"));
        Assert.Equal(1, await database.ScalarAsync("SELECT COUNT(*) FROM dbo.__schema_migration_steps WHERE state='Running'"));

        var blocked = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            runner.RunUpAsync(database.ConnectionString, migrations, null, DryRunMode.None, "tester"));
        Assert.Contains("unresolved", blocked.Message);
    }

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task CancellingBetweenMigrationsStopsCleanlyAndTheDatabaseIsNotBlocked()
    {
        await using var database = await SqlDatabase.CreateAsync(Configured);
        using var folder = new TempFolder();
        folder.Write("0001_first.sql", "CREATE TABLE dbo.First(Id int);");
        folder.Write("0002_second.sql", "CREATE TABLE dbo.Second(Id int);");
        var states = new List<string>();
        using var cancel = new CancellationTokenSource();
        var observer = Observer(states, state => { if (state == StepStates.Committed) cancel.Cancel(); });
        var runner = new MigrationRunner(new SqlExecutor());
        var parser = new MigrationParser();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            runner.RunUpAsync(database.ConnectionString, parser.Load(folder.Migrations), null, DryRunMode.None, "tester", null, null, cancel.Token, observer));

        Assert.Equal([StepStates.Committed], states);
        Assert.Equal(1, await database.ScalarAsync("SELECT COUNT(*) FROM sys.tables WHERE name='First'"));
        Assert.Equal(0, await database.ScalarAsync("SELECT COUNT(*) FROM sys.tables WHERE name='Second'"));
        // The first migration is recorded, so a new request resumes from reconciled history.
        Assert.Equal(["0002"], await runner.RunUpAsync(database.ConnectionString, parser.Load(folder.Migrations), null, DryRunMode.None, "tester"));
    }

    private static MigrationRunObserver Observer(List<string> states, Action<string>? onFinish = null) =>
        new(Guid.NewGuid(), (_, _, _) => Task.FromResult(Guid.NewGuid()),
            (_, state, _) => { states.Add(state); onFinish?.Invoke(state); return Task.CompletedTask; });
}
