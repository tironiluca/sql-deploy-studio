using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;

namespace SqlDeploy.Api.Services;

public static class EnvironmentVisibility
{
    private static readonly WorkspacePermission[] Actions=[WorkspacePermission.Query,WorkspacePermission.Deploy,WorkspacePermission.Approve,WorkspacePermission.ManageConnections];
    public static async Task<HashSet<Guid>> TargetsAsync(AppDbContext db,IEnumerable<Guid> ids,WorkspacePermission anyOf,PlanDocument? plan=null,CancellationToken ct=default)
    {
        var selected=ids.Distinct().ToArray();if(db.ActiveWorkspace is null)return selected.ToHashSet();
        var targets=await db.Targets.AsNoTracking().Where(t=>selected.Contains(t.Id)).ToDictionaryAsync(t=>t.Id,ct);var allowed=new HashSet<Guid>();
        foreach(var id in selected) {
            var environment=plan?.Targets.SingleOrDefault(t=>t.TargetId==id)?.Environment ?? targets.GetValueOrDefault(id)?.Environment;
            if(await EnvironmentAsync(db,environment,anyOf,ct))allowed.Add(id);
        }
        return allowed;
    }
    public static async Task<bool> EnvironmentAsync(AppDbContext db,string? environment,WorkspacePermission anyOf,CancellationToken ct=default)
    {
        if(db.ActiveWorkspace is null)return true;
        var permitted=Actions.Where(action=>(anyOf&action)!=0 && db.Permissions.HasFlag(action)).ToArray();if(permitted.Length==0)return false;
        if(environment is null) {
            // Old evidence can lack its original environment. Do not infer an
            // unrestricted source once this workspace has restricted policies.
            var policies=await db.EnvironmentPolicies.AsNoTracking().ToListAsync(ct);
            return policies.All(p=>EnvironmentPolicies.Read(p).ActionGrants is null);
        }
        foreach(var action in permitted)if(await db.EnvironmentAllowedAsync(new Target {Environment=environment},action,ct))return true;
        return false;
    }
    public static async Task<PlanDocument?> DeploymentPlanAsync(AppDbContext db,Deployment deployment)=>deployment.PlanId is {} id?DeploymentPlanner.Read(await DeploymentPlanner.GetAsync(db,id)):null;
    public static async Task RequireSnapshotAsync(AppDbContext db,SchemaSnapshot snapshot,WorkspacePermission permission=WorkspacePermission.Query)
    {
        var environment=snapshot.SourceEnvironment;
        if(environment is null && snapshot.SourceTargetId is {} targetId)environment=await db.Targets.Where(t=>t.Id==targetId).Select(t=>t.Environment).SingleOrDefaultAsync();
        if(!await EnvironmentAsync(db,environment,permission))throw new UnauthorizedAccessException("This snapshot's environment action is not granted.");
    }
}
