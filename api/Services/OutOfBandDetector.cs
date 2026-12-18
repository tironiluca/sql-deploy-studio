using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;

namespace SqlDeploy.Api.Services;

// Decides whether a schema change seen by Git Sync could have come from SQL
// Deploy itself. A poll that finds changes is "out of band" when no Apply or
// Rollback touched that target during the stretch between the previous poll and
// this one - meaning somebody changed the database by hand or through another tool.
public static class OutOfBandDetector
{
    // Deployments and polls run on different clocks and a poll takes a moment,
    // so the window is widened a little on both sides rather than risk a false alarm.
    public static readonly TimeSpan Slack = TimeSpan.FromMinutes(2);

    // Each activity is when one SQL Deploy Apply/Rollback started and finished on
    // the target; a null finish means it is still running.
    public static bool OverlapsDeployment(IEnumerable<(DateTime Start, DateTime? Finish)> activity, DateTime windowStartUtc, DateTime windowEndUtc)
        => activity.Any(a => a.Start <= windowEndUtc + Slack && (a.Finish ?? DateTime.MaxValue) >= windowStartUtc - Slack);

    // True only when the caller can prove the window: a previous completed poll
    // exists, and no real deployment on the target overlaps it.
    public static async Task<bool> IsOutOfBandAsync(AppDbContext db, Guid targetId, Guid taskId, DateTime captureStartedUtc, CancellationToken ct)
    {
        var previous = await db.SchemaPollingRuns.AsNoTracking()
            .Where(r => r.TaskId == taskId && r.StartedAtUtc < captureStartedUtc && (r.Status == "Published" || r.Status == "NoChange"))
            .OrderByDescending(r => r.StartedAtUtc).Select(r => (DateTime?)r.StartedAtUtc).FirstOrDefaultAsync(ct);
        if (previous is null) return false;

        var windowStart = previous.Value;
        var rows = await (from s in db.DeploymentTargetStatuses.AsNoTracking()
                          join d in db.Deployments.AsNoTracking() on s.DeploymentId equals d.Id
                          where s.TargetId == targetId && s.StartedAt != null
                                && (d.Mode == DeployMode.Apply || d.Mode == DeployMode.Rollback)
                                && s.StartedAt <= captureStartedUtc.Add(Slack)
                                && (s.FinishedAt == null || s.FinishedAt >= windowStart.Subtract(Slack))
                          select new { Start = s.StartedAt!.Value, s.FinishedAt }).ToListAsync(ct);
        return !OverlapsDeployment(rows.Select(r => (r.Start, r.FinishedAt)), windowStart, captureStartedUtc);
    }
}
