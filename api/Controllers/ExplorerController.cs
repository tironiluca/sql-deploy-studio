using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;

namespace SqlDeploy.Api.Controllers;

/// <summary>Deterministic, read-only API for an application UI or a non-LLM client.</summary>
[ApiController]
[Route("api/explorer/targets/{targetId:guid}")]
public sealed class ExplorerController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly CryptoService _crypto;
    private readonly DatabaseExplorerService _explorer;
    private readonly SqlExecutor _sql;

    public ExplorerController(AppDbContext db, CryptoService crypto, DatabaseExplorerService explorer, SqlExecutor sql)
        => (_db, _crypto, _explorer, _sql) = (db, crypto, explorer, sql);

    [HttpGet("catalog")]
    public async Task<IActionResult> Catalog(Guid targetId) => await WithConnection(targetId, (target, connection) => target.Engine == DatabaseEngines.SqlServer ? _explorer.GetCatalogAsync(connection) : NativeCatalog.CatalogAsync(target.Engine, connection, HttpContext?.RequestAborted ?? default));

    [HttpGet("relationships")]
    public async Task<IActionResult> Relationships(Guid targetId) => await WithConnection(targetId, (target, connection) => target.Engine == DatabaseEngines.SqlServer ? _explorer.GetRelationshipsAsync(connection) : NativeCatalog.RelationshipsAsync(target.Engine, connection, HttpContext?.RequestAborted ?? default));

    [HttpGet("objects/{schema}/{name}")]
    public async Task<IActionResult> Object(Guid targetId, string schema, string name)
    {
        if (!IsObjectName(schema) || !IsObjectName(name)) return BadRequest(new { message = "Schema and object name are required and may be at most 128 characters." });
        var target = await _db.Targets.FindAsync(targetId);
        if (target is null) return NotFound();
        try
        {
            var connection = await _db.EngineConnectionAsync(target, _crypto);
            var result = target.Engine == DatabaseEngines.SqlServer
                ? await _explorer.GetObjectAsync(connection, schema, name)
                : await NativeCatalog.ObjectAsync(target.Engine, connection, schema, name, HttpContext?.RequestAborted ?? default);
            return result is null ? NotFound() : Ok(result);
        }
        catch (Exception exception) when (exception is not (UnauthorizedAccessException or OperationCanceledException)) { return BadRequest(new { message = target.Engine == DatabaseEngines.SqlServer ? $"Database exploration failed: {exception.Message}" : NativeCatalog.Failure }); }
    }

    [HttpGet("types/{schema}/{name}")]
    public async Task<IActionResult> Type(Guid targetId, string schema, string name)
    {
        if (!IsObjectName(schema) || !IsObjectName(name)) return BadRequest(new { message = "Schema and type name are required and may be at most 128 characters." });
        var target = await _db.Targets.FindAsync(targetId);
        if (target is null) return NotFound();
        try
        {
            var connection = await _db.EngineConnectionAsync(target, _crypto);
            if (target.Engine != DatabaseEngines.SqlServer)
            {
                var catalog = await NativeCatalog.CatalogAsync(target.Engine, connection, HttpContext?.RequestAborted ?? default);
                var value = catalog.UserDefinedTypes.SingleOrDefault(x => x.Schema == schema && x.Name == name);
                return value is null ? NotFound() : Ok(new DatabaseObjectDetailView(schema, name, value.Type, null, false, [], []));
            }
            var result = await _explorer.GetTypeAsync(connection, schema, name);
            return result is null ? NotFound() : Ok(result);
        }
        catch (Exception exception) when (exception is not (UnauthorizedAccessException or OperationCanceledException)) { return BadRequest(new { message = target.Engine == DatabaseEngines.SqlServer ? $"Database exploration failed: {exception.Message}" : NativeCatalog.Failure }); }
    }

    [HttpGet("objects/{schema}/{name}/script")]
    public async Task<IActionResult> Script(Guid targetId, string schema, string name, [FromQuery] string action = "createOrAlter")
    {
        if (!IsObjectName(schema) || !IsObjectName(name) || !DatabaseObjectScripting.IsAction(action))
            return BadRequest(new { message = "Provide a valid schema, object name, and script action (create, alter, createOrAlter, drop)." });
        var target = await _db.Targets.FindAsync(targetId);
        if (target is null) return NotFound();
        try
        {
            var connection = await _db.EngineConnectionAsync(target, _crypto);
            if (target.Engine != DatabaseEngines.SqlServer)
            {
                var script = await NativeCatalog.ScriptAsync(target.Engine, connection, schema, name, action, HttpContext?.RequestAborted ?? default);
                return script is null ? NotFound() : Ok(script);
            }
            var result = await _explorer.GetObjectAsync(connection, schema, name);
            return result is null ? NotFound() : Ok(new DatabaseObjectScriptView(result.Schema, result.Name, result.Type, DatabaseObjectScripting.Build(result, action)));
        }
        catch (Exception exception) when (exception is not (UnauthorizedAccessException or OperationCanceledException)) { return BadRequest(new { message = target.Engine == DatabaseEngines.SqlServer ? $"Database scripting failed: {exception.Message}" : NativeCatalog.Failure }); }
    }

    [HttpPost("query")]
    public async Task<IActionResult> Query(Guid targetId, [FromBody] RunQueryDto request)
    {
        return await WithConnection(targetId, async (target, connection) =>
        {
            if (target.Engine != DatabaseEngines.SqlServer)
                return await NativeQuery.ReadAsync(target.Engine, connection, request.Sql, HttpContext?.RequestAborted ?? default);
            if (!ReadOnlySqlGuard.TryValidate(request.Sql, out var error)) throw new ArgumentException(error);
            var result = await _sql.ExecuteQueryAsync(connection, request.Sql);
            return new QueryResultView(result.Columns, result.Rows.ToArray(), result.Rows.Count, result.Truncated);
        });
    }

    private async Task<IActionResult> WithConnection<T>(Guid targetId, Func<Target, string, Task<T>> action)
    {
        var target = await _db.Targets.FindAsync(targetId);
        if (target is null) return NotFound();
        try { return Ok(await action(target, await _db.EngineConnectionAsync(target, _crypto))); }
        catch (ArgumentException exception) when (target.Engine == DatabaseEngines.SqlServer) { return BadRequest(new { message = exception.Message }); }
        catch (Exception exception) when (exception is not (UnauthorizedAccessException or OperationCanceledException)) { return BadRequest(new { message = target.Engine == DatabaseEngines.SqlServer ? $"Database exploration failed: {exception.Message}" : NativeCatalog.Failure }); }
    }

    // Catalog lookups use SQL parameters, so valid SQL Server names such as
    // names containing spaces are safe and should remain discoverable.
    private static bool IsObjectName(string value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 128;
}
