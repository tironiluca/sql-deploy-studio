using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;

namespace SqlDeploy.Api.Services;

public static class ProjectAuthorization
{
    internal static readonly IReadOnlyDictionary<string,WorkspacePermission> Roles=new Dictionary<string,WorkspacePermission>(StringComparer.OrdinalIgnoreCase) {
        ["Viewer"]=WorkspacePermission.View,["QueryUser"]=WorkspacePermission.View|WorkspacePermission.Query,
        ["Deployer"]=WorkspacePermission.View|WorkspacePermission.Query|WorkspacePermission.Deploy,
        ["Approver"]=WorkspacePermission.View|WorkspacePermission.Approve,["Administrator"]=WorkspacePermission.All};
    public static async Task<WorkspacePermission> PermissionsAsync(AppDbContext db,Guid project,AppUser user,CancellationToken ct=default)
    {
        if(user.Disabled)return 0;
        if(AutomationAccess.IsService(user))return (await AutomationAccess.GrantAsync(db,user,"project:"+project,ct))?.Permissions&AutomationAccess.AllowedPermissions ?? 0;
        var permissions=await db.ProjectMemberships.Where(m=>m.ProjectId==project && m.UserId==user.Id).Select(m=>m.Permissions).SingleOrDefaultAsync(ct);
        if(permissions==WorkspacePermission.All)return permissions;
        var mappings=await db.ProjectGroupGrants.Where(g=>g.ProjectId==project).AsNoTracking().ToArrayAsync(ct);
        if(mappings.Length==0)return permissions;
        IReadOnlySet<string> groups;
        try{groups=await db.DirectoryGroupsAsync(user,ct);}catch(UnauthorizedAccessException){return permissions;}
        foreach(var mapping in mappings.Where(m=>groups.Contains(m.GroupSid)))permissions|=mapping.Permissions;
        return permissions;
    }

    public static async Task<bool> EnvironmentAllowedAsync(AppDbContext db,string? workspace,AppUser user,string environment,WorkspacePermission permission,CancellationToken ct=default)
    {
        if(user.Disabled)return false;
        if(AutomationAccess.IsService(user)) {
            var grant=await AutomationAccess.GrantAsync(db,user,workspace,ct);if(grant is null || (grant.Permissions&permission)!=permission)return false;
            var owner=await db.Users.AsNoTracking().SingleAsync(u=>u.Id==grant.OwnerUserId,ct);
            if(!await EnvironmentAllowedAsync(db,workspace,owner,environment,permission,ct))return false;
        }
        var key=EnvironmentPolicies.EnvironmentKey(environment);
        var policy=await db.EnvironmentPolicies.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(p=>(p.WorkspaceId ?? "legacy")==workspace && p.Environment==key,ct);
        var grants=policy is null?null:EnvironmentPolicies.Read(policy).ActionGrants;
        if(grants is null)return true;
        var allowed=grants.Where(g=>g.UserId==user.Id).Aggregate((WorkspacePermission)0,(actions,grant)=>actions|grant.Permissions);
        if((allowed&permission)==permission)return true;
        if(!AutomationAccess.IsService(user) && grants.Any(g=>g.GroupSid is not null)) {
            IReadOnlySet<string> groups;try{groups=await db.DirectoryGroupsAsync(user,ct);}catch(UnauthorizedAccessException){return false;}
            foreach(var grant in grants.Where(g=>g.GroupSid is not null && groups.Contains(g.GroupSid)))allowed|=grant.Permissions;
        }
        return (allowed&permission)==permission;
    }
}
