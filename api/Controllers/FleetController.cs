using System.Collections.Concurrent;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;

namespace SqlDeploy.Api.Controllers;

// Cross-connection views: which migrations each connection has, how far each
// has drifted from a baseline snapshot, and a sandbox check that a migration's
// Down script really undoes its Up script.
[ApiController]
[Route("api/fleet")]
public class FleetController : ControllerBase
{
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> VerifyGates = new();
    private static readonly string[] DefaultVerifyTags = ["SCRATCH", "SANDBOX", "VERIFY"];

    private readonly AppDbContext _db;
    private readonly MigrationParser _parser;
    private readonly MigrationStatusService _status;
    private readonly SchemaDriftService _drift;
    private readonly MigrationVerifyService _verify;
    private readonly CryptoService _crypto;
    private readonly IConfiguration _configuration;
    private readonly string _migrationsPath;

    public FleetController(AppDbContext db, MigrationParser parser, MigrationStatusService status, SchemaDriftService drift, MigrationVerifyService verify,
        CryptoService crypto, IConfiguration configuration, IWebHostEnvironment env)
    {
        _db = db; _parser = parser; _status = status; _drift = drift; _verify = verify; _crypto = crypto; _configuration = configuration;
        _migrationsPath = db.MigrationPath(env.ContentRootPath);
    }

    private string CurrentUser => User?.Identity?.Name ?? "api";

    // Which migrations every connection has applied. Read-only on the targets.
    [HttpPost("status")]
    public async Task<IActionResult> Status([FromBody] MigrationStatusRequest? request, CancellationToken ct)
    {
        var targets = await SelectTargetsAsync(request?.TargetIds, request?.Tags);
        if (targets.Count == 0) return BadRequest(new { message = "There are no matching connections." });
        return Ok(await _status.BuildAsync(targets, _parser.Load(_migrationsPath), ct));
    }

    [HttpGet("orphaned-history/{targetId:guid}")]
    public async Task<IActionResult> PreviewOrphanedHistory(Guid targetId,CancellationToken ct)
    {
        if((_db.Permissions & (WorkspacePermission.Deploy|WorkspacePermission.Query))!=(WorkspacePermission.Deploy|WorkspacePermission.Query))return Forbid();
        var target=await _db.Targets.AsNoTracking().SingleOrDefaultAsync(t=>t.Id==targetId,ct);
        if(target is null)return NotFound();
        var connection=await _db.EngineConnectionAsync(target,_crypto,"Read");
        try {
            var entries=await new OrphanedHistoryService(_configuration).PreviewAsync(connection,_parser.Load(_migrationsPath),ct,target.Engine);
            return Ok(new {targetId=target.Id,targetName=target.Name,entries});
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested) { throw; }
        catch(Exception ex) { return BadRequest(new {message=target.Engine == DatabaseEngines.SqlServer
            ? ErrorRedactor.Sanitize(ex.Message,[connection]) : "History unavailable or changed. Check the database, grants and outstanding migrations, then refresh Fleet."}); }
    }

    [HttpPost("orphaned-history/delete")]
    public async Task<IActionResult> DeleteOrphanedHistory([FromBody] OrphanedHistoryRequest request,CancellationToken ct)
    {
        if((_db.Permissions & (WorkspacePermission.Deploy|WorkspacePermission.Query))!=(WorkspacePermission.Deploy|WorkspacePermission.Query))return Forbid();
        try { OrphanedHistoryService.ValidateRequest(request); }
        catch(InvalidOperationException ex) { return BadRequest(new {message=ex.Message}); }
        var target=await _db.Targets.AsNoTracking().SingleOrDefaultAsync(t=>t.Id==request.TargetId,ct);
        if(target is null)return NotFound();
        if(await _db.Deployments.AnyAsync(d=>d.TargetIds.Contains(target.Id) && d.ReconciledAtUtc==null &&
            (d.Status==DeploymentStatuses.NeedsReconciliation || d.Status==DeploymentStatuses.PartiallyApplied || d.Status==DeploymentStatuses.RollbackFailed),ct))
            return Conflict(new {message="Reconcile this connection's unresolved deployment before deleting migration history."});
        var connection=await _db.EngineConnectionAsync(target,_crypto,"Write");
        // Persist the exact requested scope before any target history is changed.
        _db.AuditEvents.AddRange(request.Entries.Select(entry=>new AuditEvent {WorkspaceId=_db.ActiveWorkspace,ActorUserId=_db.ActorUserId,
            Action="RequestDeleteOrphanedMigrationHistory",ResourceType="TargetMigration",ResourceId=$"{target.Id}/{entry.Version}"}));
        await _db.SaveChangesAsync(ct);
        try {
            var deletedVersions=await new OrphanedHistoryService(_configuration).DeleteAsync(connection,()=>_parser.Load(_migrationsPath),request.Entries,ct,target.Engine);
            Serilog.Log.Information("Deleted orphaned migration history {Versions} on {Target} by {User}",deletedVersions,target.Name,CurrentUser);
            return Ok(new {targetId=target.Id,deletedVersions});
        }
        catch(OperationCanceledException) when(ct.IsCancellationRequested) { throw; }
        catch(Exception ex) { return BadRequest(new {message=target.Engine == DatabaseEngines.SqlServer
            ? ErrorRedactor.Sanitize(ex.Message,[connection]) : "History unavailable or changed. Check the database, grants and outstanding migrations, then refresh Fleet."}); }
    }

