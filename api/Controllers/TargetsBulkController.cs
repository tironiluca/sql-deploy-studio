using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;

namespace SqlDeploy.Api.Controllers;

[ApiController, Route("api/targets")]
public class TargetsBulkController(AppDbContext db, CryptoService crypto) : ControllerBase
{
    private sealed record Entry(string Name, string Engine, string Value);

    [HttpPost("bulkJson")]
    public async Task<IActionResult> BulkImport([FromBody] JsonElement body)
    {
        if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("ConnectionStrings", out var map)
            && map.ValueKind == JsonValueKind.Object) body = map;
        if (body.ValueKind != JsonValueKind.Object) return BadRequest(new { message = "Use an object of named connections." });

        // A string is the original SQL Server format. Require an explicit engine
        // for structured entries and validate the entire batch before rotating anything.
        var entries = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in body.EnumerateObject())
        {
            var name = item.Name.Trim();
            var value = item.Value;
            var engine = DatabaseEngines.SqlServer;
            if (value.ValueKind == JsonValueKind.Object)
            {
                if (!value.TryGetProperty("engine", out var kind) || kind.ValueKind != JsonValueKind.String
                    || !item.Value.TryGetProperty("connectionString", out value))
                    return BadRequest(new { message = "Each structured connection requires engine and connectionString." });
                engine = kind.GetString()!;
            }
            if (value.ValueKind != JsonValueKind.String || value.GetString()?.Trim() is not { Length: > 0 } connection
                || !TargetConnections.Valid(engine, connection))
                return BadRequest(new { message = TargetConnections.InvalidSettings });
            if (name.Length == 0 || !entries.TryAdd(name, new(name, engine, connection)))
                return BadRequest(new { message = "Use distinct, nonempty connection names." });
        }
        if (entries.Count == 0) return BadRequest(new { message = "No connection strings found." });
        var existing = (await db.Targets.ToListAsync()).Where(t => entries.ContainsKey(t.Name)).ToLookup(t => t.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var target in existing.SelectMany(group => group))
        {
            if (target.Engine != entries[target.Name].Engine)
                return BadRequest(new { message = "Import cannot change a connection's engine. Use a different name." });
            await db.RequireEnvironmentAsync(target, WorkspacePermission.ManageConnections);
        }

        var created = new List<TargetView>();
        var updated = new List<TargetView>();
        foreach (var entry in entries.Values)
        {
            var endpoint = TargetConnections.Endpoint(entry.Engine, entry.Value);
            var tags = entry.Name.Split(['_', '-'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(s => s.ToUpperInvariant()).Distinct().ToArray();
            var matches = existing[entry.Name].ToList();
            var adding = matches.Count == 0;
            if (adding)
            {
                var target = new Target { Name = entry.Name, Engine = entry.Engine, EncryptedConnectionString = "",
                    Server = endpoint.Server, Database = endpoint.Database };
                db.Targets.Add(target);
                matches.Add(target);
            }
            foreach (var target in matches)
            {
                target.Revision = Guid.NewGuid().ToString("N");
                target.Tags = tags;
                var encrypted = crypto.Encrypt(entry.Value);
                if (db.ActiveWorkspace is null)
                {
                    target.EncryptedConnectionString = encrypted;
                    target.Server = endpoint.Server;
                    target.Database = endpoint.Database;
                }
                else
                {
                    var profile = await db.ConnectionProfiles.OrderBy(p => p.Id)
                        .FirstOrDefaultAsync(p => p.TargetId == target.Id && p.OwnerUserId == db.ActorUserId && !p.IsService);
                    if (profile is null)
                    {
                        profile = new ConnectionProfile { TargetId = target.Id, OwnerUserId = db.ActorUserId };
                        db.ConnectionProfiles.Add(profile);
                    }
                    profile.EncryptedSecret = encrypted;
                    profile.Server = endpoint.Server;
                    profile.Database = endpoint.Database;
                    profile.LastSuccessfulTestAtUtc = null;
                    profile.RotatedAtUtc = DateTime.UtcNow;
                    profile.Revision = Guid.NewGuid().ToString("N");
                }
            }
            (adding ? created : updated).Add(new(matches[0].Id, entry.Name, tags, "********", Engine:entry.Engine));
        }
        await db.SaveChangesAsync();
        return Ok(new { created, updated });
    }
}
