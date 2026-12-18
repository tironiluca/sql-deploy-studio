using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SqlDeploy.Api.Controllers;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class DeploymentSchedulingTests : IDisposable
{
    private readonly TestAppDb _app = new();
    private readonly TempFolder _folder = new();
    private readonly RecordingNotifier _notifier = new();
    private readonly AppDbContext _db;
    private readonly DeploymentsController _controller;

    public DeploymentSchedulingTests()
    {
        _db = _app.CreateDbContext();
        // No DeploymentService: none of these paths may start an execution.
        _controller = new DeploymentsController(_db, null!, new MigrationParser(), new TestWebEnvironment(_folder.Path), _notifier);
    }

    private static DeploymentRequest Apply(DateTime? at) => new(DeployMode.Apply, [Guid.NewGuid()], ["0001"], null, at);

    [Fact]
    public async Task ASchedulingApplyWaitsForApprovalAndRemembersItsTime()
    {
        var at = DateTime.UtcNow.AddHours(3);
        Assert.IsType<OkObjectResult>(await _controller.Create(Apply(at)));
        var d = await _db.Deployments.SingleAsync();
        Assert.Equal(DeploymentStatuses.PendingApproval, d.Status);
        Assert.Equal(at, d.ScheduledForUtc);
        Assert.Contains(_notifier.Events, e => e.Kind == NotificationKinds.ApprovalRequested && e.Facts!.Any(f => f.Key == "Scheduled for (UTC)"));
    }

    // The app database returns unspecified-kind DateTimes, which serialize without a zone and which
    // a browser then reads as local time. Scheduled and cancellation instants must say they are UTC.
    [Fact]
    public async Task ScheduledAndCancelledInstantsAreReturnedAsUtc()
    {
        var at = DateTime.UtcNow.AddHours(5);
        var d = await Seed(DeploymentStatuses.Scheduled, at, requestedBy: "api");
        await _controller.Cancel(d.Id, null);
        _db.ChangeTracker.Clear();

        var summary = Assert.Single(Assert.IsAssignableFrom<IEnumerable<DeploymentSummaryView>>(Assert.IsType<OkObjectResult>(await _controller.List()).Value));
        Assert.Equal(DateTimeKind.Utc, summary.ScheduledForUtc!.Value.Kind);

        var detail = Assert.IsType<DeploymentDetailView>(Assert.IsType<OkObjectResult>(await _controller.Get(d.Id)).Value);
        Assert.Equal(DateTimeKind.Utc, detail.ScheduledForUtc!.Value.Kind);
        Assert.Equal(DateTimeKind.Utc, detail.CancelledAt!.Value.Kind);
        Assert.Equal(at.Ticks, detail.ScheduledForUtc.Value.Ticks);
        var json = System.Text.Json.JsonSerializer.Serialize(detail);
        Assert.Matches("\"ScheduledForUtc\":\"[^\"]+Z\"", json);
    }

    [Fact]
    public async Task AnUnspecifiedKindTimeIsTreatedAsUtc()
    {
        var at = DateTime.SpecifyKind(DateTime.UtcNow.AddHours(2), DateTimeKind.Unspecified);
        await _controller.Create(Apply(at));
        var stored = await _db.Deployments.AsNoTracking().SingleAsync();
        Assert.Equal(at.Ticks, stored.ScheduledForUtc!.Value.Ticks);
    }

    [Fact]
    public async Task DryRunsCannotBeScheduled()
    {
        var result = await _controller.Create(new DeploymentRequest(DeployMode.DryRunTransaction, [Guid.NewGuid()], ["0001"], null, DateTime.UtcNow.AddHours(1)));
        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Empty(await _db.Deployments.ToListAsync());
    }

    [Theory]
    [InlineData(-10)]
    [InlineData(61 * 24 * 60)]
    public async Task ATimeInThePastOrFarAheadIsRejected(int minutesFromNow)
    {
        Assert.IsType<BadRequestObjectResult>(await _controller.Create(Apply(DateTime.UtcNow.AddMinutes(minutesFromNow))));
        Assert.Empty(await _db.Deployments.ToListAsync());
    }

    [Fact]
    public async Task ApprovingAFutureDeploymentHoldsItAsScheduledInsteadOfStartingIt()
    {
        var d = await Seed(DeploymentStatuses.PendingApproval, DateTime.UtcNow.AddHours(2));
        var result = Assert.IsType<OkObjectResult>(await _controller.Approve(d.Id));
        Assert.Contains("Scheduled", result.Value!.ToString());
        _db.ChangeTracker.Clear();
        var stored = await _db.Deployments.SingleAsync();
        Assert.Equal(DeploymentStatuses.Scheduled, stored.Status);
        Assert.NotNull(stored.ApprovedAt);
        Assert.Contains(_notifier.Events, e => e.Kind == NotificationKinds.DeploymentScheduled);
    }

    [Fact]
    public async Task ApprovingAfterTheScheduledWindowHasLongPassedIsRefusedInsteadOfRunningLate()
    {
        var d = await Seed(DeploymentStatuses.PendingApproval, DateTime.UtcNow.AddHours(-9));

        var result = Assert.IsType<ConflictObjectResult>(await _controller.Approve(d.Id));

        Assert.Contains("has passed", result.Value!.ToString());
        _db.ChangeTracker.Clear();
        var stored = await _db.Deployments.SingleAsync();
        Assert.Equal(DeploymentStatuses.PendingApproval, stored.Status);
        Assert.Null(stored.ApprovedBy);
    }

    [Fact]
    public async Task CancellingAPendingOrScheduledDeploymentRecordsWhoAndWhy()
    {
        foreach (var status in new[] { DeploymentStatuses.PendingApproval, DeploymentStatuses.Scheduled })
        {
            var d = await Seed(status, DateTime.UtcNow.AddHours(1), requestedBy: "api");
            Assert.IsType<OkObjectResult>(await _controller.Cancel(d.Id, new CancelDeploymentDto("  change of plan ")));
            await using var check = _app.CreateDbContext();
            var stored = await check.Deployments.SingleAsync(x => x.Id == d.Id);
            Assert.Equal(DeploymentStatuses.Cancelled, stored.Status);
            Assert.Equal("api", stored.CancelledBy);
            Assert.Equal("change of plan", stored.CancelReason);
            Assert.NotNull(stored.CancelledAt);
        }
        Assert.Equal(2, _notifier.Events.Count(e => e.Kind == NotificationKinds.DeploymentCancelled));
    }

    [Theory]
    [InlineData(DeploymentStatuses.Succeeded)]
    [InlineData(DeploymentStatuses.Failed)]
    [InlineData(DeploymentStatuses.NeedsReconciliation)]
    [InlineData(DeploymentStatuses.Cancelled)]
    public async Task AFinishedDeploymentCannotBeCancelled(string status)
    {
        var d = await Seed(status, null, requestedBy: "api");
        Assert.IsType<ConflictObjectResult>(await _controller.Cancel(d.Id, null));
        _db.ChangeTracker.Clear();
        Assert.Equal(status, (await _db.Deployments.SingleAsync()).Status);
    }

    [Fact]
    public async Task ACancelledQueuedDeploymentIsWithdrawnBeforeAWorkerCanClaimIt()
    {
        var d = await Seed(DeploymentStatuses.Queued, null, requestedBy: "api");
        Assert.IsType<OkObjectResult>(await _controller.Cancel(d.Id, new CancelDeploymentDto("wrong target")));
        await using var check = _app.CreateDbContext();
        var stored = await check.Deployments.SingleAsync();
        Assert.Equal(DeploymentStatuses.Cancelled, stored.Status);
        Assert.Equal("wrong target", stored.CancelReason);
        Assert.Null(await new DeploymentWorkStore(_app, new ConfigurationBuilder().Build()).ClaimAsync("worker", DateTime.UtcNow));
    }

    [Fact]
    public async Task CancellingARunningDeploymentPersistsARequestAndLeavesTheStatusToTheWorker()
    {
        var d = await Seed(DeploymentStatuses.Running, null, requestedBy: "api");

        var accepted = Assert.IsType<AcceptedResult>(await _controller.Cancel(d.Id, new CancelDeploymentDto("  stop it  ")));
        Assert.Contains("Cancellation requested", accepted.Value!.ToString());
        await using (var check = _app.CreateDbContext())
        {
            var stored = await check.Deployments.SingleAsync();
            Assert.Equal(DeploymentStatuses.Running, stored.Status);
            Assert.NotNull(stored.CancellationRequestedAtUtc);
            Assert.Equal("api", stored.CancellationRequestedBy);
            Assert.Equal("stop it", stored.CancelReason);
            Assert.Null(stored.CancelledAt);
            Assert.Contains(await check.AuditEvents.ToListAsync(), e => e.Action == "RequestCancellation" && e.ResourceId == d.Id.ToString());
        }

        // A repeated request is accepted and keeps the first request's time.
        var first = (await _app.CreateDbContext().Deployments.SingleAsync()).CancellationRequestedAtUtc;
        Assert.IsType<AcceptedResult>(await _controller.Cancel(d.Id, null));
        Assert.Equal(first, (await _app.CreateDbContext().Deployments.SingleAsync()).CancellationRequestedAtUtc);
    }

    [Fact]
    public async Task ARunningDeploymentOfSomeoneElseCannotBeControlledWithoutApproverRights()
    {
        var d = await Seed(DeploymentStatuses.Running, null, requestedBy: "CORP\\someone-else");
        Assert.IsType<ForbidResult>(await _controller.Cancel(d.Id, null));
        Assert.IsType<ForbidResult>(await _controller.Pause(d.Id));
        Assert.IsType<ForbidResult>(await _controller.Resume(d.Id));
        await using var check = _app.CreateDbContext();
        var stored = await check.Deployments.SingleAsync();
        Assert.Null(stored.CancellationRequestedAtUtc);
        Assert.Null(stored.PauseRequestedAtUtc);
    }

    [Fact]
    public async Task PausingAndResumingPersistTheRequestWithWhoAskedAndAuditIt()
    {
        var d = await Seed(DeploymentStatuses.Running, null, requestedBy: "api");

        Assert.IsType<OkObjectResult>(await _controller.Pause(d.Id));
        await using (var paused = _app.CreateDbContext())
        {
            var stored = await paused.Deployments.SingleAsync();
            Assert.NotNull(stored.PauseRequestedAtUtc);
            Assert.Equal("api", stored.PauseRequestedBy);
            Assert.Equal(DeploymentStatuses.Running, stored.Status);
        }

        Assert.IsType<OkObjectResult>(await _controller.Resume(d.Id));
        await using var resumed = _app.CreateDbContext();
        var after = await resumed.Deployments.SingleAsync();
        Assert.Null(after.PauseRequestedAtUtc);
        Assert.Null(after.PauseRequestedBy);
        var actions = (await resumed.AuditEvents.ToListAsync()).Select(e => e.Action).ToArray();
        Assert.Contains("PauseDeployment", actions);
        Assert.Contains("ResumeDeployment", actions);
    }

    [Theory]
    [InlineData(DeploymentStatuses.PendingApproval)]
    [InlineData(DeploymentStatuses.Scheduled)]
    [InlineData(DeploymentStatuses.Succeeded)]
    [InlineData(DeploymentStatuses.NeedsReconciliation)]
    public async Task OnlyAQueuedOrRunningDeploymentCanBePaused(string status)
    {
        var d = await Seed(status, null, requestedBy: "api");
        Assert.IsType<ConflictObjectResult>(await _controller.Pause(d.Id));
        _db.ChangeTracker.Clear();
        Assert.Null((await _db.Deployments.SingleAsync()).PauseRequestedAtUtc);
    }

    [Fact]
    public async Task ADeploymentBeingCancelledCannotBePausedOrResumed()
    {
        var d = await Seed(DeploymentStatuses.Running, null, requestedBy: "api");
        Assert.IsType<AcceptedResult>(await _controller.Cancel(d.Id, null));
        _db.ChangeTracker.Clear();
        Assert.IsType<ConflictObjectResult>(await _controller.Pause(d.Id));
        Assert.IsType<ConflictObjectResult>(await _controller.Resume(d.Id));
    }

    [Theory]
    [InlineData(DeploymentStatuses.Running, "api", true)]
    [InlineData(DeploymentStatuses.Queued, "api", true)]
    [InlineData(DeploymentStatuses.Running, "CORP\\someone-else", false)]
    [InlineData(DeploymentStatuses.Succeeded, "api", false)]
    public async Task TheDetailTellsTheCallerWhetherTheyMayControlTheRun(string status, string requestedBy, bool expected)
    {
        var d = await Seed(status, null, requestedBy: requestedBy);
        var detail = Assert.IsType<DeploymentDetailView>(Assert.IsType<OkObjectResult>(await _controller.Get(d.Id)).Value);
        Assert.Equal(expected, detail.CanControl);
    }

    [Fact]
    public async Task TheDetailReturnsTheNewestLogsInOrderAndSaysWhenOlderOnesAreHidden()
    {
        var d = await Seed(DeploymentStatuses.Running, null, requestedBy: "api");
        var start = DateTime.UtcNow.AddHours(-1);
        _db.DeploymentLogs.AddRange(Enumerable.Range(0, 5003).Select(i => new DeploymentLog { DeploymentId = d.Id, Timestamp = start.AddMilliseconds(i), Message = "line " + i }));
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();

        var detail = Assert.IsType<DeploymentDetailView>(Assert.IsType<OkObjectResult>(await _controller.Get(d.Id)).Value);

        Assert.True(detail.LogsTruncated);
        Assert.Equal(5000, detail.Logs.Length);
        Assert.Equal("line 3", detail.Logs[0].Message);
        Assert.Equal("line 5002", detail.Logs[^1].Message);
    }

    [Fact]
    public async Task SomeoneElsesRequestCannotBeCancelledWithoutApproverRights()
    {
        var d = await Seed(DeploymentStatuses.Scheduled, DateTime.UtcNow.AddHours(1), requestedBy: "CORP\\someone-else");
        Assert.IsType<ForbidResult>(await _controller.Cancel(d.Id, null));
        _db.ChangeTracker.Clear();
        Assert.Equal(DeploymentStatuses.Scheduled, (await _db.Deployments.SingleAsync()).Status);
    }

    [Fact]
    public async Task CancellingAStageCancelsTheBlockedStagesAfterIt()
    {
        var pipeline = Guid.NewGuid();
        var first = await Seed(DeploymentStatuses.PendingApproval, null, requestedBy: "api", pipelineId: pipeline, stage: 0);
        var second = await Seed(DeploymentStatuses.Blocked, null, requestedBy: "api", pipelineId: pipeline, stage: 1);
        await _controller.Cancel(first.Id, null);
        await using var check = _app.CreateDbContext();
        Assert.Equal(DeploymentStatuses.Cancelled, (await check.Deployments.SingleAsync(x => x.Id == second.Id)).Status);
    }

    [Fact]
    public async Task ApprovalPreviewCarriesStaticCheckFindingsForTheSelectedMigrations()
    {
        _folder.Write("0001_risky.sql", "-- +migrate Up\nTRUNCATE TABLE dbo.Orders;\n-- +migrate Down\nSELECT 1;");
        _folder.Write("0002_one_way.sql", "CREATE TABLE dbo.A (Id int);");
        var d = await Seed(DeploymentStatuses.PendingApproval, null, versions: ["0001", "0002"]);

        var preview = Assert.IsType<DeploymentApprovalPreviewView>(Assert.IsType<OkObjectResult>(await _controller.Preview(d.Id)).Value);

        var risky = preview.Migrations.Single(m => m.Version == "0001");
        Assert.Equal(["TRUNCATE"], risky.Findings!.Select(f => f.Code));
        var oneWay = preview.Migrations.Single(m => m.Version == "0002");
        Assert.Equal(["NO_DOWN"], oneWay.Findings!.Select(f => f.Code));
    }

    // ---- DeploymentSchedulerWorker ----

    private DeploymentSchedulerWorker Worker(List<Guid> started, int graceMinutes = 30)
        => new(_app, d => started.Add(d.Id), _notifier, new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Deployment:ScheduleGraceMinutes"] = graceMinutes.ToString() }).Build());

    [Fact]
    public async Task TheWorkerStartsOnlyDueScheduledDeploymentsAndClaimsThemOnce()
    {
        var due = await Seed(DeploymentStatuses.Scheduled, DateTime.UtcNow.AddMinutes(-1));
        var later = await Seed(DeploymentStatuses.Scheduled, DateTime.UtcNow.AddHours(1));
        var pending = await Seed(DeploymentStatuses.PendingApproval, DateTime.UtcNow.AddMinutes(-1));
        var started = new List<Guid>();
        var worker = Worker(started);

        Assert.Equal(1, await worker.RunDueAsync(DateTime.UtcNow, CancellationToken.None));
        Assert.Equal(0, await worker.RunDueAsync(DateTime.UtcNow, CancellationToken.None));

        Assert.Equal([due.Id], started);
        await using var check = _app.CreateDbContext();
        Assert.Equal(DeploymentStatuses.Queued, (await check.Deployments.SingleAsync(x => x.Id == due.Id)).Status);
        Assert.Equal(DeploymentStatuses.Scheduled, (await check.Deployments.SingleAsync(x => x.Id == later.Id)).Status);
        Assert.Equal(DeploymentStatuses.PendingApproval, (await check.Deployments.SingleAsync(x => x.Id == pending.Id)).Status);
    }

    [Fact]
    public async Task ACancelledDeploymentIsNeverStarted()
    {
        var d = await Seed(DeploymentStatuses.Cancelled, DateTime.UtcNow.AddMinutes(-1));
        var started = new List<Guid>();
        Assert.Equal(0, await Worker(started).RunDueAsync(DateTime.UtcNow, CancellationToken.None));
        Assert.Empty(started);
    }

    [Fact]
    public async Task AMissedWindowIsCancelledInsteadOfRunningLate()
    {
        var missed = await Seed(DeploymentStatuses.Scheduled, DateTime.UtcNow.AddHours(-3), requestedBy: "CORP\\alice");
        var started = new List<Guid>();

        Assert.Equal(0, await Worker(started, graceMinutes: 30).RunDueAsync(DateTime.UtcNow, CancellationToken.None));

        Assert.Empty(started);
        await using var check = _app.CreateDbContext();
        var stored = await check.Deployments.SingleAsync(x => x.Id == missed.Id);
        Assert.Equal(DeploymentStatuses.Cancelled, stored.Status);
        Assert.Equal("scheduler", stored.CancelledBy);
        Assert.Contains("Missed its scheduled start", stored.CancelReason);
        Assert.Contains(_notifier.Events, e => e.Kind == NotificationKinds.DeploymentCancelled && e.Severity == "warning");
    }

    [Fact]
    public async Task ADeploymentJustInsideTheGraceWindowStillRuns()
    {
        var d = await Seed(DeploymentStatuses.Scheduled, DateTime.UtcNow.AddMinutes(-10));
        var started = new List<Guid>();
        Assert.Equal(1, await Worker(started, graceMinutes: 30).RunDueAsync(DateTime.UtcNow, CancellationToken.None));
        Assert.Equal([d.Id], started);
    }

    private async Task<Deployment> Seed(string status, DateTime? scheduledFor, string requestedBy = "CORP\\requester", Guid? pipelineId = null, int? stage = null, string[]? versions = null)
    {
        var d = new Deployment { Status = status, ScheduledForUtc = scheduledFor, RequestedBy = requestedBy, TargetIds = [Guid.NewGuid()], Versions = versions ?? ["0001"], PipelineId = pipelineId, StageIndex = stage };
        _db.Deployments.Add(d);
        await _db.SaveChangesAsync();
        return d;
    }

    public void Dispose() { _db.Dispose(); _app.Dispose(); _folder.Dispose(); }
}
