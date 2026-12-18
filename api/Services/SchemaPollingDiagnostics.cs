using System.Reflection;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;

namespace SqlDeploy.Api.Services;

internal static class SchemaPollingDiagnostics
{
    private const int TaskLimit = 500;
    private const int DetailLimit = 25;
    private const int StorageEntryLimit = 50_000;
    private static readonly string? BuildVersion = typeof(SchemaPollingDiagnostics).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

    public static async Task<object> ReadRunsAsync(AppDbContext db, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var since = now.AddHours(-24);
        var taskQuery = from task in db.SchemaPollingTasks.AsNoTracking()
                        join target in db.Targets.AsNoTracking() on task.TargetId equals target.Id
                        select new { task.Id, task.Enabled, target.Environment };
        var visibleEnvironments = new HashSet<string?>(StringComparer.Ordinal);
        foreach (var environment in await taskQuery.Select(task => task.Environment).Distinct().ToArrayAsync(ct))
            if (await EnvironmentVisibility.EnvironmentAsync(db, environment, WorkspacePermission.Query, ct))
                visibleEnvironments.Add(environment);

        var targetScopes = visibleEnvironments.OfType<string>().ToArray();
        var tasks = await taskQuery.Where(task => targetScopes.Contains(task.Environment))
            .OrderBy(task => task.Id).Take(TaskLimit + 1).ToArrayAsync(ct);
        var visibleTasks = tasks.Take(TaskLimit).ToArray();
        var taskIds = visibleTasks.Select(task => task.Id).ToArray();
        var runs = db.SchemaPollingRuns.AsNoTracking().Where(run => taskIds.Contains(run.TaskId)
            && (SchemaPollingWorker.ActiveStatuses.Contains(run.Status) || run.FinishedAtUtc >= since));
        var runEnvironments = new List<string?>();
        foreach (var environment in await runs.Select(run => run.SourceEnvironment).Distinct().ToArrayAsync(ct))
            if (visibleEnvironments.Contains(environment) || await EnvironmentVisibility.EnvironmentAsync(db, environment, WorkspacePermission.Query, ct))
                runEnvironments.Add(environment);
        var includeUnknown = runEnvironments.Contains(null);
        var scopes = runEnvironments.OfType<string>().ToArray();
        var visibleRuns = runs.Where(run => (run.SourceEnvironment == null && includeUnknown) || scopes.Contains(run.SourceEnvironment!));

        var status = await visibleRuns.GroupBy(run => run.Status)
            .Select(group => new { Status = group.Key, Count = group.Count(), OldestStarted = group.Min(run => run.StartedAtUtc),
                LastFinished = group.Max(run => run.FinishedAtUtc) }).ToArrayAsync(ct);
        var details = await visibleRuns.Where(run => SchemaPollingWorker.ActiveStatuses.Contains(run.Status) || run.Status == "Failed")
            .OrderBy(run => run.FinishedAtUtc != null).ThenBy(run => run.StartedAtUtc).ThenBy(run => run.Id)
            .Select(run => new { run.Id, run.TaskId, run.Status, run.StartedAtUtc, run.FinishedAtUtc, run.RetryAtUtc,
                run.AttemptCount, run.CaptureAttemptCount, run.Error })
            .Take(DetailLimit + 1).ToArrayAsync(ct);
        var lastPublication = await visibleRuns.Where(run => run.Status == "Published")
            .OrderByDescending(run => run.FinishedAtUtc).ThenBy(run => run.Id)
            .Select(run => new { run.Id, run.TaskId, run.CommitHash, run.FinishedAtUtc }).FirstOrDefaultAsync(ct);

        return new
        {
            workspaceId = db.ActiveWorkspace, checkedAtUtc = now, windowStartUtc = since,
            enabledTaskCount = visibleTasks.Count(task => task.Enabled),
            runCounts = status.OrderBy(row => row.Status).Select(row => new
            {
                row.Status, row.Count, oldestStartedAtUtc = Utc(row.OldestStarted), lastFinishedAtUtc = Utc(row.LastFinished)
            }),
            activeAndFailed = details.Take(DetailLimit).Select(run => new
            {
                run.Id, run.TaskId, run.Status, startedAtUtc = Utc(run.StartedAtUtc), finishedAtUtc = Utc(run.FinishedAtUtc),
                retryAtUtc = Utc(run.RetryAtUtc), run.AttemptCount, run.CaptureAttemptCount, issue = Issue(run.Error)
            }),
            lastPublication = lastPublication is null ? null : new
            {
                lastPublication.Id, lastPublication.TaskId, lastPublication.CommitHash, finishedAtUtc = Utc(lastPublication.FinishedAtUtc)
            },
            truncated = new { tasks = tasks.Length > TaskLimit, details = details.Length > DetailLimit }
        };
    }

