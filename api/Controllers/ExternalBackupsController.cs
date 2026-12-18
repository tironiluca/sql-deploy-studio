using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;

namespace SqlDeploy.Api.Controllers;

[ApiController,Route("api/external-backups")]
public sealed class ExternalBackupsController(AppDbContext db):ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List(Guid targetId,CancellationToken ct)
    {
        var target=await db.Targets.AsNoTracking().SingleOrDefaultAsync(t=>t.Id==targetId,ct);if(target is null)return NotFound();await db.RequireEnvironmentAsync(target,WorkspacePermission.Query|WorkspacePermission.Deploy,ct);var result=new List<ExternalBackupEvidence>();foreach(var evidence in await db.ExternalBackupEvidence.AsNoTracking().Where(e=>e.TargetId==targetId).OrderByDescending(e=>e.RecordedAtUtc).Take(101).ToArrayAsync(ct))if(await EnvironmentVisibility.EnvironmentAsync(db,evidence.Environment,WorkspacePermission.Query,ct) && await EnvironmentVisibility.EnvironmentAsync(db,evidence.Environment,WorkspacePermission.Deploy,ct))result.Add(evidence);return Ok(new{items=result.Take(100).Select(e=>new{e.Id,e.TargetId,e.Environment,e.ActorUserId,e.Kind,e.Outcome,e.JobId,e.ArtifactSha256,completedAtUtc=DateTime.SpecifyKind(e.CompletedAtUtc,DateTimeKind.Utc),recordedAtUtc=DateTime.SpecifyKind(e.RecordedAtUtc,DateTimeKind.Utc)}),truncated=result.Count>100,verification="Operator-reported external job evidence; no external backup or restore was executed or independently verified by this application."});
    }
    public sealed record RecordRequest(Guid TargetId,string Kind,string Outcome,string JobId,string ArtifactSha256,DateTime CompletedAtUtc);
    [HttpPost]
    public async Task<IActionResult> Record(RecordRequest request,CancellationToken ct)
    {
        if(request.Kind is not("Backup" or "Restore") || request.Outcome is not("Succeeded" or "Failed") || string.IsNullOrWhiteSpace(request.JobId) || request.JobId.Length>200 || request.ArtifactSha256 is not{Length:64} || !request.ArtifactSha256.All(Uri.IsHexDigit) || request.CompletedAtUtc<DateTime.UtcNow.AddYears(-100) || request.CompletedAtUtc>DateTime.UtcNow.AddMinutes(5))return BadRequest(new{message="Supply a backup/restore outcome, bounded job ID, SHA-256 receipt and completed timestamp."});
        var target=await db.Targets.AsNoTracking().SingleOrDefaultAsync(t=>t.Id==request.TargetId,ct);if(target is null)return NotFound();await db.RequireEnvironmentAsync(target,WorkspacePermission.Query|WorkspacePermission.Deploy,ct);var evidence=new ExternalBackupEvidence{TargetId=target.Id,Environment=target.Environment,ActorUserId=db.ActorUserId!.Value,Kind=request.Kind,Outcome=request.Outcome,JobId=request.JobId.Trim(),ArtifactSha256=request.ArtifactSha256.ToLowerInvariant(),CompletedAtUtc=request.CompletedAtUtc.ToUniversalTime()};db.ExternalBackupEvidence.Add(evidence);await db.SaveChangesAsync(ct);return Ok(new{evidence.Id});
    }
}
