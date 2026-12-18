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
    public async Task<IActionResult> Catalog(Guid targetId) => await WithConnection(targetId, connection => _explorer.GetCatalogAsync(connection));

    [HttpGet("relationships")]
    public async Task<IActionResult> Relationships(Guid targetId) => await WithConnection(targetId, connection => _explorer.GetRelationshipsAsync(connection));

    [HttpGet("objects/{schema}/{name}")]
    public async Task<IActionResult> Object(Guid targetId, string schema, string name)
    {
        if (!IsObjectName(schema) || !IsObjectName(name)) return BadRequest(new { message = "Schema and object name are required and may be at most 128 characters." });
        var target = await _db.Targets.FindAsync(targetId);
        if (target is null) return NotFound();
        try
        {
            var result = await _explorer.GetObjectAsync(await _db.ConnectionAsync(target, _crypto), schema, name);
            return result is null ? NotFound() : Ok(result);
        }
        catch (Exception exception) { return BadRequest(new { message = $"Database exploration failed: {exception.Message}" }); }
    }

    [HttpGet("types/{schema}/{name}")]
    public async Task<IActionResult> Type(Guid targetId, string schema, string name)
    {
        if (!IsObjectName(schema) || !IsObjectName(name)) return BadRequest(new { message = "Schema and type name are required and may be at most 128 characters." });
        var target = await _db.Targets.FindAsync(targetId);
        if (target is null) return NotFound();
        try
        {
            var result = await _explorer.GetTypeAsync(await _db.ConnectionAsync(target, _crypto), schema, name);
            return result is null ? NotFound() : Ok(result);
        }
        catch (Exception exception) { return BadRequest(new { message = $"Database exploration failed: {exception.Message}" }); }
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
            var result = await _explorer.GetObjectAsync(await _db.ConnectionAsync(target, _crypto), schema, name);
            return result is null ? NotFound() : Ok(new DatabaseObjectScriptView(result.Schema, result.Name, result.Type, DatabaseObjectScripting.Build(result, action)));
        }
        catch (Exception exception) { return BadRequest(new { message = $"Database scripting failed: {exception.Message}" }); }
    }

    [HttpPost("query")]
    public async Task<IActionResult> Query(Guid targetId, [FromBody] RunQueryDto request)
    {
        if (!ReadOnlySqlGuard.TryValidate(request.Sql, out var error)) return BadRequest(new { message = error });
        return await WithConnection(targetId, async connection =>
        {
            var result = await _sql.ExecuteQueryAsync(connection, request.Sql);
            return new QueryResultView(result.Columns, result.Rows.ToArray(), result.Rows.Count, result.Truncated);
        });
    }

    private async Task<IActionResult> WithConnection<T>(Guid targetId, Func<string, Task<T>> action)
    {
        var target = await _db.Targets.FindAsync(targetId);
        if (target is null) return NotFound();
        try { return Ok(await action(await _db.ConnectionAsync(target, _crypto))); }
        catch (Exception exception) { return BadRequest(new { message = $"Database exploration failed: {exception.Message}" }); }
    }

    // Catalog lookups use SQL parameters, so valid SQL Server names such as
    // names containing spaces are safe and should remain discoverable.
    private static bool IsObjectName(string value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 128;
}