    public static object ReadCheckoutStorage(IConfiguration configuration, CancellationToken ct)
    {
        var root = configuration[SchemaGitCheckout.DirectoryKey];
        var started = DateTime.UtcNow;
        var totals = new Dictionary<string, StorageUsage>(StringComparer.Ordinal)
        {
            ["legacy"] = new(), ["managed"] = new(), ["incompleteLayout"] = new()
        };
        var entriesExamined = 0;
        var partial = false;
        var available = false;
        try
        {
            available = !string.IsNullOrWhiteSpace(root) && Directory.Exists(root)
                && (File.GetAttributes(root) & FileAttributes.ReparsePoint) == 0;
            if (available)
            {
                foreach (var folder in Directory.EnumerateDirectories(root!))
                {
                    ct.ThrowIfCancellationRequested();
                    if (entriesExamined == StorageEntryLimit) { partial = true; break; }
                    entriesExamined++;
                    if (!SchemaGitCheckout.IsCheckoutName(Path.GetFileName(folder))) continue;
                    try
                    {
                        if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0) continue;
                        var layout = File.Exists(Path.Combine(folder, SchemaGitCheckout.LeaseFile)) ? "managed"
                            : Directory.Exists(Path.Combine(folder, ".git")) ? "legacy" : "incompleteLayout";
                        var usage = totals[layout];
                        usage.Folders++;
                        var directories = new Stack<string>();
                        directories.Push(folder);
                        while (directories.TryPop(out var directory) && entriesExamined < StorageEntryLimit)
                        {
                            foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
                            {
                                ct.ThrowIfCancellationRequested();
                                if (entriesExamined == StorageEntryLimit) break;
                                entriesExamined++;
                                var attributes = File.GetAttributes(entry);
                                if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                                if ((attributes & FileAttributes.Directory) != 0) directories.Push(entry);
                                else usage.Bytes += new FileInfo(entry).Length;
                            }
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { partial = true; }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { partial = true; }

        return new { buildVersion = BuildVersion, checkedAtUtc = started, available, checkouts = totals,
            entriesExamined, partial = partial || entriesExamined == StorageEntryLimit };
    }

    private static DateTime? Utc(DateTime? value) => value is { } date ? DateTime.SpecifyKind(date, DateTimeKind.Utc) : null;

    private static string? Issue(string? error)
    {
        if (string.IsNullOrWhiteSpace(error)) return null;
        if (error.StartsWith("Git fetch failed", StringComparison.OrdinalIgnoreCase)) return "git_fetch_failed";
        if (error.StartsWith("Git push failed", StringComparison.OrdinalIgnoreCase)) return "git_push_failed";
        if (error.StartsWith("Git executable", StringComparison.OrdinalIgnoreCase)) return "git_unavailable";
        if (error.StartsWith("Remote schema path changed", StringComparison.OrdinalIgnoreCase)) return "remote_schema_changed";
        return "other";
    }

    private sealed class StorageUsage
    {
        public int Folders { get; set; }
        public long Bytes { get; set; }
    }
}
