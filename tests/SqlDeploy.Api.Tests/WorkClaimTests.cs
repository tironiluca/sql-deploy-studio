using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class WorkClaimTests
{
    private static readonly TimeSpan Long = TimeSpan.FromMinutes(5);

    [Fact]
    public void SharedClaimsAreOffUnlessConfigured()
    {
        var claims = new WorkClaims(null!, new ConfigurationBuilder().Build(), NullLogger<WorkClaims>.Instance);
        Assert.False(claims.Shared);
        Assert.Equal(TimeSpan.FromSeconds(90), claims.Lease);
    }

    [Fact]
    public async Task ASingleProcessNeverTouchesTheStoreForAClaim()
    {
        // No factory: any store access would throw.
        await using var first = await WorkClaims.Disabled.AcquireAsync("work", 1, default);
        await using var second = await WorkClaims.Disabled.AcquireAsync("work", 1, default);
        await second.EnsureHeldAsync(null!, default);
        Assert.Null(second.Token);
        Assert.False(second.Lost.CanBeCanceled);
    }

    [Fact]
    public async Task OnlyOneProcessHoldsAResourceUntilItIsReleased()
    {
        using var store = new Store();
        WorkClaims a = store.Process(Long), b = store.Process(Long);

        var held = await a.TryAcquireAsync("poll-task/1", 1, default);
        Assert.NotNull(held);
        Assert.Null(await b.TryAcquireAsync("poll-task/1", 1, default));
        await using (var other = await b.TryAcquireAsync("poll-task/2", 1, default)) Assert.NotNull(other);

        await held.DisposeAsync();
        await using var next = await b.TryAcquireAsync("poll-task/1", 1, default);
        Assert.NotNull(next);
    }

    [Fact]
    public async Task ManySimultaneousProcessesProduceOneWinner()
    {
        using var store = new Store();
        for (var round = 0; round < 10; round++)
        {
            var resource = "poll-task/" + round;
            var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => Task.Run(() => store.Process(Long).TryAcquireAsync(resource, 1, default))));
            await using var winner = Assert.Single(results, claim => claim is not null);
        }
    }

    [Fact]
    public async Task ServerSlotsAreCountedAcrossProcesses()
    {
        using var store = new Store();
        var a = new ServerExecutionLimiter(2, store.Process(Long));
        var b = new ServerExecutionLimiter(2, store.Process(Long));

        var first = await a.AcquireAsync("SQL1", default);
        await using var second = await b.AcquireAsync("sql1", default);
        var third = b.AcquireAsync("sql1", default);
        await using var elsewhere = await b.AcquireAsync("sql2", default).WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(600);
        Assert.False(third.IsCompleted);

        await first.DisposeAsync();
        await using var granted = await third.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task CancellingAWaitForASharedSlotReturnsTheLocalSlot()
    {
        using var store = new Store();
        var a = new ServerExecutionLimiter(1, store.Process(Long));
        var b = new ServerExecutionLimiter(1, store.Process(Long));
        var held = await a.AcquireAsync("sql1", default);
        using var cancel = new CancellationTokenSource(300);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => b.AcquireAsync("sql1", cancel.Token));

        await held.DisposeAsync();
        await using var granted = await b.AcquireAsync("sql1", default).WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task AnExpiredClaimPassesToTheNextOwnerAndFencesTheOldOne()
    {
        using var store = new Store();
        await using var stale = await store.Process(Long).TryAcquireAsync("poll-run/1", 1, default);
        await store.ExpireAsync("poll-run/1");
        var next = store.Process(Long);
        await using var current = await next.TryAcquireAsync("poll-run/1", 1, default);

        Assert.NotNull(current);
        Assert.NotEqual(stale!.Token, current.Token);
        await using var db = store.CreateDbContext();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await Assert.ThrowsAsync<WorkClaimLostException>(() => stale.EnsureHeldAsync(db, default));
        await current.EnsureHeldAsync(db, default);
        await transaction.RollbackAsync();
        Assert.False(await next.RenewAsync("poll-run/1", stale.Token!, default));

        // A late release by the old owner must not free the new owner's claim.
        await stale.DisposeAsync();
        Assert.Null(await store.Process(Long).TryAcquireAsync("poll-run/1", 1, default));
    }

    [Fact]
    public async Task AnExpiredClaimIsNotRevivedByALateRenewal()
    {
        using var store = new Store();
        var claims = store.Process(Long);
        await using var held = await claims.TryAcquireAsync("poll-run/1", 1, default);
        await store.ExpireAsync("poll-run/1");
        Assert.False(await claims.RenewAsync("poll-run/1", held!.Token!, default));
    }

    [Fact]
    public async Task ARenewedClaimOutlivesItsLease()
    {
        using var store = new Store();
        var lease = TimeSpan.FromSeconds(2);
        await using var held = await store.Process(lease).TryAcquireAsync("poll-run/1", 1, default);
        await Task.Delay(lease * 2);
        Assert.False(held!.Lost.IsCancellationRequested);
        Assert.Null(await store.Process(lease).TryAcquireAsync("poll-run/1", 1, default));
    }

    [Fact]
    public async Task WorkStopsWhenItsClaimWasTakenOrTheStoreIsUnreachable()
    {
        using var store = new Store();
        var lease = TimeSpan.FromSeconds(1);
        await using var taken = await store.Process(lease).TryAcquireAsync("poll-run/1", 1, default);
        await store.ExpireAsync("poll-run/1");
        await WaitAsync(taken!.Lost);

        var unreliable = store.Process(lease);
        await using var isolated = await unreliable.TryAcquireAsync("poll-run/2", 1, default);
        store.Unavailable = true;
        try { await WaitAsync(isolated!.Lost); } finally { store.Unavailable = false; }

        static async Task WaitAsync(CancellationToken lost)
        {
            try { await Task.Delay(TimeSpan.FromSeconds(10), lost); } catch (OperationCanceledException) { }
            Assert.True(lost.IsCancellationRequested);
        }
    }

    // ---- Separate operating system processes ----

    [Fact]
    public async Task CompetingProcessesNeverExceedTheSharedLimit()
    {
        using var store = new Store();
        Directory.CreateDirectory(Path.Combine(store.Root, "active"));
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => ClaimProbe.RunAsync(TimeSpan.FromSeconds(60), "slots", store.Root, "30000", "2", "25")));

        Assert.All(results, result => Assert.True(result.ExitCode == 0, $"Exit {result.ExitCode}: {result.Error}"));
        var observed = results.SelectMany(result => result.Output).Select(int.Parse).ToArray();
        Assert.Equal(100, observed.Length);
        Assert.InRange(observed.Max(), 1, 2);
        await using var db = store.CreateDbContext();
        Assert.False(await db.WorkClaims.AnyAsync());
    }

    [Fact]
    public async Task AKilledProcessLosesItsClaimOnlyAfterTheLease()
    {
        using var store = new Store();
        using var probe = ClaimProbe.Start("hold", store.Root, "4000", "poll-run/1");
        try
        {
            Assert.Equal("held", await probe.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30)));
            var claims = store.Process(TimeSpan.FromSeconds(4));
            Assert.Null(await claims.TryAcquireAsync("poll-run/1", 1, default));
            probe.Kill(entireProcessTree: true);
            await probe.WaitForExitAsync();
            Assert.Null(await claims.TryAcquireAsync("poll-run/1", 1, default));
            await using var recovered = await claims.AcquireAsync("poll-run/1", 1, default).WaitAsync(TimeSpan.FromSeconds(15));
            Assert.NotNull(recovered.Token);
        }
        finally { if (!probe.HasExited) probe.Kill(entireProcessTree: true); }
    }

    // ---- Real SQL Server ----

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task TwoRunnersShareOneServerLimitAcrossDatabases()
    {
        using var store = new Store();
        await using var first = await MigrationIntegritySqlTests.Database.CreateAsync(SqlServerQualification.Connection);
        await using var second = await MigrationIntegritySqlTests.Database.CreateAsync(SqlServerQualification.Connection);
        var migration = Script("WAITFOR DELAY '00:00:02'; CREATE TABLE dbo.Slot(Id int);");
        MigrationRunner Runner() => new(new SqlExecutor(), new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Deployment:MaxConcurrentTargetsPerServer"] = "1" }).Build(), store.Process(Long));

        var timer = Stopwatch.StartNew();
        await Task.WhenAll(new[] { first, second }.Select(database => Runner().RunUpAsync(database.ConnectionString, [migration], null, DryRunMode.None, "claims")));

        // Two databases have no lock in common, so only the shared slot serializes them.
        Assert.True(timer.Elapsed >= TimeSpan.FromSeconds(4), $"Both runs finished in {timer.Elapsed.TotalSeconds:0.0} seconds.");
        Assert.True(await ExistsAsync(first, "Slot") && await ExistsAsync(second, "Slot"));
    }

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task LosingAServerSlotStopsActiveSqlAndRollsItBack()
    {
        using var store = new Store();
        await using var database = await MigrationIntegritySqlTests.Database.CreateAsync(SqlServerQualification.Connection);
        var runner = new MigrationRunner(new SqlExecutor(), new ConfigurationBuilder().Build(), store.Process(TimeSpan.FromSeconds(2)));
        var run = runner.RunUpAsync(database.ConnectionString, [Script("CREATE TABLE dbo.Lost(Id int); WAITFOR DELAY '00:00:30';")], null, DryRunMode.None, "claims");
        await Task.Delay(1000);
        await store.ExpireAllAsync();

        // Like any interrupted active SQL, this needs reconciliation before a retry.
        await Assert.ThrowsAsync<MigrationOutcomeUnknownException>(() => run.WaitAsync(TimeSpan.FromSeconds(20)));
        Assert.False(await ExistsAsync(database, "Lost"));
        Assert.Empty(await runner.GetAppliedVersionsAsync(database.ConnectionString));
    }

    private static Migration Script(string sql) => new("0001", sql, "SELECT 1;", new byte[32], "0001_claims.sql");
    private static async Task<bool> ExistsAsync(MigrationIntegritySqlTests.Database database, string table) =>
        await database.ScalarAsync($"SELECT COUNT(*) FROM sys.tables WHERE name = '{table}'") == 1;

    internal sealed class Store : IDbContextFactory<AppDbContext>, IDisposable
    {
        private readonly DbContextOptions<AppDbContext> options;
        private readonly TempFolder folder = new();
        public string Root => folder.Path;
        public bool Unavailable { get; set; }

        // The application pools its connections; without pooling, files can be deleted at once.
        public Store(bool pooling = false)
        {
            options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite($"Data Source={Path.Combine(Root, "app.db")};Pooling={pooling}").Options;
            using var db = CreateDbContext();
            db.Database.Migrate();
        }

        // Each instance has its own gates and owner, like a separate process.
        public WorkClaims Process(TimeSpan lease) => new(this, true, lease, NullLogger.Instance);
        public AppDbContext CreateDbContext() => Unavailable ? throw new IOException("The store is unavailable.") : new(options);

        public async Task ExpireAsync(string resource)
        {
            await using var db = CreateDbContext();
            Assert.Equal(1, await db.WorkClaims.Where(c => c.Resource == resource).ExecuteUpdateAsync(s => s.SetProperty(c => c.ExpiresAtUtc, DateTime.UtcNow.AddSeconds(-1))));
        }

        public async Task ExpireAllAsync()
        {
            await using var db = CreateDbContext();
            Assert.NotEqual(0, await db.WorkClaims.ExecuteUpdateAsync(s => s.SetProperty(c => c.ExpiresAtUtc, DateTime.UtcNow.AddSeconds(-1))));
        }

        public void Dispose()
        {
            using (var db = new AppDbContext(options)) Microsoft.Data.Sqlite.SqliteConnection.ClearPool((Microsoft.Data.Sqlite.SqliteConnection)db.Database.GetDbConnection());
            folder.Dispose();
        }
    }
}

internal static class ClaimProbe
{
    internal static Process Start(params string[] arguments)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath is { } host && Path.GetFileNameWithoutExtension(host) == "dotnet" ? host : "dotnet")
        { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "SqlDeploy.ClaimProbe.dll"));
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        return Process.Start(start)!;
    }

    internal static async Task<(int ExitCode, string[] Output, string Error)> RunAsync(TimeSpan timeout, params string[] arguments)
    {
        using var process = Start(arguments);
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var limit = new CancellationTokenSource(timeout);
        try { await process.WaitForExitAsync(limit.Token); }
        catch (OperationCanceledException) { process.Kill(entireProcessTree: true); throw new TimeoutException("A competing process did not finish."); }
        return (process.ExitCode, (await output).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), await error);
    }
}
