using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

// Each worker below has its own gates, so it can only see another worker
// through the metadata store, exactly like a second API process.
public sealed partial class SchemaPollingTests
{
    private static WorkClaims Shared(PollingFixture fixture, double leaseSeconds = 300) => new(fixture, true, TimeSpan.FromSeconds(leaseSeconds), NullLogger.Instance);

    [Fact]
    public async Task ProcessesSharingAStoreClaimADueTaskOnce()
    {
        await using var fixture = await PollingFixture.CreateAsync();
        var task = await fixture.AddTaskAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var captures = 0;
        var workers = Enumerable.Range(0, 6).Select(_ => fixture.Worker(async (_, _) => { Interlocked.Increment(ref captures); await release.Task; return [Schema(1)]; }, claims: Shared(fixture))).ToArray();
        try
        {
            await Task.WhenAll(workers.Select(worker => Task.Run(() => worker.ProcessDueTasksAsync(default))));
            // Whoever lost must also be refused while the winner is still reading.
            foreach (var worker in workers) await Assert.ThrowsAsync<InvalidOperationException>(() => worker.RunNowAsync(task.Id, default));
            var run = Assert.Single(await fixture.ReadRunsAsync(task.Id));
            Assert.Equal("Capturing", run.Status);
            Assert.NotNull(run.ClaimToken);
            release.SetResult();
            await fixture.WaitForAsync(run.Id, r => r.Status == "Pending");
            Assert.Equal(1, captures);
        }
        finally { release.TrySetResult(); foreach (var worker in workers) worker.Dispose(); }
    }

    [Fact]
    public async Task AStartingProcessLeavesRunsOwnedByALiveProcessAlone()
    {
        await using var fixture = await PollingFixture.CreateAsync();
        var task = await fixture.AddTaskAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var owner = fixture.Worker(async (_, _) => { await release.Task; return [Schema(1)]; }, claims: Shared(fixture));
        using var starting = fixture.Worker(claims: Shared(fixture));
        var id = await owner.RunNowAsync(task.Id, default);

        await starting.RecoverAsync(default);
        await starting.ProcessRetriesAsync(default);
        Assert.Equal("Capturing", (await fixture.ReadRunAsync(id)).Status);

        release.SetResult();
        await fixture.WaitForAsync(id, r => r.Status == "Pending" && r.CaptureJson != null);
    }

    [Fact]
    public async Task ARunWhoseOwnerLostItsLeaseIsRecoveredAndTheOwnerCannotOverwriteIt()
    {
        await using var fixture = await PollingFixture.CreateAsync();
        var task = await fixture.AddTaskAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // The stalled owner ignores cancellation, like a process paused by its host.
        using var stalled = fixture.Worker(async (_, _) => { entered.SetResult(); await resume.Task; return [Schema(1)]; }, claims: Shared(fixture));
        var id = await stalled.RunNowAsync(task.Id, default);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var first = (await fixture.ReadRunAsync(id)).ClaimToken;
        await ExpireClaimsAsync(fixture);

        var recapture = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var other = fixture.Worker(async (_, _) => { await recapture.Task; return [Schema(2)]; }, claims: Shared(fixture));
        await other.RecoverAbandonedAsync(default);
        var recovered = await fixture.ReadRunAsync(id);
        Assert.Equal("CaptureRetry", recovered.Status);
        Assert.NotEqual(first, recovered.ClaimToken);

        // The new owner returns the run to Capturing, the status the stalled owner
        // still remembers. Only the claim token tells the two apart.
        var retry = other.ProcessRetriesAsync(default);
        await fixture.WaitForAsync(id, r => r.Status == "Capturing");
        resume.SetResult();
        await Task.Delay(500);
        Assert.Equal("Capturing", (await fixture.ReadRunAsync(id)).Status);

        recapture.SetResult();
        await retry;
        await fixture.WaitForAsync(id, r => r.CaptureJson != null);
        Assert.Contains("Version2", (await fixture.ReadRunAsync(id)).CaptureJson);
        Assert.Equal(2, (await fixture.ReadRunAsync(id)).CaptureAttemptCount);
    }

    [Fact]
    public async Task CancellingThroughAnotherProcessStopsTheActiveCapture()
    {
        await using var fixture = await PollingFixture.CreateAsync();
        var task = await fixture.AddTaskAsync();
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var owner = fixture.Worker(async (_, ct) =>
        {
            try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { stopped.SetResult(); throw; }
            return [Schema(1)];
        }, claims: Shared(fixture));
        using var other = fixture.Worker(claims: Shared(fixture));
        var id = await owner.RunNowAsync(task.Id, default);
        await fixture.WaitForAsync(id, r => r.CaptureAttemptCount == 1);

        await other.CancelRunAsync(task.Id, id, default);
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("Cancelled", (await fixture.ReadRunAsync(id)).Status);
    }

