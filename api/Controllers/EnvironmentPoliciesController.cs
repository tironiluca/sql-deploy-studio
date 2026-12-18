using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;

namespace SqlDeploy.Api.Controllers;

[ApiController,Route("api/environment-policies")]
public sealed class EnvironmentPoliciesController(AppDbContext db) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List()=>Ok((await db.EnvironmentPolicies.AsNoTracking().OrderBy(p=>p.Environment).ToListAsync())
        .Select(p=>new {p.Id,p.Environment,p.Revision,p.UpdatedAtUtc,rules=EnvironmentPolicies.Read(p)}));

    public sealed record SavePolicy(string Environment,PolicyRules Rules,string? Revision=null);
    [HttpPut]
    public async Task<IActionResult> Save(SavePolicy request)
    {
        if(!db.Permissions.HasFlag(WorkspacePermission.ManageMembers))return Forbid();
        if(db.ActiveWorkspace?.StartsWith("project:")!=true)return BadRequest(new {message="Environment policies belong to a shared project."});
        if(request.Environment is null || request.Environment.Length>100 || request.Rules is null)return BadRequest(new {message="Use an environment name of at most 100 characters and policy rules."});
        try{EnvironmentPolicies.Validate(request.Rules);}catch(InvalidOperationException ex){return BadRequest(new {message=ex.Message});}
        if (HttpContext?.User is { } principal && Authorization.BrowserSignIn.IsBrowser(principal)
            && (request.Rules.ApproverGroups is { Length: > 0 } || request.Rules.ActionGrants?.Any(g => g.GroupSid != null) == true))
            return BadRequest(new { message = "Windows group rules require shared Windows authentication." });
        var users=(request.Rules.ActionGrants ?? []).Where(g=>g.UserId.HasValue).Select(g=>g.UserId!.Value).Distinct().ToArray();
        if(await db.Users.CountAsync(u=>users.Contains(u.Id) && !u.Disabled)!=users.Length)return BadRequest(new {message="Environment grants must reference enabled accounts that have signed in."});
        var environment=EnvironmentPolicies.EnvironmentKey(request.Environment);
        var row=await db.EnvironmentPolicies.SingleOrDefaultAsync(p=>p.Environment==environment);
        if(row?.Revision!=request.Revision)return Conflict(new {message="The policy changed. Reload before saving."});
        if(row is null){row=new EnvironmentPolicy {Environment=environment};db.EnvironmentPolicies.Add(row);}
        row.ContentJson=JsonSerializer.Serialize(request.Rules);row.Revision=ReleaseService.Hash(row.ContentJson);row.UpdatedAtUtc=DateTime.UtcNow;
        db.AuditEvents.Add(new AuditEvent {ActorUserId=db.ActorUserId,Action="SetEnvironmentPolicy",ResourceType="EnvironmentPolicy",ResourceId=row.Id.ToString()});
        await db.SaveChangesAsync();return Ok(new {row.Id,row.Environment,row.Revision,row.UpdatedAtUtc,rules=request.Rules});
    }
}
