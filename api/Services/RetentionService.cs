using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;

namespace SqlDeploy.Api.Services;

public sealed record RetentionCandidates(Guid[] SqlScripts,Guid[] Logs,Guid[] QueryHistory,Guid[] Snapshots,Guid[] Plans,Guid[] Releases,bool Truncated);
public sealed class RetentionReferenceLimitException():InvalidOperationException("Artifact references exceed the 20 MiB online review limit. Keep snapshot/release artifacts or use a separately reviewed offline cleanup.");
public static class RetentionService
{
    public static void Validate(RetentionRules rules){if(rules is null || new[]{rules.SqlTextDays,rules.LogDays,rules.QueryHistoryDays,rules.SnapshotDays,rules.ReleaseArtifactDays}.Any(d=>d is <1 or >36500))throw new ArgumentException("Retention days must be blank (keep) or between 1 and 36500.");}
    private static DateTime Cutoff(DateTime now,int? days)=>days.HasValue?now.AddDays(-days.Value):DateTime.MinValue;
    public static async Task<RetentionCandidates> CandidatesAsync(AppDbContext db,RetentionRules rules,DateTime at,CancellationToken ct)
    {
        Validate(rules);var sqlCutoff=Cutoff(at,rules.SqlTextDays);var logCutoff=Cutoff(at,rules.LogDays);var historyCutoff=Cutoff(at,rules.QueryHistoryDays);var snapshotCutoff=Cutoff(at,rules.SnapshotDays);var artifactCutoff=Cutoff(at,rules.ReleaseArtifactDays);
        var runs=await db.Deployments.AsNoTracking().Where(d=>(d.Status=="Succeeded" || d.Status=="RolledBack" || d.Status=="Rejected" || d.Status=="Cancelled") && (db.DeploymentScripts.Any(s=>s.DeploymentId==d.Id && s.CapturedAt<sqlCutoff && s.Sql!="") || db.DeploymentLogs.Any(l=>l.DeploymentId==d.Id && l.Timestamp<logCutoff))).OrderBy(d=>d.CreatedAt).Take(2001).ToArrayAsync(ct);var safe=new List<Guid>();
        foreach(var run in runs.Take(2000))
        {
            if(!(await LogVisibility.ResolveAsync(db,run,ct)).All || await db.DeploymentAttempts.AnyAsync(a=>a.DeploymentId==run.Id && a.State=="Running",ct) || await db.DeploymentSteps.AnyAsync(s=>s.DeploymentId==run.Id && (s.State=="Running" || s.State=="NeedsReconciliation"),ct))continue;
            if((await EnvironmentVisibility.TargetsAsync(db,run.TargetIds,WorkspacePermission.Deploy,await EnvironmentVisibility.DeploymentPlanAsync(db,run),ct)).Count!=run.TargetIds.Distinct().Count())continue;
            var targets=await db.Targets.AsNoTracking().Where(t=>run.TargetIds.Contains(t.Id)).ToArrayAsync(ct);var permitted=true;foreach(var target in targets)permitted&=await db.EnvironmentAllowedAsync(target,WorkspacePermission.Deploy,ct);if(permitted)safe.Add(run.Id);
        }
        var sql=await db.DeploymentScripts.AsNoTracking().Where(s=>safe.Contains(s.DeploymentId) && s.CapturedAt<sqlCutoff && s.Sql!="").OrderBy(s=>s.CapturedAt).ThenBy(s=>s.Id).Select(s=>s.Id).Take(501).ToArrayAsync(ct);
        var logs=await db.DeploymentLogs.AsNoTracking().Where(l=>safe.Contains(l.DeploymentId) && l.Timestamp<logCutoff).OrderBy(l=>l.Timestamp).ThenBy(l=>l.Id).Select(l=>l.Id).Take(501).ToArrayAsync(ct);
        var history=await db.QueryHistory.AsNoTracking().Where(h=>h.ExecutedAtUtc<historyCutoff).OrderBy(h=>h.ExecutedAtUtc).ThenBy(h=>h.Id).Select(h=>h.Id).Take(501).ToArrayAsync(ct);
        // Private presets and current policy/template references can retain shared artifacts.
        string[] references=[];
        if(rules.SnapshotDays.HasValue || rules.ReleaseArtifactDays.HasValue){
        var referenceBytes=await db.UserPreferences.IgnoreQueryFilters().SumAsync(p=>(long)p.Json.Length,ct)+await db.EnvironmentPolicies.IgnoreQueryFilters().SumAsync(p=>(long)p.ContentJson.Length,ct)+await db.RolloutTemplates.IgnoreQueryFilters().SumAsync(p=>(long)p.DefinitionJson.Length,ct)+await db.ReleaseBundles.IgnoreQueryFilters().SumAsync(p=>(long)p.ContentJson.Length,ct);if(referenceBytes>20*1024*1024)throw new RetentionReferenceLimitException();
        references=(await db.UserPreferences.IgnoreQueryFilters().AsNoTracking().Select(p=>p.Json).ToArrayAsync(ct))
            .Concat(await db.EnvironmentPolicies.IgnoreQueryFilters().AsNoTracking().Select(p=>p.ContentJson).ToArrayAsync(ct))
            .Concat(await db.RolloutTemplates.IgnoreQueryFilters().AsNoTracking().Select(t=>t.DefinitionJson).ToArrayAsync(ct))
            .Concat(await db.ReleaseBundles.IgnoreQueryFilters().AsNoTracking().Select(r=>r.ContentJson).ToArrayAsync(ct)).ToArray();}
        bool Mentioned(Guid id,string? hash=null)=>references.Any(json=>json.Contains(id.ToString(),StringComparison.OrdinalIgnoreCase) || json.Contains(id.ToString("N"),StringComparison.OrdinalIgnoreCase) || hash is {Length:>0} && json.Contains(hash,StringComparison.OrdinalIgnoreCase));
        var snapshotScan=await db.SchemaSnapshots.AsNoTracking().Where(s=>s.CreatedAt<snapshotCutoff && !db.DriftPolicies.IgnoreQueryFilters().Any(p=>p.BaselineSnapshotId==s.Id) && !db.DriftObservations.IgnoreQueryFilters().Any(o=>o.BaselineSnapshotId==s.Id)).OrderBy(s=>s.CreatedAt).ThenBy(s=>s.Id).Take(2001).ToArrayAsync(ct);
        var snapshots=new List<Guid>();foreach(var snapshot in snapshotScan.Take(2000))
        {
            if(Mentioned(snapshot.Id))continue;try{await EnvironmentVisibility.RequireSnapshotAsync(db,snapshot,WorkspacePermission.Query);await EnvironmentVisibility.RequireSnapshotAsync(db,snapshot,WorkspacePermission.Deploy);snapshots.Add(snapshot.Id);if(snapshots.Count==501)break;}catch(UnauthorizedAccessException){}
        }
        var plans=await db.DeploymentPlans.AsNoTracking().Where(p=>p.CreatedAtUtc<artifactCutoff && !db.Deployments.IgnoreQueryFilters().Any(d=>d.PlanId==p.Id) && !db.ValidationEvidence.IgnoreQueryFilters().Any(v=>v.PlanId==p.Id) && !db.ReleaseReviewEntries.IgnoreQueryFilters().Any(r=>r.PlanId==p.Id) && !db.ApiSubmissions.IgnoreQueryFilters().Any(s=>s.ResourceId==p.Id)).OrderBy(p=>p.CreatedAtUtc).ThenBy(p=>p.Id).Select(p=>p.Id).Take(501).ToArrayAsync(ct);
        var releaseScan=await db.ReleaseBundles.AsNoTracking().Where(r=>r.CreatedAtUtc<artifactCutoff && !db.Deployments.IgnoreQueryFilters().Any(d=>d.ReleaseId==r.Id) && !db.DeploymentPlans.IgnoreQueryFilters().Any(p=>p.ReleaseId==r.Id) && !db.ReleaseBundles.IgnoreQueryFilters().Any(child=>child.ParentReleaseId==r.Id) && !db.ValidationEvidence.IgnoreQueryFilters().Any(v=>v.ReleaseId==r.Id) && !db.ReleaseReviewEntries.IgnoreQueryFilters().Any(v=>v.ReleaseId==r.Id) && !db.ApiSubmissions.IgnoreQueryFilters().Any(s=>s.ResourceId==r.Id)).OrderBy(r=>r.CreatedAtUtc).ThenBy(r=>r.Id).Take(2001).ToArrayAsync(ct);
        var releases=new List<Guid>();foreach(var release in releaseScan.Take(2000))if(!Mentioned(release.Id,release.Sha256)){releases.Add(release.Id);if(releases.Count==501)break;}
        return new(sql.Take(500).ToArray(),logs.Take(500).ToArray(),history.Take(500).ToArray(),snapshots.Take(500).ToArray(),plans.Take(500).ToArray(),releases.Take(500).ToArray(),runs.Length>2000 || snapshotScan.Length>2000 || releaseScan.Length>2000 || new[]{sql.Length,logs.Length,history.Length,snapshots.Count,plans.Length,releases.Count}.Any(n=>n>500));
    }
    public static string Serialize(RetentionCandidates candidates)=>JsonSerializer.Serialize(candidates);
    public static object Counts(RetentionCandidates candidates)=>new{sqlText=candidates.SqlScripts.Length,logs=candidates.Logs.Length,queryHistory=candidates.QueryHistory.Length,snapshots=candidates.Snapshots.Length,plans=candidates.Plans.Length,releases=candidates.Releases.Length,candidates.Truncated};
}
