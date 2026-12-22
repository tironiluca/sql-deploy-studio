using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;

namespace SqlDeploy.Api.Services;

public sealed record WorkerQueue(string Kind,long Queued,long Active,long? ExpiredClaims);
public sealed record OperationsSample(DateTime SampledAtUtc,WorkerQueue[] Queues,long PendingApprovals,long FailedNotifications);

public sealed class OperationsTelemetry : IDisposable
{
    public const string MeterName="SqlDeploy.Operations";
    private static readonly Meter Events=new(MeterName,"1.0");
    private static readonly Histogram<double> QueueWait=Events.CreateHistogram<double>("sql_deploy.queue.wait","ms");
    private static readonly Histogram<double> ApprovalWait=Events.CreateHistogram<double>("sql_deploy.approval.wait","ms");
    private static readonly Histogram<double> ValidationTime=Events.CreateHistogram<double>("sql_deploy.validation.duration","ms");
    private static readonly Histogram<double> ExecutionTime=Events.CreateHistogram<double>("sql_deploy.execution.duration","ms");
    public static readonly ActivitySource Activities=new(MeterName,"1.0");
    private readonly Meter gauges=new(MeterName,"1.0");
    private OperationsSample? sample;
    public OperationsSample? Sample=>Volatile.Read(ref sample);
    public OperationsTelemetry()
    {
        gauges.CreateObservableGauge("sql_deploy.queue.depth",()=>ReadQueues(q=>q.Queued),"{work}");
        gauges.CreateObservableGauge("sql_deploy.worker.active",()=>ReadQueues(q=>q.Active),"{work}");
        gauges.CreateObservableGauge("sql_deploy.worker.expired_claims",()=> (Sample?.Queues ?? []).Where(q=>q.ExpiredClaims.HasValue).Select(q=>new Measurement<long>(q.ExpiredClaims!.Value,new KeyValuePair<string,object?>("kind",q.Kind))),"{claim}");
        gauges.CreateObservableGauge("sql_deploy.approval.pending",()=>Sample?.PendingApprovals ?? 0,"{request}");
        gauges.CreateObservableGauge("sql_deploy.notification.failed",()=>Sample?.FailedNotifications ?? 0,"{delivery}");
        gauges.CreateObservableGauge("sql_deploy.telemetry.sample_age",()=>Sample is {} value?Math.Max(0,(DateTime.UtcNow-value.SampledAtUtc).TotalSeconds):-1,"s");
    }
    private IEnumerable<Measurement<long>> ReadQueues(Func<WorkerQueue,long> value)=>(Sample?.Queues ?? []).Select(q=>new Measurement<long>(value(q),new KeyValuePair<string,object?>("kind",q.Kind)));
    internal void Update(OperationsSample value)=>Volatile.Write(ref sample,value);
    internal static void RecordQueue(double? milliseconds){if(milliseconds is >=0)QueueWait.Record(milliseconds.Value);}
    internal static void RecordApproval(DateTime? requested,DateTime? approved){if(requested.HasValue && approved>=requested)ApprovalWait.Record((approved.Value-requested.Value).TotalMilliseconds);}
    internal static void RecordExecution(DeploymentAttempt attempt){if(attempt.FinishedAtUtc is {} finish && finish>=attempt.StartedAtUtc)ExecutionTime.Record((finish-attempt.StartedAtUtc).TotalMilliseconds,new KeyValuePair<string,object?>("outcome",NormalizeState(attempt.State)));}
    internal static string NormalizeState(string state)=>state is "PendingApproval" or "Rejected" or "Blocked" or "Cancelled" or "Scheduled" or "Queued" or "Running" or "Observing" or "AwaitingRelease" or "NeedsReconciliation" or "PartiallyApplied" or "RollbackFailed" or "Succeeded" or "Failed" or "RolledBack"?state:"Other";
    internal static void RecordValidation(double milliseconds,string phase,string status)=>ValidationTime.Record(milliseconds,new KeyValuePair<string,object?>("phase",phase is "Pre" or "Post"?phase:"Other"),new KeyValuePair<string,object?>("outcome",NormalizeValidation(status)));
    internal static string NormalizeValidation(string status)=>status is "Passed" or "Failed" or "Cancelled" or "Timeout" or "SqlError" or "UnexpectedType" or "UnexpectedShape" or "Truncated" or "Skipped"?status:"Other";
    internal static Activity? StartAttempt(DeploymentAttempt attempt)
    {
        var parent=attempt.CorrelationId.Length==32?new ActivityContext(ActivityTraceId.CreateFromString(attempt.CorrelationId.AsSpan()),ActivitySpanId.CreateRandom(),ActivityTraceFlags.Recorded):default;
        var activity=Activities.StartActivity("deployment.execute",ActivityKind.Internal,parent);activity?.SetTag("deployment.id",attempt.DeploymentId.ToString());activity?.SetTag("attempt.id",attempt.Id.ToString());return activity;
    }
    public void Dispose()=>gauges.Dispose();
}

