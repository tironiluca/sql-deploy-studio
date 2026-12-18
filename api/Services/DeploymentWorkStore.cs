using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;

namespace SqlDeploy.Api.Services;

public sealed class DeploymentCancellationRequestedException() : OperationCanceledException("Deployment cancellation was requested.");

public sealed class ExecutionLeaseLostException() : InvalidOperationException("The execution lease is no longer valid. Reconcile the target before retrying.");

// The Queued deployment row is the persistent job. Claims and their execution
// attempts commit together; a process-local wakeup is only a latency hint.
public sealed class DeploymentWorkStore(IDbContextFactory<AppDbContext> factory, IConfiguration configuration)
{
    internal TimeSpan LeaseDuration { get; } = TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("Deployment:WorkerLeaseSeconds", 90), 15, 3600));
    private const string Interrupted = "Execution was interrupted or its worker lease expired. SQL may have committed. Reconcile migration history and database state before creating another request; this run will not retry automatically.";

    internal async Task<DeploymentAttempt?> ClaimAsync(string workerId, DateTime now, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var deployment = await db.Deployments.OrderBy(d => d.CreatedAt).ThenBy(d => d.Id)
            .FirstOrDefaultAsync(d => d.Status == DeploymentStatuses.Queued && !db.DeploymentAttempts.Any(a => a.DeploymentId == d.Id && a.State == DeploymentStatuses.Running), ct);
        if (deployment is null) return null;
        var changed = await db.Deployments.Where(d => d.Id == deployment.Id && d.Status == DeploymentStatuses.Queued)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, DeploymentStatuses.Running), ct);
        if (changed != 1) return null;
        var attempt = new DeploymentAttempt { DeploymentId = deployment.Id, WorkerId = workerId,
            CorrelationId=Guid.NewGuid().ToString("N"),QueueWaitMilliseconds=deployment.QueuedAtUtc is {} queued?Math.Max(0,(now-queued).TotalMilliseconds):null,
            StartedAtUtc = now, HeartbeatAtUtc = now, LeaseExpiresAtUtc = now + LeaseDuration };
        db.DeploymentAttempts.Add(attempt);
        db.AuditEvents.Add(new AuditEvent { WorkspaceId = deployment.WorkspaceId, ActorUserId = deployment.ActorUserId,
            Action = "ClaimDeployment", ResourceType = "DeploymentAttempt", ResourceId = attempt.Id.ToString() });
        await db.SaveChangesAsync(ct); await transaction.CommitAsync(ct);
        OperationsTelemetry.RecordQueue(attempt.QueueWaitMilliseconds);
        return attempt;
    }

    internal async Task<bool> HeartbeatAsync(Guid id, string workerId, DateTime now, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var expires = now + LeaseDuration;
        return await db.DeploymentAttempts.Where(a => a.Id == id && a.WorkerId == workerId && a.State == DeploymentStatuses.Running && a.LeaseExpiresAtUtc > now)
            .ExecuteUpdateAsync(s => s.SetProperty(a => a.HeartbeatAtUtc, now).SetProperty(a => a.LeaseExpiresAtUtc, expires), ct) == 1;
    }

    // History and state changes are awaited before the next SQL step. An expired
    // worker cannot overwrite the recovery state written by another worker.
    internal async Task WriteAsync(Func<AppDbContext, Task> write, Guid? attemptId = null, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (attemptId.HasValue && !await db.DeploymentAttempts.AnyAsync(a => a.Id == attemptId && a.State == DeploymentStatuses.Running && a.LeaseExpiresAtUtc > DateTime.UtcNow, ct))
            throw new ExecutionLeaseLostException();
        await write(db); await db.SaveChangesAsync(ct); await transaction.CommitAsync(ct);
    }

    internal async Task<bool> CancellationRequestedAsync(Guid deploymentId, CancellationToken ct=default)
    {
        await using var db=await factory.CreateDbContextAsync(ct);
        return await db.Deployments.AnyAsync(d=>d.Id==deploymentId && d.CancellationRequestedAtUtc!=null,ct);
    }

    internal async Task WaitForStepAsync(Guid deploymentId,Guid targetId,Guid? attemptId,CancellationToken ct)
    {
        var paused=false;
        while(true){
            ct.ThrowIfCancellationRequested();
            await using var db=await factory.CreateDbContextAsync(ct);
            var control=await db.Deployments.AsNoTracking().SingleAsync(d=>d.Id==deploymentId,ct);
            if(control.CancellationRequestedAtUtc.HasValue)throw new DeploymentCancellationRequestedException();
            if(!control.PauseRequestedAtUtc.HasValue){
                if(paused)await SetPausedTargetAsync(deploymentId,targetId,false,attemptId,ct);
                return;
            }
            if(!paused){await SetPausedTargetAsync(deploymentId,targetId,true,attemptId,ct);paused=true;}
            await Task.Delay(TimeSpan.FromMilliseconds(500),ct);
        }
    }

    private Task SetPausedTargetAsync(Guid deploymentId,Guid targetId,bool paused,Guid? attemptId,CancellationToken ct)=>WriteAsync(async db=>{
        var target=await db.DeploymentTargetStatuses.SingleOrDefaultAsync(t=>t.DeploymentId==deploymentId && t.TargetId==targetId,ct);
        if(target is not null){target.Status=paused?"Paused":DeploymentTargetStatuses.Running;target.Message=paused?"Paused before the next migration. Active SQL on other targets may still be running.":"Resumed.";}
    },attemptId,ct);

    internal async Task CancelAttemptAsync(Guid id,string workerId,CancellationToken ct=default)
    {
        await using var db=await factory.CreateDbContextAsync(ct);
        await using var transaction=await db.Database.BeginTransactionAsync(ct);
        var now=DateTime.UtcNow;
        var attempt=await db.DeploymentAttempts.SingleOrDefaultAsync(a=>a.Id==id && a.WorkerId==workerId && a.State==DeploymentStatuses.Running && a.LeaseExpiresAtUtc>now,ct);
        if(attempt is null)return;
        var deployment=await db.Deployments.SingleAsync(d=>d.Id==attempt.DeploymentId,ct);
        if(deployment.Status!=DeploymentStatuses.Running || !deployment.CancellationRequestedAtUtc.HasValue)return;
        var steps=await db.DeploymentSteps.Where(s=>s.DeploymentId==deployment.Id).ToListAsync(ct);
        if(steps.Any(s=>s.State is StepStates.Running or StepStates.NeedsReconciliation))await MarkInterruptedAsync(db,deployment,ct);
        else {
            bool Changed(Guid targetId)=>steps.Any(up=>up.TargetId==targetId && up.Direction=="Up" && up.State==StepStates.Committed
                && !steps.Any(down=>down.TargetId==targetId && down.Version==up.Version && down.Direction=="Down" && down.State==StepStates.Committed && down.StartedAtUtc>up.StartedAtUtc));
            // A cancelled rollback with committed Down steps also changed the database.
            bool AnyChange(Guid targetId)=>Changed(targetId) || deployment.Mode==DeployMode.Rollback && steps.Any(s=>s.TargetId==targetId && s.State==StepStates.Committed);
            deployment.Status=steps.Any(s=>AnyChange(s.TargetId))?DeploymentStatuses.PartiallyApplied:DeploymentStatuses.Cancelled;
            deployment.CancelledAt=now;deployment.CancelledBy=deployment.CancellationRequestedBy;
            var targets=await db.DeploymentTargetStatuses.Where(t=>t.DeploymentId==deployment.Id).ToListAsync(ct);
            foreach(var target in targets){
                if(AnyChange(target.TargetId))target.Status=DeploymentStatuses.PartiallyApplied;
                else if(target.Status is "Running" or "Paused" or "Pending")target.Status=DeploymentStatuses.Cancelled;
                target.FinishedAt??=now;target.Message="Cancellation processed. Inspect the step journal for completed SQL and confirmed rollbacks.";
            }
            db.DeploymentLogs.Add(new DeploymentLog {DeploymentId=deployment.Id,Level="warn",Message=deployment.Status==DeploymentStatuses.Cancelled?
                "Cancelled. No migration changes remain from this run; active transactional work was rolled back or had not started.":
                "Stopped after cancellation. Committed migrations remain; review the partial run before submitting another request."});
            if(deployment.PipelineId.HasValue){
                var later=await db.Deployments.Where(d=>d.PipelineId==deployment.PipelineId && d.StageIndex>deployment.StageIndex && d.Status==DeploymentStatuses.Blocked).ToListAsync(ct);
                foreach(var stage in later)stage.Status=DeploymentStatuses.Cancelled;
            }
        }
        attempt.State=deployment.Status;attempt.FinishedAtUtc=now;
        db.AuditEvents.Add(new AuditEvent {WorkspaceId=deployment.WorkspaceId,ActorUserId=deployment.ActorUserId,Action="ProcessCancellation",ResourceType="Deployment",ResourceId=deployment.Id.ToString()});
        await db.SaveChangesAsync(ct);await transaction.CommitAsync(ct);
        OperationsTelemetry.RecordExecution(attempt);
    }

    internal async Task CompleteAsync(Guid id, string workerId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var now = DateTime.UtcNow;
        var attempt = await db.DeploymentAttempts.SingleOrDefaultAsync(a => a.Id == id && a.WorkerId == workerId && a.State == DeploymentStatuses.Running && a.LeaseExpiresAtUtc > now, ct);
        if (attempt is null) return;
        var deployment = await db.Deployments.SingleAsync(d => d.Id == attempt.DeploymentId, ct);
        if (deployment.Status == DeploymentStatuses.Running) await MarkInterruptedAsync(db, deployment, ct);
        attempt.State = deployment.Status; attempt.FinishedAtUtc = now;
        await db.SaveChangesAsync(ct); await transaction.CommitAsync(ct);
        OperationsTelemetry.RecordExecution(attempt);
    }

    internal async Task FailAsync(Guid id, string workerId, string message, bool uncertain, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var now = DateTime.UtcNow;
        var attempt = await db.DeploymentAttempts.SingleOrDefaultAsync(a => a.Id == id && a.WorkerId == workerId && a.State == DeploymentStatuses.Running && a.LeaseExpiresAtUtc > now, ct);
        if (attempt is null) return;
        var deployment = await db.Deployments.SingleAsync(d => d.Id == attempt.DeploymentId, ct);
        if (deployment.Status == DeploymentStatuses.Running)
        {
            if (uncertain) await MarkInterruptedAsync(db, deployment, ct);
            else {
                deployment.Status = DeploymentStatuses.Failed;
                db.DeploymentLogs.Add(new DeploymentLog { DeploymentId = deployment.Id, Level = "error", Message = message });
                if (deployment.PipelineId.HasValue) {
                    var later = await db.Deployments.Where(d => d.PipelineId == deployment.PipelineId && d.StageIndex > deployment.StageIndex && d.Status == DeploymentStatuses.Blocked).ToListAsync(ct);
                    foreach (var stage in later) stage.Status = DeploymentStatuses.Cancelled;
                }
            }
        }
        attempt.State = deployment.Status; attempt.FinishedAtUtc = now;
        await db.SaveChangesAsync(ct); await transaction.CommitAsync(ct);
        OperationsTelemetry.RecordExecution(attempt);
    }

    internal async Task<int> ReconcileExpiredAsync(DateTime now, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var expired = await db.DeploymentAttempts.Where(a => a.State == DeploymentStatuses.Running && a.LeaseExpiresAtUtc <= now).ToListAsync(ct);
        foreach (var attempt in expired)
        {
            var deployment = await db.Deployments.SingleAsync(d => d.Id == attempt.DeploymentId, ct);
            if (deployment.Status == DeploymentStatuses.Running) await MarkInterruptedAsync(db, deployment, ct);
            attempt.State = deployment.Status; attempt.FinishedAtUtc = now;
        }
        // An upgrade may find Running rows left by the old Task.Run dispatcher.
        var orphaned = await db.Deployments.Where(d => d.Status == DeploymentStatuses.Running && !db.DeploymentAttempts.Any(a => a.DeploymentId == d.Id && a.State == DeploymentStatuses.Running)).ToListAsync(ct);
        foreach (var deployment in orphaned) await MarkInterruptedAsync(db, deployment, ct);
        await db.SaveChangesAsync(ct); await transaction.CommitAsync(ct);
        return expired.Count + orphaned.Count;
    }

    private static async Task MarkInterruptedAsync(AppDbContext db, Deployment deployment, CancellationToken ct)
    {
        deployment.Status = DeploymentStatuses.NeedsReconciliation;
        var steps = await db.DeploymentSteps.Where(s => s.DeploymentId == deployment.Id && s.State == StepStates.Running).ToListAsync(ct);
        foreach (var step in steps) { step.State = StepStates.NeedsReconciliation; step.FinishedAtUtc = DateTime.UtcNow; step.Message = Interrupted; }
        var targets = await db.DeploymentTargetStatuses.Where(t => t.DeploymentId == deployment.Id && t.Status == DeploymentTargetStatuses.Running).ToListAsync(ct);
        foreach (var target in targets) { target.Status = DeploymentStatuses.NeedsReconciliation; target.FinishedAt = DateTime.UtcNow; target.Message = Interrupted; }
        db.DeploymentLogs.Add(new DeploymentLog { DeploymentId = deployment.Id, Level = "error", Message = Interrupted });
        db.AuditEvents.Add(new AuditEvent { WorkspaceId = deployment.WorkspaceId, ActorUserId = deployment.ActorUserId,
            Action = "ExecutionInterrupted", ResourceType = "Deployment", ResourceId = deployment.Id.ToString() });
    }
}
