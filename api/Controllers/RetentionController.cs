using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;

namespace SqlDeploy.Api.Controllers;

[ApiController,Route("api/retention")]
public sealed class RetentionController(AppDbContext db):ControllerBase
{
    private bool Allowed(RetentionRules rules)=>new[]{rules.SqlTextDays,rules.LogDays,rules.SnapshotDays,rules.ReleaseArtifactDays}.All(d=>d is null) || (db.Permissions&(WorkspacePermission.ManageMembers|WorkspacePermission.Deploy))==(WorkspacePermission.ManageMembers|WorkspacePermission.Deploy);
    [HttpGet]
    public async Task<IActionResult> Get(){var policy=await db.RetentionPolicies.AsNoTracking().SingleOrDefaultAsync();return Ok(new{policy?.Id,policy?.Revision,rules=policy is null?new RetentionRules():JsonSerializer.Deserialize<RetentionRules>(policy.RulesJson)});}
    public sealed record SaveRequest(RetentionRules Rules,string? Revision=null);
    [HttpPut]
    public async Task<IActionResult> Save(SaveRequest request)
    {
        try{RetentionService.Validate(request.Rules);}catch(ArgumentException ex){return BadRequest(new{message=ex.Message});}if(!Allowed(request.Rules))return Forbid();
        var policy=await db.RetentionPolicies.SingleOrDefaultAsync();if(policy is null){policy=new(){ActorUserId=db.ActorUserId!.Value};db.RetentionPolicies.Add(policy);}else if(policy.Revision!=request.Revision)return Conflict(new{message="Refresh the retention policy revision."});
        policy.RulesJson=JsonSerializer.Serialize(request.Rules);policy.Revision=ReleaseService.Hash(policy.RulesJson);await db.SaveChangesAsync();return Ok(new{policy.Id,policy.Revision});
    }
    public sealed record PreviewRequest(string Revision);
    [HttpPost("preview")]
    public async Task<IActionResult> Preview(PreviewRequest request,CancellationToken ct)
    {
        var policy=await db.RetentionPolicies.AsNoTracking().SingleOrDefaultAsync();if(policy is null)return NotFound();if(policy.Revision!=request.Revision)return Conflict(new{message="The retention policy changed."});var rules=JsonSerializer.Deserialize<RetentionRules>(policy.RulesJson)!;if(!Allowed(rules))return Forbid();
        var at=DateTime.UtcNow;RetentionCandidates candidates;try{candidates=await RetentionService.CandidatesAsync(db,rules,at,ct);}catch(RetentionReferenceLimitException ex){return UnprocessableEntity(new{message=ex.Message});}var json=RetentionService.Serialize(candidates);var review=new RetentionReview{ActorUserId=db.ActorUserId!.Value,PolicyId=policy.Id,PolicyRevision=policy.Revision,CandidatesJson=json,CandidateSha256=ReleaseService.Hash(json),CreatedAtUtc=at};db.RetentionReviews.Add(review);await db.SaveChangesAsync(ct);return Ok(new{review.Id,review.CandidateSha256,review.ExpiresAtUtc,counts=RetentionService.Counts(candidates),coverage="At most 500 entries per category. Active/recoverable runs, journal/evidence, referenced artifacts, idempotency keys, Git payloads and audit events are retained. Query history applies only to your account. Frozen releases retain separate SQL copies."});
    }
    public sealed record ApplyRequest(string CandidateSha256);
    [HttpPost("{id:guid}/apply")]
    public async Task<IActionResult> Apply(Guid id,ApplyRequest request,CancellationToken ct)
    {
        await using var transaction=await db.Database.BeginTransactionAsync(ct);var review=await db.RetentionReviews.SingleOrDefaultAsync(r=>r.Id==id,ct);if(review is null)return NotFound();if(review.CandidateSha256!=request.CandidateSha256)return Conflict();if(review.AppliedAtUtc.HasValue)return Ok(new{applied=true});
        var policy=await db.RetentionPolicies.SingleOrDefaultAsync(p=>p.Id==review.PolicyId,ct);if(policy is null || policy.Revision!=review.PolicyRevision || review.ExpiresAtUtc<=DateTime.UtcNow)return Conflict(new{message="The review expired or its policy changed. Preview again."});var rules=JsonSerializer.Deserialize<RetentionRules>(policy.RulesJson)!;if(!Allowed(rules))return Forbid();
        RetentionCandidates candidates;try{candidates=await RetentionService.CandidatesAsync(db,rules,review.CreatedAtUtc,ct);}catch(RetentionReferenceLimitException ex){return Conflict(new{message=ex.Message});}if(ReleaseService.Hash(RetentionService.Serialize(candidates))!=review.CandidateSha256 || ReleaseService.Hash(review.CandidatesJson)!=review.CandidateSha256)return Conflict(new{message="Retention candidates or their protected references changed. Preview again."});
        await db.DeploymentScripts.Where(s=>candidates.SqlScripts.Contains(s.Id)).ExecuteUpdateAsync(s=>s.SetProperty(x=>x.Sql,""),ct);await db.DeploymentLogs.Where(l=>candidates.Logs.Contains(l.Id)).ExecuteDeleteAsync(ct);await db.QueryHistory.Where(h=>candidates.QueryHistory.Contains(h.Id)).ExecuteDeleteAsync(ct);await db.SchemaSnapshots.Where(s=>candidates.Snapshots.Contains(s.Id)).ExecuteDeleteAsync(ct);await db.DeploymentPlans.Where(p=>candidates.Plans.Contains(p.Id)).ExecuteDeleteAsync(ct);await db.ReleaseBundles.Where(r=>candidates.Releases.Contains(r.Id)).ExecuteDeleteAsync(ct);
        review.AppliedAtUtc=DateTime.UtcNow;db.AuditEvents.Add(new(){Action="ApplyReviewedRetention",ResourceType="RetentionReview",ResourceId=review.Id.ToString()});await db.SaveChangesAsync(ct);await transaction.CommitAsync(ct);return Ok(new{applied=true,counts=RetentionService.Counts(candidates)});
    }
}
