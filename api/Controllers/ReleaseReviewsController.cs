using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;

namespace SqlDeploy.Api.Controllers;

[ApiController,Route("api/deployments/{deploymentId:guid}/reviews")]
public sealed class ReleaseReviewsController(AppDbContext db,IAuthorizationService authorization) : ControllerBase
{
    private const WorkspacePermission Readers=WorkspacePermission.Query|WorkspacePermission.Deploy|WorkspacePermission.Approve;
    private async Task<bool> Visible(Deployment deployment,WorkspacePermission permission) {
        var plan=await EnvironmentVisibility.DeploymentPlanAsync(db,deployment);
        var visible=await EnvironmentVisibility.TargetsAsync(db,deployment.TargetIds,permission,plan);
        return (db.Permissions&permission)!=0 && visible.Count==deployment.TargetIds.Distinct().Count() && (visible.Count>0 || await EnvironmentVisibility.EnvironmentAsync(db,null,permission));
    }
    [HttpGet]
    public async Task<IActionResult> List(Guid deploymentId,[FromQuery]long? before=null) {
        if(before<=0)return BadRequest();
        var deployment=await db.Deployments.AsNoTracking().SingleOrDefaultAsync(d=>d.Id==deploymentId);if(deployment is null)return NotFound();if(!await Visible(deployment,Readers))return Forbid();
        var entries=await db.ReleaseReviewEntries.AsNoTracking().Where(e=>e.DeploymentId==deploymentId && (!before.HasValue || e.Id<before.Value)).OrderByDescending(e=>e.Id).Take(101).ToArrayAsync();
        return Ok(new{deployment.ReleaseSha256,deployment.PlanSha256,items=entries.Take(100).Select(View),nextBefore=entries.Length>100?entries[99].Id:(long?)null});
    }
    [HttpPost]
    public async Task<IActionResult> Add(Guid deploymentId,AddReleaseReview request) {
        var deployment=await db.Deployments.AsNoTracking().SingleOrDefaultAsync(d=>d.Id==deploymentId);if(deployment is null)return NotFound();
        if(request.ClientMutationId==Guid.Empty || request.Kind is not("Comment" or "Decision" or "Ticket" or "ReleaseNotes") || string.IsNullOrWhiteSpace(request.Body) || request.Body.Length>8000 || request.Body.Contains('\0'))return BadRequest(new{message="Use a submission ID, supported review entry kind and 1–8000 characters of plain text."});
        var permission=request.Kind is "Ticket" or "ReleaseNotes"?WorkspacePermission.Deploy:request.Kind=="Decision"?WorkspacePermission.Approve:Readers;
        if(!await Visible(deployment,permission))return Forbid();
        if(request.Kind=="Decision" && !(await authorization.AuthorizeAsync(User,"CanApprove")).Succeeded)return Forbid();
        if(request.Kind=="Decision"?request.Decision is not("Ready" or "ChangesRequested" or "Abstain"):request.Decision is not null)return BadRequest(new{message="Advisory decisions are Ready, ChangesRequested or Abstain."});
        if(request.Kind=="Ticket") {
            if(!Uri.TryCreate(request.TicketUrl,UriKind.Absolute,out var uri) || uri.Scheme!="https" || uri.UserInfo.Length!=0 || request.TicketUrl!.Length>2000 || request.TicketUrl.Any(char.IsControl))return BadRequest(new{message="Ticket links must be HTTPS URLs without embedded credentials."});
        }else if(request.TicketUrl is not null)return BadRequest(new{message="Use a Ticket entry for ticket links."});
        if(deployment.ReleaseSha256!=request.ReleaseSha256 || deployment.PlanSha256!=request.PlanSha256)return Conflict(new{message="The release or plan differs from the reviewed revision. Refresh the record."});
        var normalized=request with{Body=request.Body.Trim()};var hash=ReleaseService.Hash(JsonSerializer.Serialize(normalized));
        var existing=await db.ReleaseReviewEntries.AsNoTracking().SingleOrDefaultAsync(e=>e.DeploymentId==deploymentId && e.AuthorUserId==db.ActorUserId && e.ClientMutationId==request.ClientMutationId);
        if(existing is not null)return existing.RequestSha256==hash?Ok(View(existing)):Conflict(new{message="This submission ID already contains different review text."});
        var entry=new ReleaseReviewEntry{DeploymentId=deploymentId,ReleaseId=deployment.ReleaseId,ReleaseSha256=deployment.ReleaseSha256,PlanId=deployment.PlanId,PlanSha256=deployment.PlanSha256,AuthorUserId=db.ActorUserId!.Value,AuthorName=User.Identity?.Name ?? "Unknown",ClientMutationId=request.ClientMutationId,RequestSha256=hash,Kind=request.Kind,Body=normalized.Body,Decision=request.Decision,TicketUrl=request.TicketUrl};
        db.ReleaseReviewEntries.Add(entry);
        db.AuditEvents.Add(new AuditEvent{ActorUserId=db.ActorUserId,Action="AddReleaseReview:"+entry.Kind,ResourceType="Deployment",ResourceId=deploymentId+"/"+request.ClientMutationId});
        try{await db.SaveChangesAsync();}
        catch(DbUpdateException ex) when(ex.InnerException is Microsoft.Data.Sqlite.SqliteException{SqliteErrorCode:19}) {
            db.ChangeTracker.Clear();existing=await db.ReleaseReviewEntries.AsNoTracking().SingleOrDefaultAsync(e=>e.DeploymentId==deploymentId && e.AuthorUserId==db.ActorUserId && e.ClientMutationId==request.ClientMutationId);
            if(existing is null)throw;return existing.RequestSha256==hash?Ok(View(existing)):Conflict(new{message="This submission ID already contains different review text."});
        }
        return Ok(View(entry));
    }
    internal static object View(ReleaseReviewEntry entry)=>new{entry.Id,entry.DeploymentId,entry.ReleaseId,entry.ReleaseSha256,entry.PlanId,entry.PlanSha256,entry.AuthorUserId,entry.AuthorName,entry.Kind,entry.Body,entry.Decision,entry.TicketUrl,createdAtUtc=DateTime.SpecifyKind(entry.CreatedAtUtc,DateTimeKind.Utc)};
}
