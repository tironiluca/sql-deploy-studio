using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;

namespace SqlDeploy.Api.Services;

public static class AutomationAccess
{
    public const string Scheme="Automation";
    public const WorkspacePermission AllowedPermissions=WorkspacePermission.View|WorkspacePermission.Query|WorkspacePermission.Deploy;
    public static bool IsService(AppUser user)=>user.IdentityKey.StartsWith("automation:",StringComparison.Ordinal);
    public static string Issue(AutomationIdentity identity) {
        var token="sdp_"+identity.Id.ToString("N")+"_"+Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        identity.TokenHash=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));return token;
    }
    public static async Task<AutomationIdentity?> GrantAsync(AppDbContext db,AppUser user,string? workspace=null,CancellationToken ct=default) {
        if(user.Disabled || !IsService(user))return null;
        var identity=await db.AutomationIdentities.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync(i=>i.ServiceUserId==user.Id && !i.Disabled && i.ExpiresAtUtc>DateTime.UtcNow,ct);
        if(identity is null || workspace is not null && identity.WorkspaceId!=workspace || identity.WorkspaceId is null || !identity.WorkspaceId.StartsWith("project:") || !Guid.TryParse(identity.WorkspaceId[8..],out var project))return null;
        try {var targets=Targets(identity);if(targets.Length is 0 or >100 || targets.Contains(Guid.Empty))return null;}catch(JsonException){return null;}
        if(!await db.ProjectMemberships.AnyAsync(m=>m.ProjectId==project && m.UserId==user.Id && (m.Permissions&identity.Permissions)==identity.Permissions,ct))return null;
        var owner=await db.Users.AsNoTracking().SingleOrDefaultAsync(u=>u.Id==identity.OwnerUserId && !u.Disabled,ct);
        if(owner is null || IsService(owner) || await ProjectAuthorization.PermissionsAsync(db,project,owner,ct)!=WorkspacePermission.All)return null;
        return identity;
    }
    public static Guid[] Targets(AutomationIdentity identity)=>JsonSerializer.Deserialize<Guid[]>(identity.TargetIdsJson) ?? [];
    public static async Task RevokeWorkAsync(AppDbContext db,Guid userId) {
        var now=DateTime.UtcNow;
        foreach(var deployment in await db.Deployments.Where(d=>d.ActorUserId==userId && (d.Status=="PendingApproval" || d.Status=="Blocked" || d.Status=="Scheduled" || d.Status=="Queued" || d.Status=="Observing" || d.Status=="AwaitingRelease" || d.Status=="Running")).ToArrayAsync()) {
            if(deployment.Status=="Running"){deployment.CancellationRequestedAtUtc=now;deployment.CancellationRequestedBy="Service identity revoked";}
            else{deployment.Status="Cancelled";deployment.CancelledAt=now;deployment.CancelReason="Service identity revoked";}
        }
    }
    public static bool AllowsApi(string controller,string action,string method)=>controller switch {
        "Releases"=>method is "GET" or "POST",
        "Plans"=>method is "GET" or "POST",
        "Deployments"=>method=="GET" || action=="Create",
        "RunEvidence"=>method=="GET",
        "GitReleases"=>action=="Import" && method=="POST",
        "Workspace"=>action=="Session",
        "Auth"=>action=="Me",
        _=>false
    };
}