public sealed class OperationsTelemetryWorker(IDbContextFactory<AppDbContext> factory,OperationsTelemetry telemetry,ILogger<OperationsTelemetryWorker> logger,WorkClaims? claims=null):BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while(!stoppingToken.IsCancellationRequested)
        {
            try{await SampleAsync(DateTime.UtcNow,stoppingToken);}catch(OperationCanceledException) when(stoppingToken.IsCancellationRequested){break;}catch(Exception ex){logger.LogWarning("Operational sample unavailable: {FailureType}",ex.GetType().Name);}
            try{await Task.Delay(TimeSpan.FromSeconds(15),stoppingToken);}catch(OperationCanceledException){break;}
        }
    }
    internal async Task SampleAsync(DateTime now,CancellationToken ct=default)
    {
        await using var db=await factory.CreateDbContextAsync(ct);
        // Only shared mode leaves lease evidence for polling runs; otherwise it stays unknown.
        long? expiredPolling=claims?.Shared==true?await db.SchemaPollingRuns.LongCountAsync(r=>(r.Status=="Capturing" || r.Status=="Publishing" || r.Status=="Pushing") && !db.WorkClaims.Any(c=>c.Token==r.ClaimToken && c.ExpiresAtUtc>now),ct):null;
        var queues=new[]{
            new WorkerQueue("deployment",await db.Deployments.LongCountAsync(d=>d.Status=="Queued",ct),await db.DeploymentAttempts.LongCountAsync(a=>a.State=="Running",ct),await db.DeploymentAttempts.LongCountAsync(a=>a.State=="Running" && a.LeaseExpiresAtUtc<=now,ct)),
            new WorkerQueue("polling",await db.SchemaPollingRuns.LongCountAsync(r=>r.Status=="Pending" || r.Status=="CaptureRetry",ct),await db.SchemaPollingRuns.LongCountAsync(r=>r.Status=="Capturing" || r.Status=="Publishing" || r.Status=="Pushing",ct),expiredPolling),
            new WorkerQueue("git",await db.GitDeliveries.LongCountAsync(d=>d.Status=="Prepared",ct),await db.GitDeliveries.LongCountAsync(d=>d.ClaimId!=null,ct),null),
            new WorkerQueue("sandbox",await db.CloneJobs.LongCountAsync(j=>j.Status=="Queued",ct),await db.CloneJobs.LongCountAsync(j=>j.ClaimNonce!=null,ct),await db.CloneJobs.LongCountAsync(j=>j.ClaimNonce!=null && j.LeaseExpiresAtUtc<=now,ct)),
            new WorkerQueue("notification",await db.NotificationDeliveries.LongCountAsync(d=>d.Status=="Pending",ct)+await db.LegacyNotificationOutbox.LongCountAsync(d=>d.Status=="Pending",ct),await db.NotificationDeliveries.LongCountAsync(d=>d.Status=="Delivering",ct)+await db.LegacyNotificationOutbox.LongCountAsync(d=>d.Status=="Delivering",ct),await db.NotificationDeliveries.LongCountAsync(d=>d.Status=="Delivering" && d.LeaseExpiresAtUtc<=now,ct)+await db.LegacyNotificationOutbox.LongCountAsync(d=>d.Status=="Delivering" && d.LeaseExpiresAtUtc<=now,ct))};
        telemetry.Update(new(now,queues,await db.Deployments.LongCountAsync(d=>d.Status=="PendingApproval",ct),await db.NotificationDeliveries.LongCountAsync(d=>d.Status=="Failed",ct)+await db.LegacyNotificationOutbox.LongCountAsync(d=>d.Status=="Failed",ct)));
    }
}
