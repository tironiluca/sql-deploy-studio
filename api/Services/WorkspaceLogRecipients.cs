using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;

namespace SqlDeploy.Api.Services;

internal static class WorkspaceLogRecipients
{
    public static async Task<Guid[]> ResolveAsync(AppDbContext db, string scope,Guid? targetId=null,Guid[]? connectedUsers=null)
    {
        if(connectedUsers is {Length:0})return [];
        var candidates=db.Users.Where(u=>!u.Disabled && (connectedUsers==null || connectedUsers.Contains(u.Id)));
        if (scope.StartsWith("user:") && Guid.TryParse(scope[5..], out var owner))
            return await candidates.Where(u=>u.Id==owner).Select(u=>u.Id).ToArrayAsync();
        if (scope.StartsWith("project:") && Guid.TryParse(scope[8..], out var project)) {
            var hasGroups=await db.ProjectGroupGrants.AnyAsync(g=>g.ProjectId==project);
            if(!hasGroups)candidates=candidates.Where(u=>db.ProjectMemberships.Any(m=>m.ProjectId==project && m.UserId==u.Id && (m.Permissions&WorkspacePermission.Query)!=0));
            var users=await candidates.AsNoTracking().ToArrayAsync();var result=new List<Guid>();
            var environment=targetId is {} target?await db.Targets.IgnoreQueryFilters().Where(t=>t.Id==target && (t.WorkspaceId ?? "legacy")==scope).Select(t=>t.Environment).SingleOrDefaultAsync():null;
            foreach(var user in users) {
                if(!(await ProjectAuthorization.PermissionsAsync(db,project,user)).HasFlag(WorkspacePermission.Query))continue;
                if(environment is not null) {if(!await ProjectAuthorization.EnvironmentAllowedAsync(db,scope,user,environment,WorkspacePermission.Query))continue;}
                else if((await db.EnvironmentPolicies.IgnoreQueryFilters().Where(p=>p.WorkspaceId==scope).AsNoTracking().ToListAsync()).Any(p=>EnvironmentPolicies.Read(p).ActionGrants is not null))continue;
                result.Add(user.Id);
            }
            return result.ToArray();
        }
        if (scope == "legacy") return await db.LegacyWorkspaceStates.AnyAsync() ? []
            : await candidates.Where(u => u.LegacyAdministrator).Select(u => u.Id).ToArrayAsync();
        return [];
    }
}
