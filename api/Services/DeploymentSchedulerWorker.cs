using Microsoft.EntityFrameworkCore;
using Serilog;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;

namespace SqlDeploy.Api.Services;

// Starts approved Apply/Rollback deployments whose ScheduledForUtc has arrived.
//
// Each tick claims a due deployment with one conditional UPDATE
// (Scheduled -> Queued) so a concurrent Cancel and this worker can never both
// win, then hands it to DeploymentService exactly like an immediate approval.
//
// A deployment whose window was missed by more than Deployment:ScheduleGraceMinutes
// (default 30) - the service was down, say - is cancelled instead of run late:
// a change approved for a quiet maintenance window should not silently start
// hours afterwards in the middle of the working day.
public sealed class DeploymentSchedulerWorker : BackgroundService
{
    private readonly IDbContextFactory<AppDbContext> _factory;
    private readonly Action<Deployment> _start;
    private readonly INotificationService _notifications;
    private readonly TimeSpan _grace;
    private readonly TimeSpan _interval;

    public DeploymentSchedulerWorker(IDbContextFactory<AppDbContext> factory, DeploymentService deployments, INotificationService notifications, IConfiguration configuration)
        : this(factory, d => deployments.StartExecution(d.Id, d.Mode, d.Versions, d.ToVersion, d.RequestedBy, d.TargetIds), notifications, configuration)
    {
    }

    // The start action is a parameter so tests can observe which deployments the
    // worker releases without launching real executions.
    internal DeploymentSchedulerWorker(IDbContextFactory<AppDbContext> factory, Action<Deployment> start, INotificationService notifications, IConfiguration configuration)
    {
        _factory = factory; _start = start; _notifications = notifications;
        _grace = GraceFrom(configuration);
        _interval = TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("Deployment:SchedulerIntervalSeconds", 15), 1, 600));
    }

    // How late a scheduled start may be before it is cancelled instead of run. Shared with
    // approval so a long-overdue request is refused rather than started late.
    internal static TimeSpan GraceFrom(IConfiguration? configuration)
        => TimeSpan.FromMinutes(Math.Clamp(configuration?.GetValue("Deployment:ScheduleGraceMinutes", 30) ?? 30, 0, 24 * 60));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await RunDueAsync(DateTime.UtcNow, stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { Log.Error(ex, "Deployment scheduler tick failed"); }
            try { await Task.Delay(_interval, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    internal async Task<int> RunDueAsync(DateTime nowUtc, CancellationToken ct)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        var observations=await ProgressiveRollouts.ReleaseDueAsync(db,nowUtc,ct);
        foreach(var stage in observations.Where(d=>d.Status==DeploymentStatuses.PendingApproval && d.WorkspaceId is null or "legacy"))_notifications.Notify(DeploymentService.ApprovalNotification(stage,_notifications));
        var due = await db.Deployments.AsNoTracking()
            .Where(d => d.Status == DeploymentStatuses.Scheduled && d.ScheduledForUtc != null && d.ScheduledForUtc <= nowUtc)
            .OrderBy(d => d.ScheduledForUtc).Take(32).ToListAsync(ct);
        var started = 0;
        foreach (var d in due)
        {
            if (d.ScheduledForUtc!.Value + _grace < nowUtc)
            {
                var reason = $"Missed its scheduled start ({d.ScheduledForUtc:u}); the service was not running within {(int)_grace.TotalMinutes} minutes of it.";
                await using var cancellationTransaction=await db.Database.BeginTransactionAsync(ct);
                var cancelled = await db.Deployments.Where(x => x.Id == d.Id && x.Status == DeploymentStatuses.Scheduled)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, DeploymentStatuses.Cancelled)
                        .SetProperty(x => x.CancelledBy, "scheduler").SetProperty(x => x.CancelledAt, nowUtc).SetProperty(x => x.CancelReason, reason), ct);
                if (cancelled == 1)
                {
                    db.AddNotification(d.WorkspaceId,"Deployment",d.Id,NotificationKinds.DeploymentCancelled,DeploymentStatuses.Cancelled);
                    await db.SaveChangesAsync(ct);
                    Log.Warning("Scheduled deployment {DeploymentId} missed its window and was cancelled", d.Id);
                    await CancelLaterStagesAsync(db, d, ct);
                    if (d.WorkspaceId is null or "legacy") _notifications.Notify(new NotificationEvent(NotificationKinds.DeploymentCancelled, "Scheduled deployment cancelled: window missed",
                        reason, "warning", _notifications.LinkTo("history"), [new("Requested by", d.RequestedBy), new("Mode", d.Mode.ToString())]));
                }
                await cancellationTransaction.CommitAsync(ct);
                continue;
            }
            var claimed = await db.Deployments.Where(x => x.Id == d.Id && x.Status == DeploymentStatuses.Scheduled)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, DeploymentStatuses.Queued).SetProperty(x=>x.QueuedAtUtc,nowUtc), ct);
            if (claimed != 1) continue; // cancelled between the query and the claim
            Log.Information("Starting scheduled deployment {DeploymentId}", d.Id);
            _start(d);
            started++;
        }
        return started;
    }

    // A cancelled stage halts its pipeline the same way a rejected or failed one does.
    internal static async Task CancelLaterStagesAsync(AppDbContext db, Deployment d, CancellationToken ct)
    {
        if (d.PipelineId == null) return;
        var later = await db.Deployments.Where(x => x.PipelineId == d.PipelineId && x.StageIndex > d.StageIndex && x.Status == DeploymentStatuses.Blocked).ToListAsync(ct);
        foreach (var stage in later) stage.Status = DeploymentStatuses.Cancelled;
        await db.SaveChangesAsync(ct);
    }
}