    // How far each connection has wandered from a stored snapshot. Read-only on the targets.
    [HttpPost("drift")]
    public async Task<IActionResult> Drift([FromBody] SchemaDriftRequest request, CancellationToken ct)
    {
        var snapshot = await _db.SchemaSnapshots.AsNoTracking().FirstOrDefaultAsync(s => s.Id == request.SnapshotId, ct);
        if (snapshot is null) return BadRequest(new { message = "Choose a baseline snapshot." });
        await EnvironmentVisibility.RequireSnapshotAsync(_db, snapshot);
        var targets = await SelectTargetsAsync(request.TargetIds, request.Tags);
        if (targets.Count == 0) return BadRequest(new { message = "There are no matching connections." });
        var overrides = new SchemaCompareService.ConstraintNameOverrides(
            (await _db.SchemaCompareNameOverrides.AsNoTracking().ToListAsync(ct)).Select(item => (item.ObjectKey, item.ConstraintName)));
        try { return Ok(await _drift.BuildAsync(snapshot, targets, request.ObjectTypes, request.Options, overrides, ct)); }
        catch (Exception ex) { return BadRequest(new { message = $"Drift report failed: {ex.Message}" }); }
    }

    // The tags that mark a connection as safe to verify on, so the page can offer only those.
    [HttpGet("verify-settings")]
    public IActionResult VerifySettings() => Ok(new { allowedTags = AllowedVerifyTags() });

    private string[] AllowedVerifyTags()
        => _configuration.GetSection("Verification:AllowedTags").Get<string[]>() is { Length: > 0 } configured ? configured : DefaultVerifyTags;

    // Applies the chosen migrations and then their Down scripts on a scratch
    // connection and reports whether the schema came back unchanged. Because this
    // really changes the target, it only runs against a connection tagged as disposable.
    [HttpPost("verify")]
    public async Task<IActionResult> Verify([FromBody] VerifyMigrationsRequest request)
    {
        var scratch = await _db.Targets.AsNoTracking().FirstOrDefaultAsync(t => t.Id == request.ScratchTargetId);
        if (scratch is null) return BadRequest(new { message = "Choose a scratch connection." });
        var allowed = AllowedVerifyTags();
        if (!scratch.Tags.Any(tag => allowed.Contains(tag, StringComparer.OrdinalIgnoreCase)))
            return BadRequest(new { message = $"Verification applies and rolls back migrations for real, so it only runs on a connection tagged {string.Join(" or ", allowed)}. Add one of those tags to \"{scratch.Name}\" if it is safe to modify." });
        if (request.Versions is not { Length: > 0 }) return BadRequest(new { message = "Choose at least one migration to verify." });

        await _db.RequireEnvironmentAsync(scratch, WorkspacePermission.Query | WorkspacePermission.Deploy);
        var gate = VerifyGates.GetOrAdd(scratch.Id, _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(0)) return Conflict(new { message = "A verification is already running on this connection." });
        try
        {
            Serilog.Log.Information("Migration verification of {Versions} on {Scratch} requested by {User}", request.Versions, scratch.Name, CurrentUser);
            var result = await _verify.VerifyAsync(await _db.EngineConnectionAsync(scratch, _crypto, "Write"), scratch.Name, _parser.Load(_migrationsPath), request.Versions, CurrentUser, scratch.Engine, HttpContext?.RequestAborted ?? default);
            return Ok(result);
        }
        finally { gate.Release(); }
    }

    // Explicit ids win; otherwise any connection carrying one of the tags (the
    // same case-insensitive match the Deploy page's tag filter uses); otherwise all.
    private async Task<List<Target>> SelectTargetsAsync(Guid[]? ids, string[]? tags)
    {
        var all = await _db.Targets.AsNoTracking().OrderBy(t => t.Name).ToListAsync();
        if (ids is { Length: > 0 } && ids.Distinct().Any(id => all.All(t => t.Id != id))) throw new UnauthorizedAccessException("One or more connections are unavailable.");
        var wanted = (tags ?? []).Where(t => !string.IsNullOrWhiteSpace(t)).Select(t => t.Trim()).ToArray();
        var selected = ids is { Length: > 0 } ? all.Where(t => ids.Contains(t.Id)).ToList()
          : wanted.Length > 0 ? all.Where(t => t.Tags.Any(tag => wanted.Contains(tag, StringComparer.OrdinalIgnoreCase))).ToList() : all;
        foreach (var target in selected) target.EncryptedConnectionString = _crypto.Encrypt(await _db.EngineConnectionAsync(target, _crypto));
        return selected;
    }
}
