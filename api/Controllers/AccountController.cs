using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;

namespace SqlDeploy.Api.Controllers;

[ApiController, Route("api/account")]
public sealed class AccountController(AppDbContext db, WorkspaceAccess access) : ControllerBase
{
    private static bool ValidKey(string key) => key.Length is > 0 and <= 60 && key.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.');
    [HttpGet("preferences/{key}")]
    public async Task<IActionResult> Preference(string key)
    {
        if (!ValidKey(key)) return BadRequest();
        var preference = await db.UserPreferences.SingleOrDefaultAsync(p => p.UserId == access.UserId && p.Key == key);
        return Ok(new { value = preference is null ? (JsonElement?)null : JsonSerializer.Deserialize<JsonElement>(preference.Json), preference?.Revision });
    }

    public sealed record PreferenceRequest(JsonElement Value, string? Revision);
    [HttpPut("preferences/{key}")]
    public async Task<IActionResult> SavePreference(string key, PreferenceRequest request)
    {
        if (!ValidKey(key) || request.Value.ValueKind == JsonValueKind.Undefined || request.Value.GetRawText().Length > 64000) return BadRequest(new { message = "The preference is invalid or too large." });
        var preference = await db.UserPreferences.SingleOrDefaultAsync(p => p.UserId == access.UserId && p.Key == key);
        if (preference is not null && preference.Revision != request.Revision) return Conflict(new { message = "Preferences changed in another session. Reload before saving." });
        if (preference is null) { preference = new UserPreference { UserId = access.UserId, Key = key }; db.UserPreferences.Add(preference); }
        preference.Json = request.Value.GetRawText(); preference.Revision = Guid.NewGuid().ToString("N");
        await db.SaveChangesAsync(); return Ok(new { preference.Revision });
    }

    [HttpGet("queries")]
    public async Task<IActionResult> Queries() => Ok(await db.SavedQueries.AsNoTracking().OrderBy(q => q.Name).ToListAsync());
    [HttpGet("query-history")]
    public async Task<IActionResult> History() => Ok(await db.QueryHistory.AsNoTracking().OrderByDescending(h => h.ExecutedAtUtc).Take(100).ToListAsync());
    [HttpDelete("query-history")]
    public async Task<IActionResult> ClearHistory() { await db.QueryHistory.ExecuteDeleteAsync(); return NoContent(); }
    public sealed record QueryRequest(string Name, string Sql, string? Revision = null, Guid? Id = null,
        ReleaseParameter[]? Parameters = null, string Kind = "Query");
    [HttpPut("queries")]
    public async Task<IActionResult> SaveQuery(QueryRequest request)
    {
        if (!access.Permissions.HasFlag(WorkspacePermission.Query)) return Forbid();
        if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Length > 100 || string.IsNullOrWhiteSpace(request.Sql))
            return BadRequest(new { message = "Enter a name of at most 100 characters and SQL." });
        if (request.Kind is not ("Query" or "Snippet")) return BadRequest(new { message = "Choose Query or Snippet." });
        try { QuerySqlParameters.ValidateTemplate(request.Sql, request.Parameters ?? []); }
        catch (InvalidOperationException ex) { return BadRequest(new { message = ex.Message }); }
        var query = request.Id.HasValue ? await db.SavedQueries.SingleOrDefaultAsync(q => q.Id == request.Id) : null;
        if (request.Id.HasValue && query is null) return NotFound();
        if (query is not null && query.Revision != request.Revision) return Conflict(new { message = "The query changed. Refresh it before saving." });
        if (query is null) { query = new SavedQuery(); db.SavedQueries.Add(query); }
        query.Name = request.Name.Trim(); query.Sql = request.Sql; query.Revision = Guid.NewGuid().ToString("N"); query.UpdatedAtUtc = DateTime.UtcNow;
        query.Kind = request.Kind; query.Parameters = request.Parameters ?? [];
        await db.SaveChangesAsync(); return Ok(query);
    }

    [HttpDelete("queries/{id:guid}")]
    public async Task<IActionResult> DeleteQuery(Guid id, [FromQuery] string revision)
    {
        if (!access.Permissions.HasFlag(WorkspacePermission.Query)) return Forbid();
        var query = await db.SavedQueries.SingleOrDefaultAsync(q => q.Id == id);
        if (query is null) return NotFound();
        if (query.Revision != revision) return Conflict();
        db.SavedQueries.Remove(query); await db.SaveChangesAsync(); return NoContent();
    }
}
