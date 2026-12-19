using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;

namespace SqlDeploy.Api.Controllers;

[ApiController]
[Route("api/schema-snapshots")]
public class SchemaSnapshotsController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly CryptoService _crypto;

    public SchemaSnapshotsController(AppDbContext db, CryptoService crypto)
    {
        _db = db; _crypto = crypto;
    }

    // Every endpoint requires an authenticated Windows identity (see the
    // FallbackPolicy in Program.cs), so User.Identity.Name is always
    // populated here; the fallback is just defensive.
    private string CurrentUser => User?.Identity?.Name ?? "api";

    [HttpGet]
    public async Task<IActionResult> List()
    {
        var items = await _db.SchemaSnapshots.OrderByDescending(s => s.CreatedAt).ToListAsync();
        return Ok(items.Select(ToSummary));
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id)
    {
        var snapshot = await _db.SchemaSnapshots.FindAsync(id);
        if (snapshot is null) return NotFound();
        await EnvironmentVisibility.RequireSnapshotAsync(_db,snapshot);
        var objects = JsonSerializer.Deserialize<List<SchemaSnapshotObject>>(snapshot.Content) ?? [];
        var summaries = objects.OrderBy(o => o.Key, StringComparer.OrdinalIgnoreCase)
            .Select(o => new SchemaSnapshotObjectSummary(o.Key, o.Schema, o.Name, o.Type)).ToArray();
        return Ok(new SchemaSnapshotDetailView(snapshot.Id, snapshot.SourceTargetName, snapshot.Environment, snapshot.Description, snapshot.ObjectTypes, snapshot.CapturedBy, snapshot.CreatedAt, summaries, snapshot.Engine));
    }

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateSchemaSnapshotDto dto)
    {
        var target = await _db.Targets.FindAsync(dto.TargetId);
        if (target is null) return BadRequest(new { message = "Choose an available connection." });
        if (string.IsNullOrWhiteSpace(dto.Environment)) return BadRequest(new { message = "Environment is required." });
        try
        {
            var types = NativeSchema.Types(target.Engine, dto.ObjectTypes);
            var ct = HttpContext?.RequestAborted ?? default;
            var connection = await _db.EngineConnectionAsync(target, _crypto, ct: ct);
            var objects = await NativeSchema.CaptureAsync(target.Engine, connection, types, ct);
            var snapshot = new SchemaSnapshot
            {
                Engine = target.Engine,
                SourceTargetId = target.Id,
                SourceTargetName = target.Name,
                SourceEnvironment=EnvironmentPolicies.EnvironmentKey(target.Environment),
                Environment = dto.Environment.Trim(),
                Description = string.IsNullOrWhiteSpace(dto.Description) ? null : dto.Description.Trim(),
                ObjectTypes = types,
                Content = JsonSerializer.Serialize(objects.Values),
                ObjectCount = objects.Count,
                CapturedBy = CurrentUser
            };
            _db.SchemaSnapshots.Add(snapshot);
            await _db.SaveChangesAsync();
            return Ok(ToSummary(snapshot));
        }
        catch (OperationCanceledException) { throw; }
        catch (UnauthorizedAccessException) { throw; }
        catch (Exception exception) { return BadRequest(new { message = $"Could not capture schema snapshot: {exception.Message}" }); }
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id)
    {
        var snapshot = await _db.SchemaSnapshots.FindAsync(id);
        if (snapshot is null) return NotFound();
        await EnvironmentVisibility.RequireSnapshotAsync(_db,snapshot,WorkspacePermission.Deploy);
        if(await _db.DriftPolicies.AnyAsync(p=>p.BaselineSnapshotId==id) || await _db.DriftObservations.AnyAsync(o=>o.BaselineSnapshotId==id))return Conflict(new{message="This snapshot is retained by drift policies or evidence."});
        _db.SchemaSnapshots.Remove(snapshot);
        await _db.SaveChangesAsync();
        return NoContent();
    }

    private static SchemaSnapshotSummaryView ToSummary(SchemaSnapshot s) =>
        new(s.Id, s.SourceTargetName, s.Environment, s.Description, s.ObjectTypes, s.ObjectCount, s.CapturedBy, s.CreatedAt, s.Engine);
}
