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
        // Apply repeats this inside the write transaction, which blocks every other
        // writer, so it reads in bulk and asks each question only once.
        var runs=await db.Deployments.AsNoTracking().Where(d=>(d.Status=="Succeeded" || d.Status=="RolledBack" || d.Status=="Rejected" || d.Status=="Cancelled") && (db.DeploymentScripts.Any(s=>s.DeploymentId==d.Id && s.CapturedAt<sqlCutoff && s.Sql!="") || db.DeploymentLogs.Any(l=>l.DeploymentId==d.Id && l.Timestamp<logCutoff))).OrderBy(d=>d.CreatedAt).Select(d=>new{d.Id,d.TargetIds,d.PlanId}).Take(2001).ToArrayAsync(ct);var safe=new List<Guid>();
        var environments=runs.Length==0?[]:await db.Targets.AsNoTracking().ToDictionaryAsync(t=>t.Id,t=>t.Environment,ct);
        var decisions=new Dictionary<(string? Environment,WorkspacePermission Permission,bool Source),bool>();
        // The source environment of a run is the one its plan was reviewed for.
        async Task<bool> PermittedAsync(string? environment,WorkspacePermission permission,bool source)
        {
            if(!decisions.TryGetValue((environment,permission,source),out var allowed))
                decisions[(environment,permission,source)]=allowed=source?await EnvironmentVisibility.EnvironmentAsync(db,environment,permission,ct):await db.EnvironmentAllowedAsync(new Target{Environment=environment!},permission,ct);
            return allowed;
        }
        foreach(var chunk in runs.Take(2000).Chunk(100))
        {
            var ids=chunk.Select(r=>r.Id).ToArray();var planIds=chunk.Where(r=>r.PlanId.HasValue).Select(r=>r.PlanId!.Value).Distinct().ToArray();
            var unfinished=(await db.DeploymentAttempts.Where(a=>ids.Contains(a.DeploymentId) && a.State=="Running").Select(a=>a.DeploymentId).ToArrayAsync(ct)).Concat(await db.DeploymentSteps.Where(s=>ids.Contains(s.DeploymentId) && (s.State=="Running" || s.State=="NeedsReconciliation")).Select(s=>s.DeploymentId).ToArrayAsync(ct)).ToHashSet();
            var reached=(await db.DeploymentTargetStatuses.Where(s=>ids.Contains(s.DeploymentId)).Select(s=>new{s.DeploymentId,s.TargetId}).ToArrayAsync(ct)).ToLookup(s=>s.DeploymentId,s=>s.TargetId);
            var documents=(await db.DeploymentPlans.AsNoTracking().Where(p=>planIds.Contains(p.Id)).ToArrayAsync(ct)).ToDictionary(p=>p.Id,p=>DeploymentPlanner.Read(p));
            foreach(var run in chunk)
            {
                if(unfinished.Contains(run.Id))continue;
                var plan=run.PlanId is {} planId?documents.GetValueOrDefault(planId) ?? throw new InvalidOperationException("The selected plan is unavailable in this workspace."):null;
                var selected=run.TargetIds.ToHashSet();var targets=selected.Union(reached[run.Id]).ToArray();var permitted=targets.Length>0;
                foreach(var id in targets)
                {
                    // Every target must still exist, and both its reviewed and its current environment must allow the action.
                    if(!environments.TryGetValue(id,out var current)){permitted=false;break;}
                    var source=plan?.Targets.SingleOrDefault(t=>t.TargetId==id)?.Environment ?? current;
                    permitted=await PermittedAsync(source,WorkspacePermission.Query,true) && await PermittedAsync(current,WorkspacePermission.Query,false)
                        && (!selected.Contains(id) || await PermittedAsync(source,WorkspacePermission.Deploy,true) && await PermittedAsync(current,WorkspacePermission.Deploy,false));
                    if(!permitted)break;
                }
                if(permitted)safe.Add(run.Id);
            }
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
        // NOT IN reads each referencing table once. These columns have no index, so a
        // correlated check would read the whole table again for every artifact.
        var snapshotScan=await db.SchemaSnapshots.AsNoTracking().Where(s=>s.CreatedAt<snapshotCutoff && !db.DriftPolicies.IgnoreQueryFilters().Select(p=>p.BaselineSnapshotId).Contains(s.Id) && !db.DriftObservations.IgnoreQueryFilters().Select(o=>o.BaselineSnapshotId).Contains(s.Id)).OrderBy(s=>s.CreatedAt).ThenBy(s=>s.Id).Select(s=>new{s.Id,s.SourceEnvironment,s.SourceTargetId}).Take(2001).ToArrayAsync(ct);
        var usedReleases=db.Deployments.IgnoreQueryFilters().Where(d=>d.ReleaseId!=null).Select(d=>d.ReleaseId!.Value).Concat(db.DeploymentPlans.IgnoreQueryFilters().Select(p=>p.ReleaseId)).Concat(db.ReleaseBundles.IgnoreQueryFilters().Where(r=>r.ParentReleaseId!=null).Select(r=>r.ParentReleaseId!.Value)).Concat(db.ValidationEvidence.IgnoreQueryFilters().Select(v=>v.ReleaseId)).Concat(db.ReleaseReviewEntries.IgnoreQueryFilters().Where(v=>v.ReleaseId!=null).Select(v=>v.ReleaseId!.Value)).Concat(db.ApiSubmissions.IgnoreQueryFilters().Select(s=>s.ResourceId));
        var usedPlans=db.Deployments.IgnoreQueryFilters().Where(d=>d.PlanId!=null).Select(d=>d.PlanId!.Value).Concat(db.ValidationEvidence.IgnoreQueryFilters().Select(v=>v.PlanId)).Concat(db.ReleaseReviewEntries.IgnoreQueryFilters().Where(r=>r.PlanId!=null).Select(r=>r.PlanId!.Value)).Concat(db.ApiSubmissions.IgnoreQueryFilters().Select(s=>s.ResourceId));
        var plans=await db.DeploymentPlans.AsNoTracking().Where(p=>p.CreatedAtUtc<artifactCutoff && !usedPlans.Contains(p.Id)).OrderBy(p=>p.CreatedAtUtc).ThenBy(p=>p.Id).Select(p=>p.Id).Take(501).ToArrayAsync(ct);
        var releaseScan=await db.ReleaseBundles.AsNoTracking().Where(r=>r.CreatedAtUtc<artifactCutoff && !usedReleases.Contains(r.Id)).OrderBy(r=>r.CreatedAtUtc).ThenBy(r=>r.Id).Select(r=>new{r.Id,r.Sha256}).Take(2001).ToArrayAsync(ct);
        var mentioned=Mentioned(references,snapshotScan.Take(2000).Select(s=>s.Id).Concat(releaseScan.Take(2000).Select(r=>r.Id)),releaseScan.Take(2000).Select(r=>r.Sha256));
        var snapshots=new List<Guid>();foreach(var snapshot in snapshotScan.Take(2000))
        {
            if(mentioned.Contains(snapshot.Id.ToString()))continue;
            var environment=snapshot.SourceEnvironment;if(environment is null && snapshot.SourceTargetId is {} targetId)environment=await db.Targets.Where(t=>t.Id==targetId).Select(t=>t.Environment).SingleOrDefaultAsync(ct);
            if(!await PermittedAsync(environment,WorkspacePermission.Query,true) || !await PermittedAsync(environment,WorkspacePermission.Deploy,true))continue;
            snapshots.Add(snapshot.Id);if(snapshots.Count==501)break;
        }
        var releases=releaseScan.Take(2000).Where(r=>!mentioned.Contains(r.Id.ToString()) && !mentioned.Contains(r.Sha256)).Select(r=>r.Id).Take(501).ToList();
        return new(sql.Take(500).ToArray(),logs.Take(500).ToArray(),history.Take(500).ToArray(),snapshots.Take(500).ToArray(),plans.Take(500).ToArray(),releases.Take(500).ToArray(),runs.Length>2000 || snapshotScan.Length>2000 || releaseScan.Length>2000 || new[]{sql.Length,logs.Length,history.Length,snapshots.Count,plans.Length,releases.Count}.Any(n=>n>500));
    }
    // Which of these IDs (with or without dashes) and hashes occur anywhere in the
    // references, in one pass over the text. IDs are returned with dashes.
    internal static HashSet<string> Mentioned(IEnumerable<string> references,IEnumerable<Guid> ids,IEnumerable<string> hashes)
    {
        var tokens=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        foreach(var id in ids){tokens[id.ToString()]=id.ToString();tokens[id.ToString("N")]=id.ToString();}
        foreach(var hash in hashes)if(hash.Length>0)tokens[hash]=hash;
        var found=new HashSet<string>(StringComparer.OrdinalIgnoreCase);if(tokens.Count==0)return found;
        var lookup=tokens.GetAlternateLookup<ReadOnlySpan<char>>();var lengths=tokens.Keys.Select(t=>t.Length).Distinct().ToArray();
        foreach(var reference in references)
        {
            var text=reference.AsSpan();
            while(true)
            {
                var start=text.IndexOfAny(TokenCharacters);if(start<0)break;text=text[start..];
                var end=text.IndexOfAnyExcept(TokenCharacters);var run=end<0?text:text[..end];
                foreach(var length in lengths)for(var at=0;at+length<=run.Length;at++)if(lookup.TryGetValue(run.Slice(at,length),out var token))found.Add(token);
                text=text[run.Length..];
            }
        }
        return found;
    }
    private static readonly System.Buffers.SearchValues<char> TokenCharacters=System.Buffers.SearchValues.Create("0123456789abcdefABCDEF-");
    public static string Serialize(RetentionCandidates candidates)=>JsonSerializer.Serialize(candidates);
    public static object Counts(RetentionCandidates candidates)=>new{sqlText=candidates.SqlScripts.Length,logs=candidates.Logs.Length,queryHistory=candidates.QueryHistory.Length,snapshots=candidates.Snapshots.Length,plans=candidates.Plans.Length,releases=candidates.Releases.Length,candidates.Truncated};
}