    [Fact]
    public async Task APublicationClaimedElsewhereIsLeftToItsOwner()
    {
        await using var fixture = await PollingFixture.CreateAsync();
        await fixture.UseLocalGitAsync();
        var task = await fixture.AddTaskAsync();
        var run = await fixture.AddPendingAsync(task.Id, Schema(1));
        using var worker = fixture.Worker(claims: Shared(fixture));

        await using (await Shared(fixture).AcquireAsync("poll-run/" + run.Id.ToString("N"), 1, default))
        {
            await worker.ProcessRetriesAsync(default);
            Assert.Equal(0, (await fixture.ReadRunAsync(run.Id)).AttemptCount);
        }
        await worker.ProcessRetriesAsync(default);
        Assert.Equal("Published", (await fixture.ReadRunAsync(run.Id)).Status);
    }

    [Fact]
    public async Task SeparateProcessesPublishEveryTaskOnceToOneBranch()
    {
        await using var fixture = await PollingFixture.CreateAsync();
        await fixture.UseLocalGitAsync();
        Directory.CreateDirectory(Path.Combine(fixture.Root, "captures"));
        var tasks = new List<SchemaPollingTask>();
        for (var i = 0; i < 6; i++) tasks.Add(await fixture.AddTaskAsync());
        await NameConnectionsAsync(fixture);

        var results = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => ClaimProbe.RunAsync(TimeSpan.FromSeconds(90), "poll", fixture.Root, "30000", "60", "50")));

        Assert.All(results, result => Assert.True(result.ExitCode == 0, $"Exit {result.ExitCode}: {result.Error}"));
        Assert.Equal(6, Directory.GetFiles(Path.Combine(fixture.Root, "captures")).Length);
        foreach (var task in tasks)
        {
            var run = Assert.Single(await fixture.ReadRunsAsync(task.Id));
            Assert.Equal("Published", run.Status);
            // A second attempt would mean two processes pushed the branch at once.
            Assert.Equal(1, run.AttemptCount);
        }
        // The seed commit plus one per task.
        Assert.Equal("7", (await fixture.GitAsync(fixture.RemotePath, "rev-list", "--count", "schema-history")).Trim());
    }

    [Fact]
    public async Task AKilledProcessLeavesARunThatAnotherProcessFinishesOnce()
    {
        await using var fixture = await PollingFixture.CreateAsync();
        await fixture.UseLocalGitAsync();
        Directory.CreateDirectory(Path.Combine(fixture.Root, "captures"));
        var task = await fixture.AddTaskAsync();

        using var killed = ClaimProbe.Start("poll", fixture.Root, "3000", "60", "60000");
        try { Assert.Equal("captured", await killed.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30))); }
        finally { killed.Kill(entireProcessTree: true); await killed.WaitForExitAsync(); }
        Assert.Equal("Capturing", Assert.Single(await fixture.ReadRunsAsync(task.Id)).Status);

        var survivor = await ClaimProbe.RunAsync(TimeSpan.FromSeconds(60), "poll", fixture.Root, "3000", "45", "50");

        Assert.True(survivor.ExitCode == 0, survivor.Error);
        var run = Assert.Single(await fixture.ReadRunsAsync(task.Id));
        Assert.Equal("Published", run.Status);
        Assert.Equal(2, run.CaptureAttemptCount);
        Assert.Equal("2", (await fixture.GitAsync(fixture.RemotePath, "rev-list", "--count", "schema-history")).Trim());
    }

    private static async Task ExpireClaimsAsync(PollingFixture fixture)
    {
        await using var db = fixture.CreateDbContext();
        await db.WorkClaims.ExecuteUpdateAsync(s => s.SetProperty(c => c.ExpiresAtUtc, DateTime.UtcNow.AddSeconds(-1)));
    }

    // Tasks export to a folder named after their connection.
    private static async Task NameConnectionsAsync(PollingFixture fixture)
    {
        await using var db = fixture.CreateDbContext();
        var number = 0;
        foreach (var target in await db.Targets.ToListAsync()) target.Name = $"Sample DB {++number}";
        await db.SaveChangesAsync();
    }
}
