using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;

namespace SqlDeploy.Api.Controllers {
  [ApiController]
  [Route("api/queries")]
  public class QueriesController : ControllerBase {
    private readonly AppDbContext _db;
    private readonly CryptoService _crypto;
    private readonly SqlExecutor _sql;

    public QueriesController(AppDbContext db, CryptoService crypto, SqlExecutor sql) {
      _db = db; _crypto = crypto; _sql = sql;
    }

    // Each selected connection gets its own SQL connection and command. The
    // tasks are deliberately awaited together so a slow connection never
    // serializes the rest of the query batch; an individual failure is
    // returned next to that connection instead of discarding other results.
    [HttpPost]
    public async Task<IActionResult> Run([FromBody] RunQueriesDto dto) {
      var ct = HttpContext?.RequestAborted ?? default;
      ct.ThrowIfCancellationRequested();
      if (string.IsNullOrWhiteSpace(dto.Sql)) return BadRequest(new { message = "Enter a query." });
      var ids = (dto.TargetIds ?? Array.Empty<Guid>()).Distinct().ToArray();
      if (ids.Length == 0) return BadRequest(new { message = "Select at least one available connection." });
      if (dto.Compare && ids.Length < 2) return BadRequest(new { message = "Select at least two different connections to compare." });

      var targets = await _db.Targets.Where(t => ids.Contains(t.Id)).ToListAsync(ct);
      var engine = targets.FirstOrDefault()?.Engine ?? DatabaseEngines.SqlServer;
      if (targets.Any(t => t.Engine != engine)) return BadRequest(new { message = "Select connections for a single database engine." });
      var sql = dto.Sql;
      BoundSqlParameter[] parameters = [];
      try {
        (sql, parameters) = engine == DatabaseEngines.SqlServer
          ? QuerySqlParameters.Bind(dto.Sql, dto.ParameterDefinitions ?? [], dto.Parameters)
          : NativeSql.Bind(engine, dto.Sql, dto.ParameterDefinitions ?? [], dto.Parameters);
      } catch (InvalidOperationException ex) { return BadRequest(new { message = ex.Message }); }
      var query = new InteractiveQuery(engine, sql, parameters, dto.Compare);
      if (engine != DatabaseEngines.SqlServer && dto.Compare && !query.ReadOnly)
        return BadRequest(new { message = "Use one simple SELECT without comments, locking clauses or custom functions for native comparison." });
      if (dto.Compare && !query.ReadOnly) return BadRequest(new { message = "Compare mode requires a single read-only SELECT statement (a WITH CTE is supported)." });
      if (targets.Count != ids.Length) return NotFound(new { message = "One or more connections are unavailable." });
      var connections = new Dictionary<Guid, string>();
      foreach (var target in targets) {
        ct.ThrowIfCancellationRequested();
        connections[target.Id] = await _db.InteractiveConnectionAsync(target, _crypto,
          purpose: query.Purpose,
          profileId: dto.ProfileSelections?.TryGetValue(target.Id, out var selected) == true ? selected : null, ct: ct);
      }
      var byId = targets.ToDictionary(t => t.Id);
      async Task<QueryTargetResultView[]> Execute(Func<QueryExecutionEvent, Task>? report = null) {
        var work = ids.Select(async id => {
          ct.ThrowIfCancellationRequested();
          if (!byId.TryGetValue(id, out var target))
            return new QueryTargetResultView(id, "Unknown connection", null, "Connection was not found.");

          QueryTargetResultView result;
          Func<SqlBatchOutcome, Task>? batchCompleted = report is null ? null : batch => report(new("batch", target.Id, target.Name, Batch:batch));
          try {
            var script = await query.ExecuteAsync(_sql, connections[target.Id], ct, batchCompleted);
            result = new(target.Id, target.Name, QueryResultView.FromScript(script), script.Error, target.ConnectionContext);
          } catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw;
          } catch (Exception ex) {
            ct.ThrowIfCancellationRequested();
            result = new(target.Id, target.Name, null, engine == DatabaseEngines.SqlServer ? ex.Message : NativeQuery.Failure, target.ConnectionContext);
          }
          ct.ThrowIfCancellationRequested();
          if (report is not null) await report(new("target", Result:result));
          return result;
        });

        var results = await Task.WhenAll(work);
        ct.ThrowIfCancellationRequested();
        if (dto.RecordHistory && _db.ActorUserId.HasValue) {
          _db.QueryHistory.Add(new QueryHistoryEntry { OwnerUserId = _db.ActorUserId.Value, Sql = dto.Sql,
            Parameters = dto.ParameterDefinitions ?? [],
            ProfileBindingsJson = System.Text.Json.JsonSerializer.Serialize(targets.Select(t => new { t.Id, t.ConnectionContext })),
            TargetIdsJson = System.Text.Json.JsonSerializer.Serialize(ids), FailedTargets = results.Count(r => r.Error is not null) });
          await _db.SaveChangesAsync(ct);
          var expired = await _db.QueryHistory.OrderByDescending(h => h.ExecutedAtUtc).Skip(100).ToListAsync(ct);
          _db.QueryHistory.RemoveRange(expired); await _db.SaveChangesAsync(ct);
        }
        return results;
      }
      if (HttpContext is not null && Request.GetTypedHeaders().Accept?.Any(header => header.MediaType.Value == QueryEventStreamResult.ContentType) == true)
        return new QueryEventStreamResult(report => Execute(report));
      return Ok(await Execute());
    }
  }
}
