using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;

namespace SqlDeploy.Api.Services;

public static class WorkspaceDashboard
{
    public static async Task<object> ReadAsync(AppDbContext db,string name,bool windowsApprover,DateTime now,CancellationToken ct=default)
    {
        const WorkspacePermission readers=WorkspacePermission.Query|WorkspacePermission.Deploy|WorkspacePermission.Approve;
        var targets=await db.Targets.AsNoTracking().OrderBy(t=>t.Name).Take(1001).ToArrayAsync(ct);
        var query=await EnvironmentVisibility.TargetsAsync(db,targets.Take(1000).Select(t=>t.Id),WorkspacePermission.Query,ct:ct);
        var recent=await db.Deployments.AsNoTracking().OrderByDescending(d=>d.CreatedAt).Take(26).ToArrayAsync(ct);
        var approvalCandidates=windowsApprover && db.Permissions.HasFlag(WorkspacePermission.Approve)?await db.Deployments.AsNoTracking().Where(d=>d.Status=="PendingApproval").OrderBy(d=>d.CreatedAt).Take(101).ToArrayAsync(ct):[];
        var approvals=new List<object>();foreach(var deployment in approvalCandidates.Take(100)){
            var frozen=await EnvironmentVisibility.DeploymentPlanAsync(db,deployment);
            if((await EnvironmentVisibility.TargetsAsync(db,deployment.TargetIds,WorkspacePermission.Approve,frozen,ct)).Count>0)approvals.Add(new{deployment.Id,deployment.RequestedBy,deployment.Mode,createdAtUtc=Utc(deployment.CreatedAt)});
        }
        var checks=await db.ValidationEvidence.AsNoTracking().Where(e=>e.Status!="Passed" && e.Status!="Skipped" && e.Status!="Cancelled").OrderByDescending(e=>e.CreatedAtUtc).Take(201).ToArrayAsync(ct);
        var failedChecks=new List<object>();foreach(var check in checks){
            var deployment=await db.Deployments.AsNoTracking().SingleAsync(d=>d.Id==check.DeploymentId,ct);
            if((await EnvironmentVisibility.TargetsAsync(db,[check.TargetId],readers,await EnvironmentVisibility.DeploymentPlanAsync(db,deployment),ct)).Count>0 && failedChecks.Count<25)failedChecks.Add(new{check.Id,check.DeploymentId,check.TargetId,check.AssertionId,check.Phase,check.Status,createdAtUtc=Utc(check.CreatedAtUtc)});
        }
        var profiles=await db.ConnectionProfiles.AsNoTracking().Where(p=>query.Contains(p.TargetId)).OrderBy(p=>p.Name).Take(1001).ToArrayAsync(ct);
        var profileIds=profiles.Take(1000).Select(p=>p.Id).ToArray();
        var health=await db.ConnectionHealth.AsNoTracking().Where(h=>profileIds.Contains(h.ProfileId)).Take(1000).ToArrayAsync(ct);
        var tasks=windowsApprover?await db.SchemaPollingTasks.AsNoTracking().Where(t=>query.Contains(t.TargetId)).Take(501).ToArrayAsync(ct):[];
        var taskIds=tasks.Select(t=>t.Id).ToArray();
        var polls=await db.SchemaPollingRuns.AsNoTracking().Where(r=>taskIds.Contains(r.TaskId)).OrderByDescending(r=>r.StartedAtUtc).Take(1001).ToArrayAsync(ct);
        var snapshots=await db.SchemaSnapshots.AsNoTracking().OrderByDescending(s=>s.CreatedAt).Take(501).ToArrayAsync(ct);
        var staleSnapshots=new List<object>();foreach(var snapshot in snapshots.Take(500).Where(s=>s.CreatedAt<now.AddHours(-48))){try{await EnvironmentVisibility.RequireSnapshotAsync(db,snapshot);staleSnapshots.Add(new{snapshot.Id,snapshot.SourceTargetName,snapshot.Environment,createdAtUtc=Utc(snapshot.CreatedAt)});}catch(UnauthorizedAccessException){}if(staleSnapshots.Count==25)break;}
        var driftSignals=new List<object>();foreach(var poll in polls.Where(r=>r.OutOfBand)){if(await EnvironmentVisibility.EnvironmentAsync(db,poll.SourceEnvironment,WorkspacePermission.Query,ct))driftSignals.Add(new{poll.Id,poll.TaskId,poll.Status,poll.AddedCount,poll.ChangedCount,poll.RemovedCount,detectedAtUtc=Utc(poll.StartedAtUtc)});if(driftSignals.Count==25)break;}
        var policies=await db.EnvironmentPolicies.AsNoTracking().ToArrayAsync(ct);var windows=new List<object>();
        foreach(var policy in policies){if(!await EnvironmentVisibility.EnvironmentAsync(db,policy.Environment,readers,ct))continue;var rules=EnvironmentPolicies.Read(policy);windows.Add(new{policy.Environment,maintenanceWindows=(rules.MaintenanceWindows ?? []).Where(w=>w.EndUtc.UtcDateTime>now).Take(20),freezes=(rules.Freezes ?? []).Where(w=>w.EndUtc.UtcDateTime>now).Take(20)});}
        var sandboxAccess=db.Permissions.HasFlag(WorkspacePermission.Query|WorkspacePermission.Deploy);
        var sandboxes=sandboxAccess?await db.CloneJobs.AsNoTracking().Where(j=>j.ActiveDestinationKey!=null).Take(101).ToArrayAsync(ct):[];
        return new{workspaceId=db.ActiveWorkspace,name,generatedAtUtc=Utc(now),staleCaptureHours=48,
            recentRuns=recent.Take(25).Select(d=>new{d.Id,d.Status,d.Mode,d.RequestedBy,createdAtUtc=Utc(d.CreatedAt),d.ReleaseSha256,d.PlanSha256}),approvals,failedChecks,
            staleSnapshots,
            captures=tasks.Take(500).Select(t=>{var last=polls.FirstOrDefault(r=>r.TaskId==t.Id);var captured=polls.FirstOrDefault(r=>r.TaskId==t.Id && (r.Status is "Published" or "NoChange" || r.CaptureJson!=null));return new{t.Id,t.TargetId,t.Alias,t.Enabled,nextDueAtUtc=Utc(t.NextDueAtUtc),lastStatus=last?.Status,lastCaptureAtUtc=Utc(captured?.StartedAtUtc),stale=t.Enabled && (captured is null || captured.StartedAtUtc<now.AddMinutes(-Math.Max(30,t.PollIntervalMinutes*2)))};}),
            driftSignals,
            connections=targets.Take(1000).Where(t=>query.Contains(t.Id)).Select(t=>new{t.Id,t.Name,profiles=profiles.Take(1000).Where(p=>p.TargetId==t.Id).Select(p=>{var probe=health.SingleOrDefault(h=>h.ProfileId==p.Id);return new{p.Id,p.Name,p.Disabled,expiresAtUtc=Utc(p.ExpiresAtUtc),lastSuccessfulTestAtUtc=Utc(p.LastSuccessfulTestAtUtc),status=p.Disabled?"Disabled":p.ExpiresAtUtc<=now?"Expired":probe is null?"NeverProbed":probe.ProfileRevision!=p.Revision || probe.TargetRevision!=t.Revision || probe.CheckedAtUtc<now.AddMinutes(-15)?"Stale":probe.Status,checkedAtUtc=Utc(probe?.CheckedAtUtc),durationMs=probe?.DurationMs};})}),
            expiringCredentials=profiles.Take(1000).Where(p=>p.Disabled || p.ExpiresAtUtc<=now.AddDays(30)).Select(p=>new{p.Id,p.TargetId,p.Name,p.IsService,p.Disabled,expiresAtUtc=Utc(p.ExpiresAtUtc),expired=p.ExpiresAtUtc<=now}),
            maintenance=windows,sandboxes=sandboxes.Take(100).Select(j=>new{j.Id,j.DestinationTargetId,j.Status,j.Phase,expiresAtUtc=Utc(j.ExpiresAtUtc),quarantined=j.Status!="Ready" || j.ExpiresAtUtc<=now}),
            truncated=new{targets=targets.Length>1000,recentRuns=recent.Length>25,approvals=approvalCandidates.Length>100,failedChecks=checks.Length>25,profiles=profiles.Length>1000,tasks=tasks.Length>500,polls=polls.Length>1000,snapshots=snapshots.Length>500,staleSnapshots=staleSnapshots.Count>=25,driftSignals=driftSignals.Count>=25,sandboxes=sandboxes.Length>100}};
    }
    private static DateTime? Utc(DateTime? date)=>date is {} value?DateTime.SpecifyKind(value,DateTimeKind.Utc):null;
    internal static string ProbeFailure(int number)=>number switch{18456 or 18452=>"AuthenticationFailed",229 or 916=>"PermissionDenied",4060=>"DatabaseOrPermissionUnavailable",-2=>"TimedOut",53 or 64 or 233 or 10060 or 10061 or 11001=>"Unreachable",_=>"ProbeFailed"};
}
