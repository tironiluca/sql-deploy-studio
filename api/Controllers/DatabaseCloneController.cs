using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;

namespace SqlDeploy.Api.Controllers;

[ApiController]
[Route("api/database-clone")]
public class DatabaseCloneController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly CryptoService _crypto;
    private readonly DatabaseCloneService _clone;
    private readonly SchemaCompareService _schemaCompare;

    public DatabaseCloneController(AppDbContext db, CryptoService crypto, DatabaseCloneService clone, SchemaCompareService schemaCompare)
    {
        _db = db; _crypto = crypto; _clone = clone; _schemaCompare = schemaCompare;
    }

    [HttpPost("preview")]
    public async Task<IActionResult> Preview([FromBody] CloneDatabaseRequest request, CancellationToken cancellationToken)
    {
        var (source, destination, error) = await ResolveTargetsAsync(request, cancellationToken);
        if (error is not null) return error;
        try
        {
            var sourceConnectionString = await _db.EngineConnectionAsync(source!, _crypto, ct:cancellationToken);
            var destinationConnectionString = destination is null ? null : await _db.EngineConnectionAsync(destination, _crypto, "Write", ct:cancellationToken);
            if (source!.Engine != DatabaseEngines.SqlServer)
                return Ok(await NativeClone.PreviewAsync(source, sourceConnectionString, destination, destinationConnectionString, cancellationToken));
            var schemaTask = destinationConnectionString is null
                ? SourceObjectsAsync(sourceConnectionString, cancellationToken)
                : _schemaCompare.CompareAsync(sourceConnectionString, destinationConnectionString, null, null);
            var previewTask = _clone.PreviewAsync(sourceConnectionString, destinationConnectionString, cancellationToken);
            await Task.WhenAll(schemaTask, previewTask);
            var schemaObjects = await schemaTask;
            var preview = await previewTask;
            var tables = preview.Tables.Select(table => new CloneTablePreviewView(table.Schema, table.Name, table.RowCount, table.HasIdentity)).ToArray();
            return Ok(new CloneDatabasePreviewView(source!.Name, destination?.Name ?? "", preview.DestinationIsEmpty, schemaObjects.ToArray(), tables, tables.Sum(table => table.RowCount)));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception) when (source!.Engine != DatabaseEngines.SqlServer)
        { return BadRequest(new { message = "Could not read the native clone catalog. Check database selection and permissions." }); }
        catch (Exception exception) { return BadRequest(new { message = $"Could not build clone preview: {exception.Message}" }); }
    }

    private static async Task<IReadOnlyList<SchemaObjectView>> SourceObjectsAsync(string connectionString, CancellationToken ct)
    {
        await using var source = new Microsoft.Data.SqlClient.SqlConnection(connectionString);
        await source.OpenAsync(ct);
        var catalog = await SchemaCompareService.CaptureSchemaAsync(source, null, ct);
        return SchemaCompareService.Compare(catalog, new Dictionary<string, SchemaSnapshotObject>(), null);
    }

    [HttpPost("script")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Script(CloneScriptRequest request, CancellationToken ct)
    {
        var source = await _db.Targets.SingleOrDefaultAsync(t => t.Id == request.SourceTargetId, ct);
        if (source is null) return BadRequest(new { message = "Choose an available source connection." });
        var connection = await _db.EngineConnectionAsync(source, _crypto, ct:ct);
        var fileOptions = new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, Share = FileShare.None,
            Options = FileOptions.Asynchronous | FileOptions.DeleteOnClose | FileOptions.SequentialScan
        };
        if (!OperatingSystem.IsWindows()) fileOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var file = new FileStream(Path.Combine(Path.GetTempPath(), Path.GetRandomFileName()), fileOptions);
        try
        {
            if (source.Engine == DatabaseEngines.SqlServer) await _clone.WriteScriptAsync(connection, request, file, ct);
            else await NativeClone.WriteScriptAsync(source.Engine, connection, request, file, ct);
            file.Position = 0;
            return File(file, "application/sql", "database-clone.sql");
        }
        catch (Exception) when (source.Engine != DatabaseEngines.SqlServer && !ct.IsCancellationRequested)
        {
            await file.DisposeAsync();
            return BadRequest(new { message = "Native clone export failed. Check the selected tables, types, filters, masks and permissions." });
        }
        catch (InvalidOperationException ex) { await file.DisposeAsync(); return BadRequest(new { message = ex.Message }); }
        catch { await file.DisposeAsync(); throw; }
    }

    [HttpPost]
    public async Task<IActionResult> Clone([FromBody] CloneDatabaseRequest request, CancellationToken cancellationToken)
    {
        var (source, destination, error) = await ResolveTargetsAsync(request, cancellationToken);
        if (error is not null) return error;
        return BadRequest(new{message="Submit /api/clone-jobs with an isolated disposable destination, expiry, explicit subsets and reviewed masks. Clone work now runs as a durable background job."});
    }

    private async Task<(Target? Source, Target? Destination, IActionResult? Error)> ResolveTargetsAsync(CloneDatabaseRequest request, CancellationToken cancellationToken)
    {
        if (request.SourceTargetId == Guid.Empty || request.DestinationTargetId == Guid.Empty || request.SourceTargetId == request.DestinationTargetId)
            return (null, null, BadRequest(new { message = "Choose two different available connections." }));
        var targets = await _db.Targets.Where(target => target.Id == request.SourceTargetId || target.Id == request.DestinationTargetId).ToListAsync(cancellationToken);
        var source = targets.SingleOrDefault(target => target.Id == request.SourceTargetId);
        var destination = targets.SingleOrDefault(target => target.Id == request.DestinationTargetId);
        if (source is null || request.DestinationTargetId.HasValue && destination is null) return (null, null, BadRequest(new { message = "Choose two available connections." }));
        if (destination is not null && source.Engine != destination.Engine)
            return (null, null, BadRequest(new { message = "Select the same database engine for both connections." }));
        return (source, destination, null);
    }
}
