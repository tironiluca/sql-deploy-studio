using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;

namespace SqlDeploy.Api.Controllers;

[ApiController]
[Route("api/schema-compare")]
public class SchemaCompareController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly CryptoService _crypto;

    public SchemaCompareController(AppDbContext db, CryptoService crypto)
    {
        _db = db; _crypto = crypto;
    }

    [HttpPost]
    public async Task<IActionResult> Compare([FromBody] SchemaCompareRequest request)
    {
        if (!DifferentEndpoints(request.Source, request.Destination)) return BadRequest(new { message = "Choose two different available connections or snapshots." });
        try
        {
            var source = await ResolveAsync(request.Source, request.ObjectTypes);
            var destination = await ResolveAsync(request.Destination, request.ObjectTypes);
            if (source is null || destination is null) return BadRequest(new { message = "Choose two different available connections or snapshots." });
            if (source.Value.Engine != destination.Value.Engine) return BadRequest(new { message = NativeSchema.DifferentEngines });
            var objects = SchemaCompareService.Compare(source.Value.Objects, destination.Value.Objects, request.Options, await LoadNameOverridesAsync());
            return Ok(new SchemaCompareView(source.Value.Label, destination.Value.Label, objects.ToArray()));
        }
        catch (OperationCanceledException) { throw; }
        catch (UnauthorizedAccessException) { throw; }
        catch (Exception exception) { return BadRequest(new { message = $"Schema compare failed: {exception.Message}" }); }
    }

    [HttpPost("script")]
    public async Task<IActionResult> BuildScript([FromBody] BuildSchemaUpdateScriptRequest request)
    {
        if (!DifferentEndpoints(request.Source, request.Destination)) return BadRequest(new { message = "Choose two different available connections or snapshots." });
        try
        {
            var source = await ResolveAsync(request.Source, request.ObjectTypes);
            var destination = await ResolveAsync(request.Destination, request.ObjectTypes);
            if (source is null || destination is null) return BadRequest(new { message = "Choose two different available connections or snapshots." });
            if (source.Value.Engine != destination.Value.Engine) return BadRequest(new { message = NativeSchema.DifferentEngines });
            var built = SchemaCompareService.BuildUpdateScriptWithIssues(source.Value.Objects, destination.Value.Objects, request.ObjectKeys, request.IncludeDrops, request.Options, await LoadNameOverridesAsync());
            return Ok(new SchemaUpdateScriptView(built.Script, request.ObjectKeys?.Length ?? 0, built.Issues.ToArray()));
        }
        catch (OperationCanceledException) { throw; }
        catch (UnauthorizedAccessException) { throw; }
        catch (Exception exception) { return BadRequest(new { message = $"Could not build update script: {exception.Message}" }); }
    }

    // Drafts migration-file text (Up and Down) from the same compare. Nothing is
    // saved or run here: the page shows the draft for editing, then saves it
    // through POST /api/migrations.
    [HttpPost("migration")]
    public async Task<IActionResult> BuildMigration([FromBody] BuildSchemaMigrationRequest request)
    {
        if (!DifferentEndpoints(request.Source, request.Destination)) return BadRequest(new { message = "Choose two different available connections or snapshots." });
        try
        {
            var source = await ResolveAsync(request.Source, request.ObjectTypes);
            var destination = await ResolveAsync(request.Destination, request.ObjectTypes);
            if (source is null || destination is null) return BadRequest(new { message = "Choose two different available connections or snapshots." });
            if (source.Value.Engine != destination.Value.Engine) return BadRequest(new { message = NativeSchema.DifferentEngines });
            return Ok(SchemaMigrationDraftBuilder.Build(source.Value.Objects, destination.Value.Objects, request.ObjectKeys, request.IncludeDrops, request.Options,
                await LoadNameOverridesAsync(), source.Value.Label, destination.Value.Label, CurrentUser, DateTime.UtcNow, request.Version, request.Name));
        }
        catch (ArgumentException exception) { return BadRequest(new { message = exception.Message }); }
        catch (OperationCanceledException) { throw; }
        catch (UnauthorizedAccessException) { throw; }
        catch (Exception exception) { return BadRequest(new { message = $"Could not build migration: {exception.Message}" }); }
    }

    // Constraint names to treat as insignificant. They are shared by all users
    // and apply to any pair of connections/snapshots, because an auto-generated
    // name belongs to one database's table rather than to a particular compare.
    [HttpGet("name-overrides")]
    public async Task<IActionResult> ListNameOverrides()
    {
        var items = await _db.SchemaCompareNameOverrides.AsNoTracking().ToListAsync();
        return Ok(items.OrderBy(item => item.ObjectKey, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.ConstraintName, StringComparer.OrdinalIgnoreCase).Select(ToView));
    }

    // Idempotent: names that are already overridden for the table are left as
    // they are, and the response lists every requested name's override.
    [HttpPost("name-overrides")]
    public async Task<IActionResult> CreateNameOverrides([FromBody] CreateSchemaCompareNameOverridesDto dto)
    {
        var objectKey = dto.ObjectKey?.Trim() ?? string.Empty;
        var keyParts = objectKey.Split('|', 3);
        if (keyParts.Length != 3 || keyParts[0] != "Table" || keyParts[2].Length == 0) return BadRequest(new { message = "Constraint names can only be ignored on a table." });
        var names = (dto.ConstraintNames ?? []).Select(name => name?.Trim() ?? string.Empty).Where(name => name.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (names.Length == 0 || names.Length > 100) return BadRequest(new { message = "Provide between 1 and 100 constraint names." });
        if (names.Any(name => name.Length > 128)) return BadRequest(new { message = "Constraint names are at most 128 characters." });

        var existing = (await _db.SchemaCompareNameOverrides.Where(item => item.ObjectKey == objectKey).ToListAsync())
            .ToDictionary(item => item.ConstraintName, StringComparer.OrdinalIgnoreCase);
        foreach (var name in names.Where(name => !existing.ContainsKey(name)))
        {
            var created = new SchemaCompareNameOverride { ObjectKey = objectKey, ConstraintName = name, CreatedBy = CurrentUser };
            _db.SchemaCompareNameOverrides.Add(created);
            existing[name] = created;
        }
        await _db.SaveChangesAsync();
        return Ok(names.Select(name => ToView(existing[name])));
    }

    [HttpDelete("name-overrides/{id:guid}")]
    public async Task<IActionResult> DeleteNameOverride(Guid id)
    {
        var item = await _db.SchemaCompareNameOverrides.FindAsync(id);
        if (item is null) return NotFound();
        _db.SchemaCompareNameOverrides.Remove(item);
        await _db.SaveChangesAsync();
        return NoContent();
    }

    // Every endpoint requires an authenticated Windows identity (see the
    // FallbackPolicy in Program.cs); the fallback is just defensive.
    private string CurrentUser => User?.Identity?.Name ?? "api";

    private async Task<SchemaCompareService.ConstraintNameOverrides> LoadNameOverridesAsync() =>
        new((await _db.SchemaCompareNameOverrides.AsNoTracking().ToListAsync()).Select(item => (item.ObjectKey, item.ConstraintName)));

    private static SchemaCompareNameOverrideView ToView(SchemaCompareNameOverride item)
    {
        var keyParts = item.ObjectKey.Split('|', 3);
        return new(item.Id, item.ObjectKey, keyParts.Length == 3 ? keyParts[1] : string.Empty, keyParts.Length == 3 ? keyParts[2] : item.ObjectKey, item.ConstraintName, item.CreatedBy, item.CreatedAt);
    }

    // Instead of ignoring a name mismatch, give each pair one chosen name on
    // both databases. Returns a script per database; nothing is executed here.
    // The constraints are looked up in the freshly read schemas, so the scripts
    // only ever name constraints that exist on the side they will be run on.
    [HttpPost("rename-script")]
    public async Task<IActionResult> BuildRenameScript([FromBody] BuildConstraintRenameScriptRequest request)
    {
        if (!DifferentEndpoints(request.Source, request.Destination)) return BadRequest(new { message = "Choose two different available connections or snapshots." });
        try
        {
            string[] types = ["Table"];
            var source = await ResolveAsync(request.Source, types);
            var destination = await ResolveAsync(request.Destination, types);
            if (source is null || destination is null) return BadRequest(new { message = "Choose two different available connections or snapshots." });
            if (source.Value.Engine != DatabaseEngines.SqlServer || destination.Value.Engine != DatabaseEngines.SqlServer) return BadRequest(new { message = "Constraint renaming requires SQL Server." });
            source.Value.Objects.TryGetValue(request.ObjectKey ?? string.Empty, out var sourceTable);
            destination.Value.Objects.TryGetValue(request.ObjectKey ?? string.Empty, out var destinationTable);
            var (sourceScript, destinationScript) = SchemaCompareService.BuildConstraintRenameScripts(sourceTable, destinationTable, request.Renames, source.Value.Label, destination.Value.Label);
            return Ok(new ConstraintRenameScriptView(source.Value.Label, destination.Value.Label, sourceScript, destinationScript));
        }
        catch (InvalidOperationException exception) { return BadRequest(new { message = exception.Message }); }
        catch (OperationCanceledException) { throw; }
        catch (UnauthorizedAccessException) { throw; }
        catch (Exception exception) { return BadRequest(new { message = $"Could not build rename script: {exception.Message}" }); }
    }

    [HttpPost("rename-keys-script")]
    public Task<IActionResult> BuildKeyRenameScript([FromBody] BuildSchemaAdjustmentScriptRequest request) => BuildAdjustmentScript(request, false);

    [HttpPost("reorder-columns-script")]
    public Task<IActionResult> BuildColumnOrderScript([FromBody] BuildSchemaAdjustmentScriptRequest request) => BuildAdjustmentScript(request, true);

    private async Task<IActionResult> BuildAdjustmentScript(BuildSchemaAdjustmentScriptRequest request, bool reorder)
    {
        if (!DifferentEndpoints(request.Source, request.Destination)) return BadRequest(new { message = "Choose two different available connections or snapshots." });
        if (request.TargetSide is not ("Source" or "Destination")) return BadRequest(new { message = "Choose Source or Destination as the side to change." });
        if (request.ObjectKeys is not { Length: > 0 }) return BadRequest(new { message = "Choose at least one table from the comparison." });
        try
        {
            var source = await ResolveAsync(request.Source, ["Table"]);
            var destination = await ResolveAsync(request.Destination, ["Table"]);
            if (source is null || destination is null) return BadRequest(new { message = "Choose two different available connections or snapshots." });
            if (source.Value.Engine != DatabaseEngines.SqlServer || destination.Value.Engine != DatabaseEngines.SqlServer) return BadRequest(new { message = "Key and column order adjustments require SQL Server." });
            var view = reorder
                ? SchemaCompareService.BuildColumnOrderScript(source.Value.Objects, destination.Value.Objects, request.ObjectKeys, request.TargetSide, source.Value.Label, destination.Value.Label)
                : SchemaCompareService.BuildMatchingKeyRenameScript(source.Value.Objects, destination.Value.Objects, request.ObjectKeys, request.TargetSide, source.Value.Label, destination.Value.Label, request.Renames);
            return Ok(view);
        }
        catch (OperationCanceledException) { throw; }
        catch (UnauthorizedAccessException) { throw; }
        catch (Exception exception) { return BadRequest(new { message = $"Could not build {(reorder ? "column reorder" : "key rename")} script: {exception.Message}" }); }
    }

    private static bool DifferentEndpoints(SchemaEndpointRequest source, SchemaEndpointRequest destination)
    {
        if (source.TargetId is null && source.SnapshotId is null) return false;
        if (destination.TargetId is null && destination.SnapshotId is null) return false;
        if (source.TargetId is not null && source.TargetId == destination.TargetId) return false;
        if (source.SnapshotId is not null && source.SnapshotId == destination.SnapshotId) return false;
        return true;
    }

    // Resolves either a live target (read fresh from the database) or a
    // stored SchemaSnapshot (its captured JSON deserialized back) into the
    // same shape, so SchemaCompareService's dict-based Compare/BuildUpdateScript
    // don't need to know which kind of endpoint they're looking at.
    private async Task<(IReadOnlyDictionary<string, SchemaSnapshotObject> Objects, string Label, string Kind, string Engine, string? ConnectionString)?> ResolveAsync(SchemaEndpointRequest endpoint, IEnumerable<string>? objectTypes)
    {
        if (endpoint.TargetId is { } targetId)
        {
            var target = await _db.Targets.FindAsync(targetId);
            if (target is null) return null;
            var ct = HttpContext?.RequestAborted ?? default;
            var connectionString = await _db.EngineConnectionAsync(target, _crypto, ct: ct);
            var objects = await NativeSchema.CaptureAsync(target.Engine, connectionString, objectTypes, ct);
            return (objects, target.Name, "connection", target.Engine, connectionString);
        }
        if (endpoint.SnapshotId is { } snapshotId)
        {
            var snapshot = await _db.SchemaSnapshots.FindAsync(snapshotId);
            if (snapshot is null) return null;
            await EnvironmentVisibility.RequireSnapshotAsync(_db,snapshot);
            var objects = JsonSerializer.Deserialize<List<SchemaSnapshotObject>>(snapshot.Content) ?? [];
            var scope = NativeSchema.Types(snapshot.Engine, objectTypes);
            var dict = objects.Where(item => scope.Contains(item.Type)).ToDictionary(item => item.Key,
                snapshot.Engine == DatabaseEngines.SqlServer ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            var label = string.IsNullOrWhiteSpace(snapshot.Description)
                ? $"{snapshot.SourceTargetName} · {snapshot.Environment}"
                : $"{snapshot.SourceTargetName} · {snapshot.Environment} ({snapshot.Description})";
            return (dict, label, "snapshot", snapshot.Engine, null);
        }
        return null;
    }

    // A file for understanding a compare away from the databases: both captured
    // schemas, the comparison, the update script with the problems found in it and,
    // for a connection, what the live system views say next to what was captured.
    // It holds object definitions but no connection strings and no table data.
    [HttpPost("export")]
    public async Task<IActionResult> Export([FromBody] BuildSchemaUpdateScriptRequest request)
    {
        if (!DifferentEndpoints(request.Source, request.Destination)) return BadRequest(new { message = "Choose two different available connections or snapshots." });
        try
        {
            var source = await ResolveAsync(request.Source, request.ObjectTypes);
            var destination = await ResolveAsync(request.Destination, request.ObjectTypes);
            if (source is null || destination is null) return BadRequest(new { message = "Choose two different available connections or snapshots." });
            if (source.Value.Engine != destination.Value.Engine) return BadRequest(new { message = NativeSchema.DifferentEngines });
            var now = DateTime.UtcNow;
            var bytes = SchemaCompareExport.Build(await ExportSideAsync(source.Value), await ExportSideAsync(destination.Value), request.ObjectKeys, request.IncludeDrops, request.ObjectTypes,
                request.Options, await LoadNameOverridesAsync(), CurrentUser, now);
            var name = System.Text.RegularExpressions.Regex.Replace($"schema-compare-{source.Value.Label}-to-{destination.Value.Label}", @"[^\w.-]+", "_");
            return File(bytes, "application/json", $"{(name.Length > 120 ? name[..120] : name)}-{now:yyyyMMdd-HHmmss}.json");
        }
        catch (OperationCanceledException) { throw; }
        catch (UnauthorizedAccessException) { throw; }
        catch (Exception exception) { return BadRequest(new { message = $"Could not export the comparison: {exception.Message}" }); }
    }

    private static async Task<SchemaCompareExport.Side> ExportSideAsync((IReadOnlyDictionary<string, SchemaSnapshotObject> Objects, string Label, string Kind, string Engine, string? ConnectionString) side)
    {
        if (side.ConnectionString is null || side.Engine != DatabaseEngines.SqlServer) return new(side.Label, side.Kind, side.Objects, Engine:side.Engine);
        // Reading the system views needs no more than the compare itself; if it fails the export is still useful without them.
        try { return new(side.Label, side.Kind, side.Objects, await SchemaCompareLiveCatalog.ReadAsync(side.ConnectionString)); }
        catch (OperationCanceledException) { throw; }
        catch (UnauthorizedAccessException) { throw; }
        catch (Exception exception) { return new(side.Label, side.Kind, side.Objects, null, ErrorRedactor.Sanitize(exception.Message, [side.ConnectionString])); }
    }
}
