using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;

namespace SqlDeploy.Api.Controllers;

[ApiController, Route("api/impact")]
public sealed class ImpactController(AppDbContext db, CryptoService crypto, ImpactCapture capture) : ControllerBase
{
    public sealed record CaptureRequest(Guid TargetId, string[] RootKeys, int Depth = 2, string Direction = "Both", bool IncludeBlocking = false, Guid? ProfileId = null);

    [HttpPost]
    public async Task<IActionResult> Capture(CaptureRequest request, CancellationToken ct)
    {
        try { ImpactGraphs.Build(new([], [], "", "", []), request.RootKeys, request.Depth, request.Direction); }
        catch (ArgumentException ex) { return BadRequest(new { message = ex.Message }); }
        var target = await db.Targets.SingleOrDefaultAsync(t => t.Id == request.TargetId, ct);
        if (target is null) return NotFound();
        await db.RequireEnvironmentAsync(target, WorkspacePermission.Query, ct);
        var connection = await db.EngineConnectionAsync(target, crypto, profileId: request.ProfileId, ct: ct);
        ImpactCaptureResult result;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct); timeout.CancelAfter(TimeSpan.FromSeconds(90));
        try { result = await capture.ReadAsync(connection, request.IncludeBlocking, timeout.Token, target.Engine); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return StatusCode(504, new { message = "Impact capture exceeded its time limit." }); }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { return UnprocessableEntity(new { message = "Impact metadata is unavailable. Check credential and database metadata permissions." }); }
        var steps = await db.DeploymentSteps.AsNoTracking().Where(s => s.TargetId == target.Id && db.Deployments.Any(d => d.Id == s.DeploymentId))
            .OrderByDescending(s => s.StartedAtUtc).Take(101).ToArrayAsync(ct);
        var durations = new List<ImpactDuration>();
        foreach (var step in steps.Take(100))
        {
            if (string.IsNullOrEmpty(step.DatabaseServer) || string.IsNullOrEmpty(step.DatabaseName) || SandboxAccess.Key(step.DatabaseServer, step.DatabaseName) != SandboxAccess.Key(result.Identity.Server, result.Identity.Database)) continue;
            var deployment = await db.Deployments.AsNoTracking().SingleAsync(d => d.Id == step.DeploymentId, ct);
            var plan = await EnvironmentVisibility.DeploymentPlanAsync(db, deployment);
            var originalEnvironment = plan?.Targets.SingleOrDefault(t => t.TargetId == target.Id)?.Environment;
            if (!await EnvironmentVisibility.EnvironmentAsync(db, originalEnvironment, WorkspacePermission.Query, ct)) continue;
            durations.Add(new(step.DeploymentId, step.AttemptId, step.Version, step.Direction, step.State, step.StartedAtUtc, step.FinishedAtUtc, step.FinishedAtUtc.HasValue ? Math.Max(0, (step.FinishedAtUtc.Value - step.StartedAtUtc).TotalMilliseconds) : null));
        }
        var document = new ImpactDocument(ImpactGraphs.Build(result.Catalog, request.RootKeys, request.Depth, request.Direction), result.Catalog.SizeStatus, result.Catalog.BlockingStatus, result.Catalog.Blocking, durations.ToArray(), steps.Length > 100, ImpactGraphs.Coverage + (target.Engine == DatabaseEngines.SqlServer ? "" : " Native edges cover visible foreign keys and view references. Routine bodies and custom types are outside dependency tracing."));
        var content = JsonSerializer.Serialize(document);
        var report = new ImpactReport { ActorUserId = db.ActorUserId!.Value, TargetId = target.Id, TargetRevision = target.Revision, Environment = target.Environment, DatabaseKey = SandboxAccess.Key(result.Identity.Server, result.Identity.Database), EncryptedContent = crypto.Encrypt(content), Sha256 = ReleaseService.Hash(content) };
        db.ImpactReports.Add(report); await db.SaveChangesAsync(ct);
        return Ok(View(report, document));
    }
    [HttpGet]
    public async Task<IActionResult> List(Guid targetId, CancellationToken ct)
    {
        var target = await db.Targets.AsNoTracking().SingleOrDefaultAsync(t => t.Id == targetId, ct); if (target is null) return NotFound();
        await db.RequireEnvironmentAsync(target, WorkspacePermission.Query, ct);
        var reports = await db.ImpactReports.AsNoTracking().Where(r => r.TargetId == targetId).OrderByDescending(r => r.CreatedAtUtc).Take(101).ToArrayAsync(ct);
        var visible = new List<object>(); foreach (var report in reports.Take(100)) if (await EnvironmentVisibility.EnvironmentAsync(db, report.Environment, WorkspacePermission.Query)) visible.Add(new { report.Id, report.TargetId, report.TargetRevision, report.Sha256, createdAtUtc = Utc(report.CreatedAtUtc) });
        return Ok(new { items = visible, truncated = reports.Length > 100 });
    }
    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct)
    {
        var report = await db.ImpactReports.AsNoTracking().SingleOrDefaultAsync(r => r.Id == id, ct); if (report is null) return NotFound();
        var target = await db.Targets.AsNoTracking().SingleOrDefaultAsync(t => t.Id == report.TargetId, ct); if (target is null) return NotFound();
        await db.RequireEnvironmentAsync(target, WorkspacePermission.Query, ct);
        if (!await EnvironmentVisibility.EnvironmentAsync(db, report.Environment, WorkspacePermission.Query)) return Forbid();
        var content = crypto.Decrypt(report.EncryptedContent); if (ReleaseService.Hash(content) != report.Sha256) return Conflict(new { message = "The stored impact report failed its integrity check." });
        return Ok(View(report, JsonSerializer.Deserialize<ImpactDocument>(content)!));
    }
    private static DateTime Utc(DateTime time) => DateTime.SpecifyKind(time, DateTimeKind.Utc);
    private static object View(ImpactReport report, ImpactDocument document) => new { report.Id, report.TargetId, report.TargetRevision, report.Sha256, createdAtUtc = Utc(report.CreatedAtUtc), document };
}
