using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;

namespace SqlDeploy.Api.Controllers;

[ApiController,Route("api/deployments/{id:guid}")]
public sealed class RunEvidenceController(AppDbContext db) : ControllerBase
{
    [HttpGet("status")]
    public async Task<IActionResult> Status(Guid id) {
        var deployment=await db.Deployments.AsNoTracking().SingleOrDefaultAsync(d=>d.Id==id);if(deployment is null)return NotFound();
        return Ok(new{deployment.Id,deployment.Status,deployment.Mode,deployment.ReleaseId,deployment.ReleaseSha256,deployment.PlanId,deployment.PlanSha256,
            terminal=deployment.Status is "Succeeded" or "Failed" or "RolledBack" or "Rejected" or "Cancelled" or "PartiallyApplied" or "NeedsReconciliation" or "RollbackFailed",
            approvalRequired=deployment.Status=="PendingApproval",statusUrl=$"/api/deployments/{id}/status",evidenceUrl=$"/api/deployments/{id}/evidence"});
    }
    [HttpGet("evidence")]
    public async Task<IActionResult> Evidence(Guid id) {
        var deployment=await db.Deployments.AsNoTracking().SingleOrDefaultAsync(d=>d.Id==id);if(deployment is null)return NotFound();
        var plan=deployment.PlanId is {} planId?await DeploymentPlanner.GetAsync(db,planId):null;
        var planDocument=plan is null?null:DeploymentPlanner.ValidateBinding(plan,deployment);
        var visible=await EnvironmentVisibility.TargetsAsync(db,deployment.TargetIds,WorkspacePermission.Query,planDocument);
        if(visible.Count!=deployment.TargetIds.Distinct().Count())return Forbid();
        var release=deployment.ReleaseId is {} releaseId?await ReleaseService.GetAsync(db,releaseId):null;
        var checks=await db.ValidationEvidence.AsNoTracking().Where(e=>e.DeploymentId==id).OrderBy(e=>e.Id).Take(1001).ToArrayAsync();
        var approvals=await db.DeploymentApprovals.AsNoTracking().Where(a=>a.DeploymentId==id).OrderBy(a=>a.ApprovedAtUtc).Take(201).ToArrayAsync();
        var attempts=await db.DeploymentAttempts.AsNoTracking().Where(a=>a.DeploymentId==id).OrderBy(a=>a.StartedAtUtc).Take(101).ToArrayAsync();
        var steps=await db.DeploymentSteps.AsNoTracking().Where(s=>s.DeploymentId==id).OrderBy(s=>s.Id).Take(5001).ToArrayAsync();
        var reviews=await db.ReleaseReviewEntries.AsNoTracking().Where(e=>e.DeploymentId==id).OrderBy(e=>e.Id).Take(1001).ToArrayAsync();
        var evidence=new{formatVersion=1,exportedAtUtc=DateTime.UtcNow,
            deployment=new{deployment.Id,deployment.Mode,deployment.Status,deployment.ActorUserId,deployment.RequestedBy,deployment.ReleaseId,deployment.ReleaseSha256,deployment.PlanId,deployment.PlanSha256,deployment.CreatedAt,deployment.ApprovedAt,deployment.CancelledAt,deployment.ReconciledAtUtc},
            release=release is null?null:new{release.Id,release.Sha256,document=ReleaseService.Read(release,deployment.ReleaseSha256)},
            plan=plan is null?null:new{plan.Id,plan.Sha256,document=planDocument},checks=checks.Take(1000),approvals=approvals.Take(200),attempts=attempts.Take(100),
            steps=steps.Take(5000).Select(s=>new{s.Id,s.TargetId,s.AttemptId,s.Version,s.Direction,s.State,s.MigrationHash,s.ScriptHash,s.StartedAtUtc,s.FinishedAtUtc}),
            reviewRecords=reviews.Take(1000).Select(ReleaseReviewsController.View),
            truncated=new{checks=checks.Length>1000,approvals=approvals.Length>200,attempts=attempts.Length>100,steps=steps.Length>5000,reviews=reviews.Length>1000}};
        var options=new JsonSerializerOptions(JsonSerializerDefaults.Web);options.Converters.Add(new JsonStringEnumConverter());
        return File(JsonSerializer.SerializeToUtf8Bytes(evidence,options),"application/json",$"deployment-{id}-evidence.json");
    }
}
