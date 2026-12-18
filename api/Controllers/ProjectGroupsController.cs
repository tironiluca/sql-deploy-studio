using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;

namespace SqlDeploy.Api.Controllers;

[ApiController,Route("api/project-groups")]
public sealed class ProjectGroupsController(AppDbContext db,IWindowsGroupDirectory directory) : ControllerBase
{
    private Guid? ProjectId=>db.ActiveWorkspace?.StartsWith("project:")==true && Guid.TryParse(db.ActiveWorkspace[8..],out var id)?id:null;
    private bool CanManage=>ProjectId.HasValue && db.Permissions.HasFlag(WorkspacePermission.ManageMembers);
    [HttpGet]
    public async Task<IActionResult> List()=>!CanManage?Forbid():Ok(await db.ProjectGroupGrants.AsNoTracking().Where(g=>g.ProjectId==ProjectId).OrderBy(g=>g.GroupName).ToListAsync());
    public sealed record GroupRequest(string Group,string Role,string? Revision=null);
    [HttpPut]
    public async Task<IActionResult> Save(GroupRequest request)
    {
        if(!CanManage)return Forbid();
        if(string.IsNullOrWhiteSpace(request.Group) || request.Group.Length>256 || !ProjectAuthorization.Roles.TryGetValue(request.Role,out var permissions))return BadRequest(new {message="Choose a Windows security group and a supported project role."});
        string sid;try{sid=await directory.ResolveGroupSidAsync(request.Group.Trim(),HttpContext?.RequestAborted ?? default);}catch(InvalidOperationException ex){return BadRequest(new {message=ex.Message});}
        if(!WindowsGroupDirectory.IsSid(sid))return BadRequest(new {message="The directory did not return a security-group SID."});
        var row=await db.ProjectGroupGrants.SingleOrDefaultAsync(g=>g.ProjectId==ProjectId && g.GroupSid==sid);
        if(row?.Revision!=request.Revision)return Conflict(new {message="The group mapping changed. Reload before saving."});
        if(row is null) {
            if(await db.ProjectGroupGrants.CountAsync(g=>g.ProjectId==ProjectId)>=50)return BadRequest(new {message="Use at most 50 group mappings per project."});
            row=new(){ProjectId=ProjectId!.Value,GroupSid=sid};db.ProjectGroupGrants.Add(row);
        }
        if(!WindowsGroupDirectory.IsSid(request.Group) || row.GroupName.Length==0)row.GroupName=request.Group.Trim();row.Permissions=permissions;row.Revision=Guid.NewGuid().ToString("N");
        db.AuditEvents.Add(new AuditEvent {ActorUserId=db.ActorUserId,Action="MapProjectWindowsGroup",ResourceType="ProjectGroup",ResourceId=ProjectId+":"+sid});
        await db.SaveChangesAsync();return Ok(row);
    }
    [HttpDelete("{sid}")]
    public async Task<IActionResult> Delete(string sid,[FromQuery]string revision)
    {
        if(!CanManage)return Forbid();var row=await db.ProjectGroupGrants.SingleOrDefaultAsync(g=>g.ProjectId==ProjectId && g.GroupSid==sid);if(row is null)return NotFound();
        if(row.Revision!=revision)return Conflict(new {message="The group mapping changed. Reload before removing it."});
        db.ProjectGroupGrants.Remove(row);db.AuditEvents.Add(new AuditEvent {ActorUserId=db.ActorUserId,Action="RemoveProjectWindowsGroup",ResourceType="ProjectGroup",ResourceId=ProjectId+":"+sid});await db.SaveChangesAsync();return NoContent();
    }
}
