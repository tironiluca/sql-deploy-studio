using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;
using System.Text.Json;

namespace SqlDeploy.Api.Controllers {
  [ApiController]
  [Route("api/targets")]
  public class TargetsBulkController : ControllerBase {
    private readonly AppDbContext _db;
    private readonly CryptoService _crypto;
    public TargetsBulkController(AppDbContext db, CryptoService crypto) {
      _db = db; _crypto = crypto;
    }

    [HttpPost("bulkJson")]
    public async Task<IActionResult> BulkImport([FromBody] JsonElement body) {
      Dictionary<string, string>? map = null;
      if (body.ValueKind == JsonValueKind.Object
          && body.TryGetProperty("ConnectionStrings", out var csProp)
          && csProp.ValueKind == JsonValueKind.Object) {
        map = csProp.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString() ?? string.Empty);
      } else if (body.ValueKind == JsonValueKind.Object) {
        map = body.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString() ?? string.Empty);
      }
      if (map == null || map.Count == 0) return BadRequest("No connection strings found.");
      var entries = new List<(string name, string connectionString, string[] tags)>();
      foreach (var kv in map) {
        var name = kv.Key.Trim();
        var cs = (kv.Value ?? "").Trim();
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(cs)) continue;
        var tags = name.Split(new[]{'_','-'}, StringSplitOptions.RemoveEmptyEntries)
                       .Select(s => s.Trim().ToUpperInvariant()).Distinct().ToArray();
        entries.Add((name, cs, tags));
      }

      var names = entries.Select(e => e.name).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
      var existing = await _db.Targets.Where(t => names.Contains(t.Name)).ToListAsync();
      if (existing.Any(t => t.Engine != DatabaseEngines.SqlServer))
        return BadRequest(new { message = "SQL Server bulk import cannot replace credentials for another engine." });
      var created = new List<TargetView>();
      var updated = new List<TargetView>();
      foreach (var entry in entries) {
        var matches = existing.Where(t => string.Equals(t.Name, entry.name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 0) {
          var encrypted = _crypto.Encrypt(entry.connectionString);
          var newTarget = new Target { Name = entry.name, EncryptedConnectionString = _db.ActiveWorkspace is null ? encrypted : "", Tags = entry.tags };
          if (_db.ActiveWorkspace is not null) _db.ConnectionProfiles.Add(new ConnectionProfile {
            TargetId = newTarget.Id, OwnerUserId = _db.ActorUserId, EncryptedSecret = encrypted });
          _db.Targets.Add(newTarget);
          created.Add(new TargetView(newTarget.Id, newTarget.Name, newTarget.Tags, "********"));
        } else {
          // Refresh credentials and tags on every matching target.
          foreach (var t in matches) {
            if (_db.ActiveWorkspace is null) t.EncryptedConnectionString = _crypto.Encrypt(entry.connectionString);
            else {
              var profile = await _db.ConnectionProfiles.FirstOrDefaultAsync(p => p.TargetId == t.Id && p.OwnerUserId == _db.ActorUserId && !p.IsService);
              if (profile is null) { profile = new ConnectionProfile { TargetId = t.Id, OwnerUserId = _db.ActorUserId }; _db.ConnectionProfiles.Add(profile); }
              profile.EncryptedSecret = _crypto.Encrypt(entry.connectionString); profile.Revision = Guid.NewGuid().ToString("N");
            }
            t.Revision = Guid.NewGuid().ToString("N");
            t.Tags = entry.tags;
          }
          var updatedTarget = matches[0];
          updated.Add(new TargetView(updatedTarget.Id, updatedTarget.Name, updatedTarget.Tags, "********"));
        }
      }
      await _db.SaveChangesAsync();
      return Ok(new { created, updated });
    }
  }
}
