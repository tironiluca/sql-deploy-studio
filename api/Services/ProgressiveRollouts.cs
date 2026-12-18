using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;

namespace SqlDeploy.Api.Services;

public sealed record RolloutSettings(int BatchSize=5,int ObservationSeconds=0,int StopAfterFailures=1,bool PauseBetweenBatches=false);
public sealed record ReviewedRollout(Guid PipelineId,int StageIndex,Guid[][] Cohorts,RolloutSettings Settings);

public static class ProgressiveRollouts
{
    public static void ValidateSettings(RolloutSettings settings)
    {
        if(settings is null || settings.BatchSize is <1 or >50 || settings.ObservationSeconds is <0 or >86400 || settings.StopAfterFailures is <1 or >50)
            throw new InvalidOperationException("Use batches of 1–50 connections, observation of 0–86400 seconds, and a stop threshold of 1–50 failures.");
    }
    public static Guid[][] Cohorts(Guid[] targets,Guid[] canary,RolloutSettings settings)
    {
        ValidateSettings(settings);
        if(targets is not {Length:>0 and <=100} || canary is not {Length:>0 and <=50} || targets.Distinct().Count()!=targets.Length || canary.Distinct().Count()!=canary.Length || canary.Except(targets).Any())
            throw new InvalidOperationException("Select up to 100 unique connections and a first cohort of 1–50 selected connections.");
        return [canary,..targets.Except(canary).Chunk(settings.BatchSize)];
    }
    public static void Validate(ReviewedRollout rollout,Guid[] targets,DeployMode mode,ReleaseAssertion[] assertions)
    {
        ValidateSettings(rollout.Settings);
        if(mode!=DeployMode.Apply || !assertions.Any(a=>a.Phase=="Post"))throw new InvalidOperationException("Progressive Apply requires a frozen release with post-deployment SQL validation.");
        if(rollout.PipelineId==Guid.Empty || rollout.Cohorts is not {Length:>0 and <=100} || rollout.Cohorts.Any(c=>c is not {Length:>0 and <=50}) || rollout.Cohorts.Skip(1).Any(c=>c.Length>rollout.Settings.BatchSize)
            || rollout.StageIndex<0 || rollout.StageIndex>=rollout.Cohorts.Length || rollout.Cohorts.Sum(c=>c.Length)>100 || rollout.Cohorts.SelectMany(c=>c).Distinct().Count()!=rollout.Cohorts.Sum(c=>c.Length)
            || !rollout.Cohorts[rollout.StageIndex].Order().SequenceEqual(targets.Distinct().Order()))throw new InvalidOperationException("The reviewed rollout cohorts do not match this stage.");
    }
    internal static void ValidateBinding(PlanDocument plan,Deployment deployment)
    {
        if(plan.Rollout is not {} rollout)return;
        Validate(rollout,deployment.TargetIds,deployment.Mode,plan.Assertions ?? []);
        if(rollout.PipelineId!=deployment.PipelineId || rollout.StageIndex!=deployment.StageIndex)throw new InvalidOperationException("The reviewed rollout stage changed. Create a new plan and approval.");
    }
    private static string Snapshot(ReviewedRollout rollout)=>JsonSerializer.Serialize(rollout with {StageIndex=0});

    internal static async Task<ReviewedRollout?> ValidateLinkAsync(AppDbContext db,Deployment previous,Deployment next)
    {
        var previousPlan=previous.PlanId is {} first?DeploymentPlanner.ValidateBinding(await DeploymentPlanner.GetAsync(db,first),previous):null;
        var nextPlan=next.PlanId is {} second?DeploymentPlanner.ValidateBinding(await DeploymentPlanner.GetAsync(db,second),next):null;
        if(previousPlan?.Rollout is null && nextPlan?.Rollout is null)return null;
        if(previous.Status!=DeploymentStatuses.Succeeded || previousPlan?.Rollout is not {} before || nextPlan?.Rollout is not {} after || before.StageIndex+1!=after.StageIndex
            || Snapshot(before)!=Snapshot(after) || previousPlan.ReleaseId!=nextPlan.ReleaseId || previousPlan.ReleaseSha256!=nextPlan.ReleaseSha256)
            throw new InvalidOperationException("The preceding cohort or reviewed rollout is inconsistent. Review the pipeline before release.");
        return after;
    }

    internal static async Task PrepareNextAsync(AppDbContext db,Deployment current,Deployment next,DateTime now)
    {
        var rollout=await ValidateLinkAsync(db,current,next);
        next.ObservationUntilUtc=rollout?.Settings.ObservationSeconds>0?now.AddSeconds(rollout.Settings.ObservationSeconds):null;
        next.Status=next.ObservationUntilUtc.HasValue?DeploymentStatuses.Observing
            :rollout?.Settings.PauseBetweenBatches==true?DeploymentStatuses.AwaitingRelease
            :DeploymentStatuses.RequiresApproval(next.Mode)?DeploymentStatuses.PendingApproval:DeploymentStatuses.Queued;
    }

    internal static async Task<List<Deployment>> ReleaseDueAsync(AppDbContext db,DateTime now,CancellationToken ct)
    {
        var due=await db.Deployments.AsNoTracking().Where(d=>d.Status==DeploymentStatuses.Observing && d.ObservationUntilUtc<=now).OrderBy(d=>d.ObservationUntilUtc).Take(32).Select(d=>d.Id).ToListAsync(ct);
        var released=new List<Deployment>();
        foreach(var id in due) {
            await using var transaction=await db.Database.BeginTransactionAsync(ct);
            db.ChangeTracker.Clear();var next=await db.Deployments.SingleAsync(d=>d.Id==id,ct);
            if(next.Status!=DeploymentStatuses.Observing || next.ObservationUntilUtc>now)continue;
            var previous=await db.Deployments.SingleAsync(d=>d.PipelineId==next.PipelineId && d.StageIndex==next.StageIndex-1,ct);
            try {
                var rollout=await ValidateLinkAsync(db,previous,next) ?? throw new InvalidOperationException("The observation has no reviewed rollout.");
                next.Status=rollout.Settings.PauseBetweenBatches || next.PauseRequestedAtUtc.HasValue?DeploymentStatuses.AwaitingRelease:DeploymentStatuses.PendingApproval;
                db.AuditEvents.Add(new AuditEvent {WorkspaceId=next.WorkspaceId,Action="FinishRolloutObservation",ResourceType="Deployment",ResourceId=next.Id.ToString()});
                released.Add(next);
            } catch(InvalidOperationException ex) {
                next.Status=DeploymentStatuses.Failed;next.CancelReason=ex.Message;
                var later=await db.Deployments.Where(d=>d.PipelineId==next.PipelineId && d.StageIndex>next.StageIndex && d.Status==DeploymentStatuses.Blocked).ToListAsync(ct);
                foreach(var stage in later)stage.Status=DeploymentStatuses.Cancelled;
            }
            await db.SaveChangesAsync(ct);await transaction.CommitAsync(ct);
        }
        return released;
    }
}
