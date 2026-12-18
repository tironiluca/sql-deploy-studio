using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;

namespace SqlDeploy.Api.Controllers {
  [ApiController]
  [Route("api/[controller]")]
  public class TargetsController : ControllerBase {
    private readonly AppDbContext _db; private readonly CryptoService _crypto; private readonly SqlExecutor _sql;
    public TargetsController(AppDbContext db, CryptoService crypto, SqlExecutor sql){ _db = db; _crypto = crypto; _sql = sql; }

    [HttpGet]
    public async Task<IActionResult> Get() {
      var list = await _db.Targets.OrderBy(t => t.Name).ToListAsync();
      await PopulateContextsAsync(list);
      var grants = await BackgroundGrantsAsync(list.Select(t => t.Id));
      return Ok(list.Select(t => ToView(t, grants.GetValueOrDefault(t.Id))));
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> GetById(Guid id) {
      var target = await _db.Targets.FindAsync(id);
      if (target is not null) await PopulateContextsAsync([target]);
      return target is null ? NotFound() : Ok(ToView(target, (await BackgroundGrantsAsync([id])).GetValueOrDefault(id)));
    }

    public sealed record DiscoverDatabasesRequest(string ConnectionString);

    [HttpPost("discover-databases")]
    public async Task<IActionResult> DiscoverDatabases(DiscoverDatabasesRequest request, CancellationToken ct) {
      if (string.IsNullOrWhiteSpace(request.ConnectionString) || request.ConnectionString.Length > 8192)
        return BadRequest(new { message = "Enter valid connection details before discovering databases." });
      SqlConnectionStringBuilder settings;
      try { settings = DatabaseDiscovery.ConnectionSettings(request.ConnectionString); }
      catch (ArgumentException) {
        return BadRequest(new { message = "Enter a valid server and credentials for SQL login, Windows service authentication, or an Entra service principal." });
      }

      using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
      timeout.CancelAfter(TimeSpan.FromSeconds(25));
      try { return Ok(await DatabaseDiscovery.DiscoverAsync(settings, timeout.Token)); }
      catch (OperationCanceledException) when (!ct.IsCancellationRequested) {
        return StatusCode(StatusCodes.Status504GatewayTimeout, new { message = "Database discovery timed out. Check the server address and network access." });
      }
      catch (Exception ex) when (ex is SqlException or InvalidOperationException or ArgumentException) {
        return BadRequest(new { message = "Could not discover databases. Check the server address, credentials, database name, and firewall access." });
      }
    }

    [HttpPost]
    public async Task<IActionResult> Create(CreateTargetDto dto) {
      if (!ConnectionMetadata.ValidColor(dto.HeaderColor)) return BadRequest(new { message = "Use a six-digit hex header color." });
      if (!ConnectionMetadata.ValidServerAlias(dto.ServerAlias)) return BadRequest(new { message = ServerAliasMessage });
      if (string.IsNullOrWhiteSpace(dto.Name) || string.IsNullOrWhiteSpace(dto.ConnectionString))
        return BadRequest(new { message = "Name and connection string are required." });
      var enc = _crypto.Encrypt(dto.ConnectionString);
      var t = new Target { Name = dto.Name.Trim(), EncryptedConnectionString = _db.ActiveWorkspace is null ? enc : "", Tags = NormalizeTags(dto.Tags),
        Folder = dto.Folder.Trim(), Environment = dto.Environment.Trim(), Description = dto.Description.Trim(), HeaderColor = ConnectionMetadata.Color(dto.HeaderColor),
        ServerAlias = ConnectionMetadata.ServerAlias(dto.ServerAlias) };
      var endpoint = ConnectionMetadata.Parse(dto.ConnectionString);
      t.Server = endpoint.Server; t.Database = endpoint.Database;
      if (_db.ActiveWorkspace is not null) _db.ConnectionProfiles.Add(new ConnectionProfile {
        TargetId = t.Id, OwnerUserId = _db.ActorUserId, EncryptedSecret = enc, AllowBackgroundUse = dto.AllowBackgroundUse,
        Server = endpoint.Server, Database = endpoint.Database, HeaderColor = t.HeaderColor, ServerAlias = t.ServerAlias });
      _db.Add(t); await _db.SaveChangesAsync();
      await PopulateContextsAsync([t]);
      return Ok(ToView(t, (await BackgroundGrantsAsync([t.Id])).GetValueOrDefault(t.Id)));
    }

    [HttpPut("{id:guid}")]
    public async Task<IActionResult> Update(Guid id, UpdateTargetDto dto) {
      if (!ConnectionMetadata.ValidColor(dto.HeaderColor)) return BadRequest(new { message = "Use a six-digit hex header color." });
      if (!ConnectionMetadata.ValidServerAlias(dto.ServerAlias)) return BadRequest(new { message = ServerAliasMessage });
      var target = await _db.Targets.FindAsync(id);
      if (target is null) return NotFound();
      if (_db.ActiveWorkspace is not null && target.Revision != dto.Revision) return Conflict(new { message = "This connection changed. Refresh it before saving." });
      if (string.IsNullOrWhiteSpace(dto.Name)) return BadRequest(new { message = "Name is required." });
      target.Name = dto.Name.Trim();
      target.Tags = NormalizeTags(dto.Tags);
      target.Folder = dto.Folder.Trim(); target.Environment = dto.Environment.Trim(); target.Description = dto.Description.Trim();
      target.Revision = Guid.NewGuid().ToString("N");
      // The UI never receives the secret. An omitted/blank replacement keeps
      // the original encrypted value, including when only metadata changes.
      if (_db.ActiveWorkspace is null) {
        if (!string.IsNullOrWhiteSpace(dto.ConnectionString)) target.EncryptedConnectionString = _crypto.Encrypt(dto.ConnectionString);
        if (dto.HeaderColor is not null) target.HeaderColor = ConnectionMetadata.Color(dto.HeaderColor);
        if (dto.ServerAlias is not null) target.ServerAlias = ConnectionMetadata.ServerAlias(dto.ServerAlias);
        var endpoint = ConnectionMetadata.Parse(_crypto.Decrypt(target.EncryptedConnectionString));
        target.Server = endpoint.Server; target.Database = endpoint.Database;
      } else if (!string.IsNullOrWhiteSpace(dto.ConnectionString) || dto.AllowBackgroundUse.HasValue || dto.HeaderColor is not null || dto.ServerAlias is not null) {
        var profile = await _db.ConnectionProfiles.OrderBy(p => p.Id).FirstOrDefaultAsync(p => p.TargetId == id && p.OwnerUserId == _db.ActorUserId && !p.IsService);
        if (profile is null) {
          if (string.IsNullOrWhiteSpace(dto.ConnectionString)) return BadRequest(new { message = "Save a personal credential before changing its background grant." });
          profile = new ConnectionProfile { TargetId = id, OwnerUserId = _db.ActorUserId };
          _db.ConnectionProfiles.Add(profile);
        }
        if (!string.IsNullOrWhiteSpace(dto.ConnectionString)) profile.EncryptedSecret = _crypto.Encrypt(dto.ConnectionString);
        if (!string.IsNullOrWhiteSpace(dto.ConnectionString)) { profile.RotatedAtUtc = DateTime.UtcNow; profile.LastSuccessfulTestAtUtc = null; }
        var endpoint = ConnectionMetadata.Parse(_crypto.Decrypt(profile.EncryptedSecret));
        profile.Server = endpoint.Server; profile.Database = endpoint.Database;
        if (dto.HeaderColor is not null) profile.HeaderColor = ConnectionMetadata.Color(dto.HeaderColor);
        if (dto.ServerAlias is not null) profile.ServerAlias = ConnectionMetadata.ServerAlias(dto.ServerAlias);
        if (dto.AllowBackgroundUse.HasValue) profile.AllowBackgroundUse = dto.AllowBackgroundUse.Value;
        profile.Revision = Guid.NewGuid().ToString("N");
      }
      await _db.SaveChangesAsync();
      await PopulateContextsAsync([target]);
      return Ok(ToView(target, (await BackgroundGrantsAsync([id])).GetValueOrDefault(id)));
    }

    public sealed record HeaderColorChange(Guid TargetId, string? Revision, Guid EntryId, string HeaderColor);

    [HttpPatch("header-colors")]
    public async Task<IActionResult> UpdateHeaderColors(HeaderColorChange[] changes) {
      if (changes.Length == 0 || changes.Any(change => change is null || string.IsNullOrEmpty(change.HeaderColor) || !ConnectionMetadata.ValidColor(change.HeaderColor)))
        return BadRequest(new { message = "Select connections and provide a six-digit hex color for each." });
      var ids = changes.Select(change => change.TargetId).Distinct().ToArray();
      if (ids.Length != changes.Length) return BadRequest(new { message = "Select each connection only once." });

      await using var transaction = await _db.Database.BeginTransactionAsync();
      var targets = await _db.Targets.Where(target => ids.Contains(target.Id)).ToDictionaryAsync(target => target.Id);
      if (targets.Count != changes.Length) return Conflict(new { message = "A selected connection is unavailable. Refresh the connections and try again." });
      var scoped = _db.ActiveWorkspace is not null;
      var profiles = scoped ? await _db.ConnectionProfiles.Where(profile => ids.Contains(profile.TargetId) && profile.OwnerUserId == _db.ActorUserId && !profile.IsService)
        .OrderBy(profile => profile.Id).ToListAsync() : [];
      var editable = profiles.GroupBy(profile => profile.TargetId).ToDictionary(group => group.Key, group => group.First());
      foreach (var change in changes) {
        var target = targets[change.TargetId];
        var entryId = scoped ? editable.GetValueOrDefault(target.Id)?.Id : target.Id;
        if ((scoped && target.Revision != change.Revision) || entryId != change.EntryId)
          return Conflict(new { message = $"The connection or personal credential for {target.Name} changed. Refresh the connections and try again." });
        if (!await _db.EnvironmentAllowedAsync(target, WorkspacePermission.ManageConnections))
          return StatusCode(StatusCodes.Status403Forbidden, new { message = $"You do not have permission to manage {target.Name}." });
      }

      // Appearance changes should not invalidate reviewed credential bindings.
      foreach (var change in changes) {
        var color = ConnectionMetadata.Color(change.HeaderColor);
        if (scoped) editable[change.TargetId].HeaderColor = color;
        else targets[change.TargetId].HeaderColor = color;
      }
      try { await _db.SaveChangesAsync(); }
      catch (DbUpdateConcurrencyException) {
        return Conflict(new { message = "A selected connection or credential changed. Refresh the connections and try again." });
      }
      await PopulateContextsAsync(targets.Values);
      var grants = await BackgroundGrantsAsync(ids);
      await transaction.CommitAsync();
      return Ok(targets.Values.Select(target => ToView(target, grants.GetValueOrDefault(target.Id))));
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, [FromQuery] string? revision = null) {
      var target = await _db.Targets.FindAsync(id);
      if (target is null) return NotFound();
      if (_db.ActiveWorkspace is not null && target.Revision != revision) return Conflict(new { message = "This connection changed. Refresh it before deleting." });
      if (await _db.SchemaPollingTasks.AnyAsync(t => t.TargetId == id))
        return Conflict(new { message = "Remove this connection's Git Sync tasks before deleting it." });
      if(await _db.CloneJobs.AnyAsync(j=>j.ActiveDestinationKey!=null && (j.DestinationTargetId==id || (j.Status=="Queued" || j.Status=="Running") && j.SourceTargetId==id)))
        return Conflict(new{message="Finish sandbox copying and cleanup before deleting its connection."});
      if((await _db.DriftPolicies.AsNoTracking().Where(p=>p.Enabled).ToArrayAsync()).Any(p=>DriftPolicies.Read(p).TargetIds.Contains(id)))return Conflict(new{message="Update or disable drift policies before deleting their connection."});
      if (await _db.Deployments.AnyAsync(d => d.TargetIds.Contains(id) &&
          (d.Status == DeploymentStatuses.PendingApproval || d.Status == DeploymentStatuses.Blocked || d.Status == DeploymentStatuses.Observing || d.Status == DeploymentStatuses.AwaitingRelease || d.Status == DeploymentStatuses.Scheduled ||
           d.Status == DeploymentStatuses.Queued || d.Status == DeploymentStatuses.Running || d.Status == DeploymentStatuses.NeedsReconciliation || d.ReconciledAtUtc == null && (d.Status == DeploymentStatuses.PartiallyApplied || d.Status == DeploymentStatuses.RollbackFailed))))
        return Conflict(new { message = "This connection is used by an unfinished deployment or pipeline stage. Finish or reject it before deleting the connection." });
      // Audit rows and schema snapshots retain their own names and IDs.
      _db.Targets.Remove(target);
      _db.ConnectionProfiles.RemoveRange(await _db.ConnectionProfiles.Where(p => p.TargetId == id).ToListAsync());
      await _db.SaveChangesAsync();
      return NoContent();
    }

    private const string ServerAliasMessage = "Use a server name of 100 characters or fewer, without control characters.";

    private static TargetView ToView(Target t, bool? allowBackgroundUse = null) =>
      new(t.Id, t.Name, t.Tags, "********", t.WorkspaceId, t.Revision, t.Folder, t.Environment, t.Description, allowBackgroundUse, t.ConnectionContext, t.EditableConnectionContext);

    private async Task PopulateContextsAsync(IEnumerable<Target> targets) {
      var list = targets.ToArray(); var ids = list.Select(t => t.Id).ToArray();
      var profiles = await _db.ConnectionProfiles.Where(p => ids.Contains(p.TargetId)).OrderBy(p => p.IsService).ThenBy(p => p.Id).ToListAsync();
      foreach (var target in list) {
        var editable = profiles.FirstOrDefault(p => p.TargetId == target.Id && p.OwnerUserId == _db.ActorUserId && !p.IsService);
        target.EditableConnectionContext = _db.ActiveWorkspace is null ? new(target.Id, null, target.Server, target.Database, target.HeaderColor, target.ServerAlias)
          : editable is null ? null : new(editable.Id, editable.Name, editable.Server, editable.Database, editable.HeaderColor, editable.ServerAlias);
        var profile = profiles.FirstOrDefault(p => p.TargetId == target.Id && _db.Compatible(p, false, false)
          && (!_db.SelectedProfiles.TryGetValue(target.Id, out var selected) || p.Id == selected));
        // Existing/imported entries can acquire endpoint labels without opening
        // a SQL connection or changing their reviewed credential revision.
        if (profile is not null && profile.Server is null) {
          var endpoint = ParseStored(profile.EncryptedSecret);
          profile.Server = endpoint.Server; profile.Database = endpoint.Database;
        }
        if (_db.ActiveWorkspace is null && target.Server is null) {
          var endpoint = ParseStored(target.EncryptedConnectionString);
          target.Server = endpoint.Server; target.Database = endpoint.Database;
        }
        target.ConnectionContext = _db.ActiveWorkspace is null
          ? new(target.Id, null, target.Server, target.Database, target.HeaderColor, target.ServerAlias)
          : profile is null ? null : new(profile.Id, profile.Name, profile.Server, profile.Database, profile.HeaderColor, profile.ServerAlias);
      }
    }
    private (string? Server, string? Database) ParseStored(string encrypted) {
      try { return ConnectionMetadata.Parse(_crypto.Decrypt(encrypted)); }
      catch (SecretDecryptionException) { return (null, null); }
    }

    // Whether the caller's own credential may run background deployments and schedules. It is
    // deliberately the same profile Update() edits, so the edit form shows what Save will change.
    // A target with no entry has no personal credential for the caller (or the context is unscoped).
    private async Task<Dictionary<Guid, bool?>> BackgroundGrantsAsync(IEnumerable<Guid> targetIds) {
      if (_db.ActiveWorkspace is null) return new();
      var ids = targetIds.ToArray();
      var profiles = await _db.ConnectionProfiles.Where(p => ids.Contains(p.TargetId) && p.OwnerUserId == _db.ActorUserId && !p.IsService)
        .OrderBy(p => p.Id).ToListAsync();
      return profiles.GroupBy(p => p.TargetId).ToDictionary(g => g.Key, g => (bool?)g.First().AllowBackgroundUse);
    }
    private static string[] NormalizeTags(string[]? tags) => (tags ?? Array.Empty<string>())
      .Where(tag => !string.IsNullOrWhiteSpace(tag)).Select(tag => tag.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    // Single guarded SELECTs retain read access. All other scripts require
    // existing write permissions and a compatible ReadWrite credential.
    [HttpPost("{id:guid}/query")]
    public async Task<IActionResult> Query(Guid id, [FromBody] RunQueryDto dto) {
      if (string.IsNullOrWhiteSpace(dto.Sql)) return BadRequest(new { message = "Enter SQL." });
      var readOnly = ReadOnlySqlGuard.IsSingleQuery(dto.Sql);

      var target = await _db.Targets.FindAsync(id);
      if (target == null) return NotFound();

      var conn = await _db.ConnectionAsync(target, _crypto, purpose: readOnly ? "Read" : "Write", profileId: dto.ProfileId);
      try {
        var result = readOnly
          ? await _sql.ExecuteReadOnlyQueryWithOutcomeAsync(conn, dto.Sql, ct: HttpContext?.RequestAborted ?? default)
          : await _sql.ExecuteQueryScriptAsync(conn, dto.Sql, ct: HttpContext?.RequestAborted ?? default);
        if (readOnly && result.Error is not null) return BadRequest(new { message = result.Error, batches = result.Batches });
        return Ok(QueryResultView.FromScript(result));
      } catch (Exception ex) {
        return BadRequest(new { message = ex.Message });
      }
    }

    [HttpPost("{id:guid}/test")]
    public async Task<IActionResult> Test(Guid id, [FromQuery] Guid? profileId = null) {
      var target = await _db.Targets.SingleOrDefaultAsync(t => t.Id == id);
      if (target is null) return NotFound();
      try {
        await using var connection = new Microsoft.Data.SqlClient.SqlConnection(await _db.ConnectionAsync(target, _crypto, profileId: profileId));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await connection.OpenAsync(timeout.Token);
        if (_db.ActiveWorkspace is not null && target.ConnectionContext is { } context) {
          var tested = await _db.ConnectionProfiles.SingleAsync(p => p.Id == context.EntryId);
          tested.LastSuccessfulTestAtUtc = DateTime.UtcNow; await _db.SaveChangesAsync();
        }
        return Ok(new { succeeded = true, server = connection.DataSource, database = connection.Database });
      } catch { return BadRequest(new { message = "Connection test failed. Check the endpoint, credentials, network, and database permissions." }); }
    }
  }
}
