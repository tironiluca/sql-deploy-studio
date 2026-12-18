using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;

namespace SqlDeploy.Api.Services;

internal static class LogVisibility
{
    public static async Task<(HashSet<Guid> Targets,bool All)> ResolveAsync(AppDbContext db,Deployment deployment,CancellationToken ct=default)
    {
        var ids=deployment.TargetIds.Concat(await db.DeploymentTargetStatuses.Where(s=>s.DeploymentId==deployment.Id).Select(s=>s.TargetId).ToArrayAsync(ct)).Distinct().ToArray();
        var visible=await EnvironmentVisibility.TargetsAsync(db,ids,WorkspacePermission.Query,await EnvironmentVisibility.DeploymentPlanAsync(db,deployment),ct);
        var current=await db.Targets.AsNoTracking().Where(t=>visible.Contains(t.Id)).ToArrayAsync(ct);
        foreach(var id in visible.ToArray()){var target=current.FirstOrDefault(t=>t.Id==id);if(target is null || !await db.EnvironmentAllowedAsync(target,WorkspacePermission.Query,ct))visible.Remove(id);}
        return (visible,ids.Length>0 && visible.Count==ids.Length);
    }
}
