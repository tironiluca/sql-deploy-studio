using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;

namespace SqlDeploy.Api.Controllers;

[ApiController,Route("api/deployments/{deploymentId:guid}/log-replay")]
public sealed class LogReplayController(AppDbContext db) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Get(Guid deploymentId,long after=0,int limit=500,CancellationToken ct=default)
    {
        if(after<0 || limit is <1 or >500)return BadRequest();
        var deployment=await db.Deployments.AsNoTracking().SingleOrDefaultAsync(d=>d.Id==deploymentId,ct);if(deployment is null)return NotFound();
        var (visible,allVisible)=await LogVisibility.ResolveAsync(db,deployment,ct);
        var query=from cursor in db.DeploymentLogCursors.AsNoTracking()
                  join log in db.DeploymentLogs.AsNoTracking() on cursor.DeploymentLogId equals log.Id
                  where cursor.DeploymentId==deploymentId && cursor.Id>after && (visible.Contains(log.TargetId) || log.TargetId==Guid.Empty && allVisible)
                  orderby cursor.Id select new{cursor=cursor.Id,log.Id,log.TargetId,log.Level,log.Message,log.Timestamp};
        var page=await query.Take(limit+1).ToArrayAsync(ct);var entries=page.Take(limit).ToArray();
        return Ok(new{entries=entries.Select(e=>new{e.cursor,e.Id,e.TargetId,e.Level,e.Message,timestamp=DateTime.SpecifyKind(e.Timestamp,DateTimeKind.Utc)}),nextCursor=entries.LastOrDefault()?.cursor ?? after,hasMore=page.Length>limit,coverage="Retained authorized entries only. Retention and bounded SQL output can omit original output."});
    }
}
