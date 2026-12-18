using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;

namespace SqlDeploy.Api.Controllers;

[ApiController,Route("api/automation/identities")]
public sealed class AutomationIdentitiesController(AppDbContext db,WorkspaceAccess access) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List()=>Ok((await db.AutomationIdentities.AsNoTracking().ToArrayAsync()).Select(View));
    public sealed record CreateRequest(string Name,Guid[] TargetIds,WorkspacePermission Permissions,DateTime ExpiresAtUtc);
    [HttpPost]
    public async Task<IActionResult> Create(CreateRequest request) {
        if(!access.WorkspaceId.StartsWith("project:") || access.Permissions!=WorkspacePermission.All)return Forbid();
        var expires=request.ExpiresAtUtc.Kind==DateTimeKind.Unspecified?DateTime.SpecifyKind(request.ExpiresAtUtc,DateTimeKind.Utc):request.ExpiresAtUtc.ToUniversalTime();
        if(string.IsNullOrWhiteSpace(request.Name) || request.Name.Length>100 || request.TargetIds is not {Length:>0 and <=100} || (request.Permissions&~AutomationAccess.AllowedPermissions)!=0 || !request.Permissions.HasFlag(WorkspacePermission.View)
            || expires<=DateTime.UtcNow.AddMinutes(5) || expires>DateTime.UtcNow.AddDays(365))return BadRequest(new{message="Use a name, 1–100 targets, View/Query/Deploy permissions and an expiry between 5 minutes and 365 days."});
        var ids=request.TargetIds.Distinct().ToArray();if(await db.Targets.CountAsync(t=>ids.Contains(t.Id))!=ids.Length)return NotFound();
        var identity=new AutomationIdentity{OwnerUserId=access.UserId,Name=request.Name.Trim(),Permissions=request.Permissions,TargetIdsJson=JsonSerializer.Serialize(ids),ExpiresAtUtc=expires};
        var user=new AppUser{IdentityKey="automation:"+identity.Id,DisplayName="CI: "+identity.Name};identity.ServiceUserId=user.Id;
        var token=AutomationAccess.Issue(identity);db.Users.Add(user);db.AutomationIdentities.Add(identity);
        db.ProjectMemberships.Add(new(){ProjectId=Guid.Parse(access.WorkspaceId[8..]),UserId=user.Id,Permissions=request.Permissions});
        await db.SaveChangesAsync();return Ok(new{identity.Id,identity.ServiceUserId,identity.Revision,identity.ExpiresAtUtc,token});
    }
    public sealed record StateRequest(string Revision,bool Disabled);
    [HttpPut("{id:guid}/state")]
    public async Task<IActionResult> State(Guid id,StateRequest request) {
        if(access.Permissions!=WorkspacePermission.All)return Forbid();
        var identity=await db.AutomationIdentities.SingleOrDefaultAsync(i=>i.Id==id);if(identity is null)return NotFound();
        if(identity.Revision!=request.Revision)return Conflict(new{message="The service identity changed. Refresh it."});
        identity.Disabled=request.Disabled;identity.Revision=Guid.NewGuid().ToString("N");
        (await db.Users.SingleAsync(u=>u.Id==identity.ServiceUserId)).Disabled=request.Disabled;
        if(request.Disabled)await AutomationAccess.RevokeWorkAsync(db,identity.ServiceUserId);
        await db.SaveChangesAsync();return Ok(View(identity));
    }
    public sealed record RotateRequest(string Revision,DateTime ExpiresAtUtc);
    [HttpPost("{id:guid}/rotate")]
    public async Task<IActionResult> Rotate(Guid id,RotateRequest request) {
        if(access.Permissions!=WorkspacePermission.All)return Forbid();
        var identity=await db.AutomationIdentities.SingleOrDefaultAsync(i=>i.Id==id);if(identity is null)return NotFound();
        if(identity.Revision!=request.Revision)return Conflict(new{message="The service identity changed. Refresh it."});
        var expires=request.ExpiresAtUtc.Kind==DateTimeKind.Unspecified?DateTime.SpecifyKind(request.ExpiresAtUtc,DateTimeKind.Utc):request.ExpiresAtUtc.ToUniversalTime();
        if(expires<=DateTime.UtcNow.AddMinutes(5) || expires>DateTime.UtcNow.AddDays(365))return BadRequest();
        identity.OwnerUserId=access.UserId;identity.ExpiresAtUtc=expires;identity.Disabled=false;identity.Revision=Guid.NewGuid().ToString("N");
        (await db.Users.SingleAsync(u=>u.Id==identity.ServiceUserId)).Disabled=false;
        var token=AutomationAccess.Issue(identity);await db.SaveChangesAsync();return Ok(new{identity.Id,identity.Revision,identity.ExpiresAtUtc,token});
    }
    private static object View(AutomationIdentity i)=>new{i.Id,i.Name,i.ServiceUserId,i.OwnerUserId,i.Permissions,targetIds=AutomationAccess.Targets(i),i.ExpiresAtUtc,i.Disabled,i.Revision};
}
