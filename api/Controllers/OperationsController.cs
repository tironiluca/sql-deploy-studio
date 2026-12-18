using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;

namespace SqlDeploy.Api.Controllers;

[ApiController,Route("api/operations")]
public sealed class OperationsController(AppDbContext db,OperationsTelemetry? telemetry=null):ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Get(int hours=24,CancellationToken ct=default)
    {
        if(hours is <1 or >168)return BadRequest(new{message="Choose a window from 1 to 168 hours."});var now=DateTime.UtcNow;var since=now.AddHours(-hours);
        var candidates=await db.Deployments.AsNoTracking().Where(d=>d.CreatedAt>=since || d.Status=="Queued" || d.Status=="Running" || d.Status=="PendingApproval" || d.Status=="Scheduled" || d.Status=="Observing" || d.Status=="AwaitingRelease").OrderByDescending(d=>d.CreatedAt).Take(1001).ToArrayAsync(ct);
        var deployments=new List<Deployment>();foreach(var deployment in candidates.Take(1000))if((await LogVisibility.ResolveAsync(db,deployment,ct)).All)deployments.Add(deployment);
        var ids=deployments.Select(d=>d.Id).ToArray();
        var attempts=await db.DeploymentAttempts.AsNoTracking().Where(a=>ids.Contains(a.DeploymentId) && (a.StartedAtUtc>=since || a.State=="Running")).OrderByDescending(a=>a.StartedAtUtc).Take(5001).ToArrayAsync(ct);
        var targets=await db.DeploymentTargetStatuses.AsNoTracking().Where(t=>ids.Contains(t.DeploymentId) && (t.StartedAt>=since || t.FinishedAt>=since)).OrderByDescending(t=>t.StartedAt).Select(t=>new{t.TargetId,t.Status,t.StartedAt,t.FinishedAt}).Take(5001).ToArrayAsync(ct);
        var checks=await db.ValidationEvidence.AsNoTracking().Where(v=>ids.Contains(v.DeploymentId) && v.CreatedAtUtc>=since).OrderByDescending(v=>v.CreatedAtUtc).Select(v=>new{v.Status,v.DurationMilliseconds}).Take(5001).ToArrayAsync(ct);
        var notifications=await (from delivery in db.NotificationDeliveries.AsNoTracking() join record in db.NotificationRecords.AsNoTracking() on delivery.EventId equals record.Id where record.CreatedAtUtc>=since orderby record.CreatedAtUtc descending select delivery).Take(1001).ToArrayAsync(ct);var notificationStates=new List<string>();
        foreach(var delivery in notifications.Take(1000)){var record=await db.NotificationRecords.AsNoTracking().SingleAsync(e=>e.Id==delivery.EventId,ct);if(record.CreatedAtUtc>=since && await ScopedNotifications.VisibleAsync(db,record,ct))notificationStates.Add(delivery.Status is "Delivered" or "Failed" or "Pending" or "Delivering" or "Suppressed"?delivery.Status:"Other");}
        var perTarget=targets.Take(5000).GroupBy(t=>t.TargetId).Select(group=>{var completed=group.Count(t=>t.Status is "Succeeded" or "Failed" or "RolledBack");var failed=group.Count(t=>t.Status=="Failed");return new{targetId=group.Key,completed,failed,rolledBack=group.Count(t=>t.Status=="RolledBack"),unresolved=group.Count(t=>t.Status is "NeedsReconciliation" or "PartiallyApplied" or "RollbackFailed"),failureRate=completed>0?(double?)failed/completed:null,duration=OperationStatistics.Summarize(group.Where(t=>t.StartedAt.HasValue && t.FinishedAt>=t.StartedAt).Select(t=>(t.FinishedAt!.Value-t.StartedAt!.Value).TotalMilliseconds))};}).OrderBy(t=>t.targetId).ToArray();
        return Ok(new{workspaceId=db.ActiveWorkspace,sampledAtUtc=now,windowStartUtc=since,
            truncated=new{deployments=candidates.Length>1000,attempts=attempts.Length>5000,targetOutcomes=targets.Length>5000,validation=checks.Length>5000,notifications=notifications.Length>1000},
            deployments=deployments.GroupBy(d=>OperationsTelemetry.NormalizeState(d.Status)).ToDictionary(g=>g.Key,g=>g.Count()),
            queueWait=OperationStatistics.Summarize(attempts.Take(5000).Where(a=>a.QueueWaitMilliseconds.HasValue).Select(a=>a.QueueWaitMilliseconds!.Value)),
            queueWaitUnavailable=attempts.Take(5000).Count(a=>!a.QueueWaitMilliseconds.HasValue),
            approvalWait=OperationStatistics.Summarize(deployments.Where(d=>d.ApprovalRequestedAtUtc.HasValue && d.ApprovedAt>=d.ApprovalRequestedAtUtc).Select(d=>(d.ApprovedAt!.Value-d.ApprovalRequestedAtUtc!.Value).TotalMilliseconds)),
            executionDuration=OperationStatistics.Summarize(attempts.Take(5000).Where(a=>a.FinishedAtUtc>=a.StartedAtUtc).Select(a=>(a.FinishedAtUtc!.Value-a.StartedAtUtc).TotalMilliseconds)),
            validation=checks.Take(5000).GroupBy(v=>OperationsTelemetry.NormalizeValidation(v.Status)).ToDictionary(g=>g.Key,g=>g.Count()),validationDuration=OperationStatistics.Summarize(checks.Take(5000).Where(v=>v.DurationMilliseconds.HasValue).Select(v=>v.DurationMilliseconds!.Value)),
            activeAttempts=attempts.Take(5000).Count(a=>a.State=="Running"),expiredClaims=attempts.Take(5000).Count(a=>a.State=="Running" && a.LeaseExpiresAtUtc<=now),
            cancellation=new{requested=deployments.Count(d=>d.CancellationRequestedAtUtc.HasValue),cancelled=deployments.Count(d=>d.Status=="Cancelled"),partial=deployments.Count(d=>d.CancellationRequestedAtUtc.HasValue && d.Status=="PartiallyApplied")},
            recovery=new{unreconciled=deployments.Count(d=>d.ReconciledAtUtc==null && d.Status is "NeedsReconciliation" or "PartiallyApplied" or "RollbackFailed"),reconciled=deployments.Count(d=>d.ReconciledAtUtc>=since)},
            notifications=notificationStates.GroupBy(s=>s).ToDictionary(g=>g.Key,g=>g.Count()),perTarget,
            correlations=attempts.Take(200).Select(a=>new{deploymentId=a.DeploymentId,attemptId=a.Id,a.CorrelationId,state=OperationsTelemetry.NormalizeState(a.State),a.QueueWaitMilliseconds,startedAtUtc=DateTime.SpecifyKind(a.StartedAtUtc,DateTimeKind.Utc),finishedAtUtc=a.FinishedAtUtc is {} finish?DateTime.SpecifyKind(finish,DateTimeKind.Utc):(DateTime?)null}),
            coverage="Stored metadata only; all target environments of included runs must be visible. Old queue/approval timestamps can be unavailable. Waiting approvals and schedules are separate from queue time. Failure rate is Failed / (Succeeded + Failed + RolledBack), with rollbacks shown separately. Notification counts are personal. Bounded samples and short-lived metric collectors are not complete audit evidence."});
    }
    [HttpGet("host"),Authorize(Policy="CanAdminister")]
    public IActionResult Host()=>Ok(new{sample=telemetry?.Sample,stale=telemetry?.Sample is not {} sample || DateTime.UtcNow-sample.SampledAtUtc>TimeSpan.FromSeconds(45),coverage="Host metadata sampler only. Active work does not establish worker-loop liveness; null expired-claim counts mean shared lease evidence is unavailable."});
}

public sealed record OperationDistribution(int Count,double? AverageMilliseconds,double? P50Milliseconds,double? P95Milliseconds,double? MaximumMilliseconds);
public static class OperationStatistics
{
    public static OperationDistribution Summarize(IEnumerable<double> source){var values=source.Where(v=>double.IsFinite(v) && v>=0).Order().ToArray();return values.Length==0?new(0,null,null,null,null):new(values.Length,values.Average(),values[(int)Math.Ceiling(values.Length*.5)-1],values[(int)Math.Ceiling(values.Length*.95)-1],values[^1]);}
}
