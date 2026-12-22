using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;

namespace SqlDeploy.Api.Services;

public sealed record CreateSchemaPollingTaskDto(Guid TargetId, int PollIntervalMinutes, string RepositoryUrl, string Branch, string? PersonalAccessToken, bool Enabled, string? Alias, Guid? CredentialSourceTaskId = null, SchemaPollingOptions? Options = null, Guid? RepositoryCredentialId = null, Guid? ProfileId = null);
public sealed record UpdateSchemaPollingTaskDto(int PollIntervalMinutes, string RepositoryUrl, string Branch, string? PersonalAccessToken, bool Enabled, string? Alias, SchemaPollingOptions? Options = null, Guid? ProfileId = null);
public sealed record BulkUpdateSchemaPollingTasksDto(Guid[] TaskIds, int? PollIntervalMinutes = null, bool? Enabled = null,
    string[]? ObjectTypes = null, SchemaCompareOptions? Comparison = null, bool? IgnoreDefaultConstraintNames = null);
public sealed record SchemaPollingTaskView(Guid Id, Guid TargetId, int PollIntervalMinutes, string RepositoryUrl, string Branch, string CreatedBy, bool Enabled, DateTime NextDueAtUtc, DateTime CreatedAtUtc, DateTime UpdatedAtUtc, string? Alias, SchemaPollingOptions? Options = null);
public sealed record SchemaPollingRunView(Guid Id, Guid TaskId, DateTime ScheduledAtUtc, DateTime StartedAtUtc, DateTime? FinishedAtUtc, string Status, int ObjectCount, int AddedCount, int ChangedCount, int RemovedCount, int AttemptCount, DateTime? RetryAtUtc, string? CommitHash, string? Error, bool OutOfBand = false, string? BaselineRevision = null, int CaptureAttemptCount = 0);
public sealed record RunSchemaPollingTasksDto(Guid[] TaskIds);
public sealed record SchemaPollingStartResult(Guid TaskId, Guid? RunId, int StatusCode, string? Error = null);
public sealed record SchemaPollingQueueItem(Guid Id, Guid TaskId, string TaskName, string ConnectionName, string Branch, string Status,
    DateTime StartedAtUtc, DateTime? RetryAtUtc, int CaptureAttemptCount, int AttemptCount, string? Error);
// New tasks can supply a fresh PAT or reuse a saved task's repository and PAT.
// Branch discovery never persists credentials or returns them to the browser.
public sealed record DiscoverSchemaPollingBranchesDto(string RepositoryUrl, string? PersonalAccessToken, Guid? CredentialSourceTaskId = null, Guid? RepositoryCredentialId = null);
// Used to re-discover branches for an existing task from the edit form: reuses
// the task's stored, encrypted token so the caller doesn't have to re-enter a
// PAT it already saved. RepositoryUrl is optional so a not-yet-saved edit to
// that field can be previewed too; it falls back to the task's saved URL.
public sealed record DiscoverSchemaPollingBranchesForTaskDto(string? RepositoryUrl);
public sealed record SchemaPollingBranchesView(string[] Branches);

internal sealed record TrackedSchemaObject(string Key, string File, string Sha256, string Script, SchemaStructure? Structure = null, SchemaCompareOptions? Comparison = null);
internal sealed record TrackedSchemaManifest(int Version, IReadOnlyList<ManifestEntry> Objects, string? Scope = null, Guid? TaskId = null, string? Exporter = null);
internal sealed record ManifestEntry(string Key, string File, string Sha256, SchemaStructure? Structure = null);
internal sealed record SchemaStructure(int Version, IReadOnlyList<SchemaSnapshotColumn>? Columns,
    IReadOnlyList<string>? Keys, IReadOnlyList<string>? Checks, IReadOnlyList<string>? ForeignKeys, IReadOnlyList<string>? Indexes);

internal static class SchemaPollingFiles
{
    public const string Exporter = "in-process-v3";
    public static string ScopeFor(string? json) => json is null ? Scope : string.Join(",", SchemaPollingOptions.Read(json).ObjectTypes!.Order(StringComparer.Ordinal));
    public static string Scope => string.Join(",", SchemaCompareService.SupportedObjectTypes.Order(StringComparer.Ordinal));
    public static string FileName(string key) => ObjectFileName(key, ".");
    internal static string UnderscoreFileName(string key) => ObjectFileName(key, "__");

    private static string ObjectFileName(string key, string separator)
    {
        var parts = key.Split('|', 3);
        if (parts.Length != 3 || !SchemaCompareService.SupportedObjectTypes.Contains(parts[0]))
            throw new InvalidOperationException("Schema object key is invalid.");
        var name = string.IsNullOrEmpty(parts[1]) ? Component(parts[2]) : $"{Component(parts[1])}{separator}{Component(parts[2])}";
        return $"{parts[0]}/{name}.sql";
    }

    public static string ConnectionPath(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new InvalidOperationException("Registered connection name is empty.");
        return "schemas/" + Component(name);
    }

    // Encode unsafe characters rather than replacing or truncating them, so
    // distinct names stay distinct without a hash suffix.
    private static string Component(string name)
    {
        if (name.Length == 0) throw new InvalidOperationException("Schema object name is empty.");
        var result = new StringBuilder();
        for (var i = 0; i < name.Length; i++)
        {
            var ch = name[i];
            if (char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' || ((ch is '.' or ' ') && i < name.Length - 1)) result.Append(ch);
            else result.Append('~').Append(((int)ch).ToString("X4"));
        }
        var value = result.ToString();
        var stem = value.Split('.')[0];
        if (stem.Equals("CON", StringComparison.OrdinalIgnoreCase) || stem.Equals("PRN", StringComparison.OrdinalIgnoreCase)
            || stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) || stem.Equals("NUL", StringComparison.OrdinalIgnoreCase)
            || (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) && stem[3] is >= '1' and <= '9'))
            value = "~" + value;
        return value;
    }

    internal static string LegacyFileName(string key)
    {
        var parts = key.Split('|', 3);
        if (parts.Length != 3) throw new InvalidOperationException("Schema object key is invalid.");
        var readable = string.Join("__", parts.Select(part => string.IsNullOrEmpty(part) ? "root" : new string(part.Select(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_' or '.' ? ch : '_').Take(72).ToArray())));
        var suffix = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant()[..12];
        return $"{readable}-{suffix}.sql";
    }
}

public sealed class SchemaPollingWorker : BackgroundService
{
    internal static readonly string[] CancellableStatuses = ["Capturing", "CaptureRetry", "Pending", "Publishing"];
    internal static readonly string[] ActiveStatuses = [.. CancellableStatuses, "Pushing"];
    private readonly IDbContextFactory<AppDbContext> _factory;
    private readonly CryptoService _crypto;
    private readonly IConfiguration _configuration;
    private readonly ILogger<SchemaPollingWorker> _logger;
    private readonly SemaphoreSlim _captureLimit;
    private readonly Func<SchemaPollingTask, CancellationToken, Task<IReadOnlyCollection<SchemaSnapshotObject>>> _capture;
    // Claims and publications in this process must use the same gate, including
    // requests arriving through the controller. Shared claims, when enabled,
    // extend each gate to the other processes on the same metadata store.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, SemaphoreSlim> _taskGates = new();
    private readonly Dictionary<Guid, CancellationTokenSource> _attempts = new();

    private readonly INotificationService? _notifications;
    private readonly WorkClaims _claims;

    public SchemaPollingWorker(IDbContextFactory<AppDbContext> factory, CryptoService crypto, IConfiguration configuration, ILogger<SchemaPollingWorker> logger, INotificationService? notifications = null, WorkClaims? claims = null)
        : this(factory, crypto, configuration, logger, (task, ct) => CaptureTargetAsync(factory, crypto, task, ct), notifications, claims)
    {
    }

    internal SchemaPollingWorker(IDbContextFactory<AppDbContext> factory, CryptoService crypto, IConfiguration configuration, ILogger<SchemaPollingWorker> logger,
        Func<SchemaPollingTask, CancellationToken, Task<IReadOnlyCollection<SchemaSnapshotObject>>> capture, INotificationService? notifications = null, WorkClaims? claims = null)
    {
        _claims = claims ?? WorkClaims.Disabled;
        _factory = factory; _crypto = crypto; _configuration = configuration; _logger = logger; _capture = capture; _notifications = notifications;
        _captureLimit = new SemaphoreSlim(Math.Clamp(configuration.GetValue("SchemaPolling:MaxConcurrentCaptures", 2), 1, 16));
    }

    // A short claim covers each check-then-write on a task; a run claim lasts as
    // long as one process captures or publishes that run.
    private static string TaskResource(Guid taskId) => "poll-task/" + taskId.ToString("N");
    private static string RunResource(Guid runId) => "poll-run/" + runId.ToString("N");

    private static async Task<IReadOnlyCollection<SchemaSnapshotObject>> CaptureTargetAsync(
        IDbContextFactory<AppDbContext> factory, CryptoService crypto, SchemaPollingTask task, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await ExecutionAccess.ApplyAsync(db, task.WorkspaceId, task.ActorUserId, WorkspacePermission.Query);
        var target = (await ExecutionAccess.TargetsAsync(db, [task.TargetId], task.ProfileBindingsJson, false,crypto,allowNative:true)).Single();
        var connection = crypto.Decrypt(target.EncryptedConnectionString);
        var types = SchemaPollingOptions.Read(task.OptionsJson).ObjectTypes;
        var objects = target.Engine == DatabaseEngines.SqlServer
            ? await SchemaCompareService.CaptureEverythingAsync(connection, types, ct)
            : await NativeSchema.CaptureAsync(target.Engine, connection, types, ct);
        return objects.Values.ToArray();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        SchemaGitCheckout.CleanAbandoned(_configuration, _logger);
        await RecoverAsync(stoppingToken);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (_claims.Shared) await RecoverAbandonedAsync(stoppingToken);
                await ProcessRetriesAsync(stoppingToken);
                await ProcessDueTasksAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { _logger.LogError("Schema polling cycle failed ({ErrorType})", ex.GetType().Name); }
            await Task.Delay(TimeSpan.FromMinutes(1), stoppingToken);
        }
    }

    internal async Task RecoverAsync(CancellationToken ct)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        var now = DateTime.UtcNow;
        // Also recover captures stranded as Failed by the old retry limit. And
        // end the backoff of runs still waiting on one: a restart is how a host
        // fix (installing Git, correcting its path) gets applied, and otherwise
        // the run keeps looking stuck for up to an hour after the fix.
        // With shared claims another live process may own the active runs, so
        // those are recovered only once their claim is free.
        var shared = _claims.Shared;
        var interrupted = await db.SchemaPollingRuns.Where(r => (!shared && (r.Status == "Capturing" || r.Status == "Publishing" || r.Status == "Pushing"))
            || (r.Status == "Failed" && r.CaptureJson != null)
            || (r.Status == "Pending" && r.RetryAtUtc > now)).ToListAsync(ct);
        foreach (var run in interrupted) Recover(run, now);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) when (shared) { /* Another process moved a run first; the next cycle re-reads it. */ }
        if (shared) await RecoverAbandonedAsync(ct);
    }

    private void Recover(SchemaPollingRun run, DateTime now)
    {
        if (run.Status == "Pending") run.RetryAtUtc = now;
        else if (run.CaptureJson is not null) { run.Status = "Pending"; run.RetryAtUtc = now; run.FinishedAtUtc = null; }
        else { run.Status = run.CaptureAttemptCount < MaxCaptureAttempts ? "CaptureRetry" : "Failed"; run.Error = "Worker restarted before the database capture completed."; run.FinishedAtUtc = run.Status == "Failed" ? now : null; run.RetryAtUtc = run.Status == "CaptureRetry" ? now : null; }
        if (run.Status == "Failed") ClearCapture(run);
    }

    // Finds runs whose owner died or lost its lease. Taking the run claim proves
    // that no live process still holds it, and changes the token its owner used.
    internal async Task RecoverAbandonedAsync(CancellationToken ct)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        var active = await db.SchemaPollingRuns.AsNoTracking().Where(r => r.Status == "Capturing" || r.Status == "Publishing" || r.Status == "Pushing")
            .Select(r => r.Id).ToListAsync(ct);
        foreach (var id in active)
        {
            await using var claim = await _claims.TryAcquireAsync(RunResource(id), 1, ct);
            if (claim is null) continue;
            await using var recovery = await _factory.CreateDbContextAsync(ct);
            await using var transaction = await recovery.Database.BeginTransactionAsync(ct);
            await claim.EnsureHeldAsync(recovery, ct);
            var run = await recovery.SchemaPollingRuns.SingleOrDefaultAsync(r => r.Id == id, ct);
            if (run?.Status is not ("Capturing" or "Publishing" or "Pushing")) continue;
            Recover(run, DateTime.UtcNow);
            run.ClaimToken = claim.Token;
            await recovery.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            _logger.LogWarning("Recovered schema run {RunId} from a process that no longer holds its claim", id);
        }
    }

    internal async Task ProcessDueTasksAsync(CancellationToken ct)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        var now = DateTime.UtcNow;
        var taskIds = await db.SchemaPollingTasks.Where(t => t.Enabled && t.NextDueAtUtc <= now)
            .OrderBy(t => t.NextDueAtUtc).Select(t => t.Id).Take(32).ToListAsync(ct);
        foreach (var taskId in taskIds)
        {
            if (await ClaimRunAsync(taskId, scheduled: true, ct) is { } claimed) _ = CaptureAndQueueAsync(taskId, claimed.RunId, claimed.Claim, ct);
        }
    }

    public async Task<Guid> RunNowAsync(Guid taskId, CancellationToken ct)
    {
        var (runId, claim) = await ClaimRunAsync(taskId, scheduled: false, ct)
            ?? throw new InvalidOperationException("A run for this task is already active.");
        _ = CaptureAndQueueAsync(taskId, runId, claim, CancellationToken.None);
        return runId;
    }

    // Cancellation must reach SQL and Git even while the publisher owns the task gate.
    // The database status is authoritative if the worker races the cancellation request.
    private sealed class Attempt : IDisposable
    {
        private readonly SchemaPollingWorker _worker;
        private readonly Guid _id;
        private readonly CancellationTokenSource _source;
        private readonly CancellationTokenSource? _watch;
        public CancellationToken Token => _source.Token;

        public Attempt(SchemaPollingWorker worker, Guid id, HeldClaim claim, CancellationToken ct)
        {
            _worker = worker;
            _id = id;
            _source = CancellationTokenSource.CreateLinkedTokenSource(ct, claim.Lost);
            lock (worker._attempts) worker._attempts[id] = _source;
            if (!worker._claims.Shared) return;
            _watch = new CancellationTokenSource();
            _ = WatchAsync(_watch.Token);
        }

        // Another process can only record a cancellation, not signal this one.
        private async Task WatchAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(1), ct);
                    await using var db = await _worker._factory.CreateDbContextAsync(ct);
                    if (!await db.SchemaPollingRuns.AnyAsync(r => r.Id == _id && r.Status == "Cancelled", ct)) continue;
                    _worker.Signal(_id);
                    return;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch (Exception ex) { _worker._logger.LogWarning("Could not check schema run {RunId} for cancellation ({ErrorType})", _id, ex.GetType().Name); }
            }
        }

        public void Dispose()
        {
            _watch?.Cancel();
            _watch?.Dispose();
            lock (_worker._attempts)
                if (_worker._attempts.GetValueOrDefault(_id) == _source) _worker._attempts.Remove(_id);
            _source.Dispose();
        }
    }

    private void Signal(Guid runId)
    {
        lock (_attempts)
            if (_attempts.TryGetValue(runId, out var source)) _ = source.CancelAsync();
    }

    internal async Task CancelRunAsync(Guid taskId, Guid runId, CancellationToken ct)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        var run = await db.SchemaPollingRuns.SingleOrDefaultAsync(r => r.TaskId == taskId && r.Id == runId, ct)
            ?? throw new KeyNotFoundException();
        if (!CancellableStatuses.Contains(run.Status))
            throw new InvalidOperationException(run.Status == "Pushing" ? "The Git push has already started." : "This run is no longer active.");
        run.Status = "Cancelled";
        run.FinishedAtUtc = DateTime.UtcNow;
        run.RetryAtUtc = null;
        run.Error = null;
        run.BaselineRevision = null;
        ClearCapture(run);
        await db.SaveChangesAsync(ct);
        Signal(runId);
    }

    internal async Task<Guid> RetryRunAsync(Guid taskId, Guid runId, CancellationToken ct)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        var runs = db.SchemaPollingRuns.Where(r => r.TaskId == taskId);
        var status = await runs.Where(r => r.Id == runId).Select(r => r.Status).SingleOrDefaultAsync(ct)
            ?? throw new KeyNotFoundException();
        // Terminal runs have discarded their snapshots. Preserve their history and
        // use the normal manual claim, including account checks and backlog limits.
        if (status is "Failed" or "Cancelled") return await RunNowAsync(taskId, ct);
        if (status is not ("CaptureRetry" or "Pending"))
            throw new InvalidOperationException("This run is not waiting to retry.");

        var gate = _taskGates.GetOrAdd(taskId, _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(0, ct)) throw new InvalidOperationException("A run for this task is already active.");
        try
        {
            await using var claim = await _claims.TryAcquireAsync(TaskResource(taskId), 1, ct)
                ?? throw new InvalidOperationException("A run for this task is already active.");
            if (await runs.AnyAsync(r => r.Status == "Capturing" || r.Status == "Publishing" || r.Status == "Pushing", ct))
                throw new InvalidOperationException("A run for this task is already active.");
            if (status == "Pending" && await runs.Where(r => r.CaptureJson != null)
                    .OrderBy(r => r.StartedAtUtc).ThenBy(r => r.Id).Select(r => r.Id).FirstOrDefaultAsync(ct) != runId)
                throw new InvalidOperationException("An earlier capture must be published or cancelled first.");
            // Keep the payload in the store. Only move the retry time if the run is still waiting.
            var now = DateTime.UtcNow;
            var updated = await runs.Where(r => r.Id == runId && r.Status == status &&
                    (r.Status == "CaptureRetry" || (r.AttemptCount > 0 && r.CaptureJson != null)))
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.RetryAtUtc, now), ct);
            if (updated == 0) throw new InvalidOperationException("This run is not waiting to retry.");
        }
        finally { gate.Release(); }
        _ = StartRetryAsync(taskId, runId, status == "CaptureRetry");
        return runId;
    }

    private async Task StartRetryAsync(Guid taskId, Guid runId, bool capture)
    {
        try
        {
            if (capture) await RetryCaptureAsync(runId, CancellationToken.None);
            else await PublishNextAsync(taskId, CancellationToken.None);
        }
        catch (Exception ex) { _logger.LogError("Could not start retry for schema run {RunId} ({ErrorType})", runId, ex.GetType().Name); }
    }

    // The caller owns the returned claim and passes it to CaptureAndQueueAsync.
    private async Task<(Guid RunId, HeldClaim Claim)?> ClaimRunAsync(Guid taskId, bool scheduled, CancellationToken ct)
    {
        var gate = _taskGates.GetOrAdd(taskId, _ => new SemaphoreSlim(1, 1));
        if (scheduled) await gate.WaitAsync(ct);
        else if (!await gate.WaitAsync(0, ct)) return null;
        try
        {
            // A busy task is skipped here: whoever holds it is claiming or publishing
            // it, and an unclaimed due time is picked up by the next cycle.
            await using var taskClaim = await _claims.TryAcquireAsync(TaskResource(taskId), 1, ct);
            if (taskClaim is null) return null;
            await using var db = await _factory.CreateDbContextAsync(ct);
            var task = await db.SchemaPollingTasks.SingleOrDefaultAsync(t => t.Id == taskId, ct);
            if (task is null)
            {
                if (scheduled) return null;
                throw new KeyNotFoundException("Task not found.");
            }
            var now = DateTime.UtcNow;
            // The scheduler's candidate list may be stale by the time it wins
            // the gate. Recheck both eligibility and active runs here.
            if (scheduled && (!task.Enabled || task.NextDueAtUtc > now)) return null;
            // A manual run would only record a failed run; refuse it up front. A scheduled one
            // still records the failure, so a task that lost its account shows why in its history.
            if (!scheduled && task.WorkspaceId is not null && await ExecutionAccess.AccountAsync(db, task.ActorUserId, ct) is null)
                throw new InvalidOperationException($"{ExecutionAccess.AccountUnavailable} {GitSyncRemedy}");
            if (await db.SchemaPollingRuns.AnyAsync(r => r.TaskId == taskId && (r.Status == "Capturing" || r.Status == "Publishing" || r.Status == "Pushing" || r.Status == "CaptureRetry"), ct))
            {
                if (scheduled) return null;
                throw new InvalidOperationException("A run for this task is already active.");
            }
            var maxPending = Math.Clamp(_configuration.GetValue("SchemaPolling:MaxPendingRuns", 10), 1, 1000);
            var pendingCount = await db.SchemaPollingRuns.CountAsync(r => r.TaskId == taskId && r.CaptureJson != null, ct);
            if (pendingCount >= maxPending)
            {
                task.Enabled = false; task.UpdatedAtUtc = now; await db.SaveChangesAsync(ct);
                _logger.LogWarning("Paused schema polling task {TaskId}: pending capture limit {Limit} reached", task.Id, maxPending);
                if (scheduled) return null;
                throw new InvalidOperationException("The task's pending capture limit has been reached.");
            }

            var scheduledAt = scheduled ? task.NextDueAtUtc : now;
            if (scheduled)
            {
                var interval = TimeSpan.FromMinutes(task.PollIntervalMinutes);
                var slots = (now - task.NextDueAtUtc).Ticks / interval.Ticks + 1;
                task.NextDueAtUtc = task.NextDueAtUtc.AddTicks(slots * interval.Ticks);
            }
            // Preserve claim order even if the clock has equal timestamps or
            // moves backwards between two captures.
            var lastStarted = await db.SchemaPollingRuns.Where(r => r.TaskId == taskId)
                .MaxAsync(r => (DateTime?)r.StartedAtUtc, ct);
            var startedAt = lastStarted.HasValue && lastStarted.Value >= now ? lastStarted.Value.AddTicks(1) : now;
            var run = new SchemaPollingRun { TaskId = taskId, ScheduledAtUtc = scheduledAt, StartedAtUtc = startedAt, Status = "Capturing", TaskSnapshotJson = JsonSerializer.Serialize(task), CaptureOptionsJson = JsonSerializer.Serialize(SchemaPollingOptions.Read(task.OptionsJson)) };
            run.SourceEnvironment=await db.Targets.IgnoreQueryFilters().Where(t=>t.Id==task.TargetId && (t.WorkspaceId ?? "legacy")== (task.WorkspaceId ?? "legacy")).Select(t=>t.Environment).SingleOrDefaultAsync(ct);
            db.SchemaPollingRuns.Add(run);
            // The schedule and claim commit together. The task gate prevents another
            // entry point from checking before commit, and the task claim is
            // rechecked inside the transaction in case it expired since the checks.
            var runClaim = await _claims.TryAcquireAsync(RunResource(run.Id), 1, ct) ?? throw new WorkClaimLostException();
            try
            {
                run.ClaimToken = runClaim.Token;
                await using var transaction = await db.Database.BeginTransactionAsync(ct);
                await taskClaim.EnsureHeldAsync(db, ct);
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                return (run.Id, runClaim);
            }
            catch { await runClaim.DisposeAsync(); throw; }
        }
        finally { gate.Release(); }
    }

    private async Task CaptureAndQueueAsync(Guid taskId, Guid runId, HeldClaim claim, CancellationToken workerToken)
    {
        try
        {
            await using var held = claim;
            using var attempt = new Attempt(this, runId, claim, workerToken);
            var ct = attempt.Token;
            await _captureLimit.WaitAsync(ct);
            try
            {
                await using var db = await _factory.CreateDbContextAsync(ct);
                var run = await db.SchemaPollingRuns.SingleOrDefaultAsync(r => r.Id == runId, ct);
                if (run?.Status != "Capturing") return;
                run.CaptureAttemptCount++;
                await db.SaveChangesAsync(ct);
                try
                {
                    var task = await CaptureTaskAsync(db, run, ct);
                    var objects = await _capture(task, ct);
                    ct.ThrowIfCancellationRequested();
                    var options = SchemaPollingOptions.Read(task.OptionsJson);
                    var tracked = objects.Where(o => options.ObjectTypes!.Contains(o.Type, StringComparer.Ordinal))
                        .Select(o => SchemaPollingScripting.Prepare(o, options)).OrderBy(o => o.Key, StringComparer.Ordinal).Select(o =>
                    {
                        ct.ThrowIfCancellationRequested();
                        var script = NormalizeScript(o.CreateScript);
                        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(script))).ToLowerInvariant();
                        SchemaStructure? structure = o.Type == "Table" && o.Columns is not null && o.Keys is not null && o.Checks is not null && o.ForeignKeys is not null && o.Indexes is not null
                            ? new SchemaStructure(1, o.Columns, o.Keys.Order(StringComparer.Ordinal).ToArray(), o.Checks.Order(StringComparer.Ordinal).ToArray(), o.ForeignKeys.Order(StringComparer.Ordinal).ToArray(), o.Indexes.Order(StringComparer.Ordinal).ToArray())
                            : o.Type == "TableType" && o.Columns is not null
                                ? new SchemaStructure(1, o.Columns, null, null, null, null) : null;
                        return new TrackedSchemaObject(o.Key, SchemaPollingFiles.FileName(o.Key), hash, script, structure, o.Engine is null or DatabaseEngines.SqlServer ? options.Comparison : null);
                    }).ToArray();
                    if (tracked.Select(o => o.File).Distinct(StringComparer.OrdinalIgnoreCase).Count() != tracked.Length)
                        throw new InvalidOperationException("Schema object file names collide on a portable file system. Narrow the capture scope or rename conflicting objects.");
                    run.CaptureJson = JsonSerializer.Serialize(tracked);
                    run.ObjectCount = tracked.Length;
                    run.Status = "Pending";
                    run.RetryAtUtc = DateTime.UtcNow;
                    await db.SaveChangesAsync(ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch (DbUpdateConcurrencyException) { return; }
                catch (Exception ex)
                {
                    run.Error = await SanitizeAsync(db, run, ForGitSync(ex.Message), ct);
                    var retry = RetryableCapture(ex) && run.CaptureAttemptCount < MaxCaptureAttempts;
                    run.Status = run.CaptureJson is not null ? "Pending" : retry ? "CaptureRetry" : "Failed";
                    run.FinishedAtUtc = run.Status == "Failed" ? DateTime.UtcNow : null;
                    run.RetryAtUtc = run.Status == "Pending" ? DateTime.UtcNow : retry ? DateTime.UtcNow.AddSeconds(Math.Min(300, 15 * Math.Pow(2, run.CaptureAttemptCount - 1))) : null;
                    if (run.Status == "Failed") ClearCapture(run);
                    await db.SaveChangesAsync(ct);
                    _logger.LogWarning("Schema poll {RunId} failed: {Error}", runId, run.Error);
                    if (run.Status == "Failed") await NotifyFailureAsync(db, taskId, "Could not read the database schema", run.Error, ct);
                    return;
                }
            }
            finally { _captureLimit.Release(); }
        }
        catch (OperationCanceledException) { return; }
        catch (DbUpdateConcurrencyException) { return; }
        catch (Exception ex) { _logger.LogError("Schema run {RunId} could not persist its state ({ErrorType})", runId, ex.GetType().Name); return; }
        // A newer capture cannot jump the queue. The selected run owns its own token.
        try { await PublishNextAsync(taskId, workerToken); }
        catch (OperationCanceledException) when (workerToken.IsCancellationRequested) { }
        catch (Exception ex) { _logger.LogError("Could not publish schema task {TaskId} ({ErrorType})", taskId, ex.GetType().Name); }
    }

    internal async Task ProcessRetriesAsync(CancellationToken ct)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        var now = DateTime.UtcNow;
        var captures = await db.SchemaPollingRuns.Where(r => r.Status == "CaptureRetry" && r.RetryAtUtc <= now).OrderBy(r => r.StartedAtUtc).Select(r => r.Id).Take(32).ToListAsync(ct);
        foreach (var id in captures) await RetryCaptureAsync(id, ct);
        var taskIds = await db.SchemaPollingRuns
            .Where(r => r.Status == "Pending" && (r.RetryAtUtc == null || r.RetryAtUtc <= now)
                && !db.SchemaPollingRuns.Any(prior => prior.TaskId == r.TaskId && prior.CaptureJson != null && prior.StartedAtUtc < r.StartedAtUtc))
            .OrderBy(r => r.StartedAtUtc).Select(r => r.TaskId).Take(32).ToListAsync(ct);
        foreach (var taskId in taskIds.Distinct()) await PublishNextAsync(taskId, ct);
    }

    private async Task PublishNextAsync(Guid taskId, CancellationToken ct)
    {
        var workerToken = ct;
        var gate = _taskGates.GetOrAdd(taskId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            // Whoever holds the task publishes its queue head; do not wait for it.
            await using var taskClaim = await _claims.TryAcquireAsync(TaskResource(taskId), 1, ct);
            if (taskClaim is null) return;
            // This context owns every transition and metadata save for the
            // attempt. Its change tracker always sees Publishing -> Pending.
            await using var db = await _factory.CreateDbContextAsync(ct);
            if (await db.SchemaPollingRuns.AnyAsync(r => r.TaskId == taskId && r.Status == "Capturing", ct)) return;
            var run = await db.SchemaPollingRuns.Where(r => r.TaskId == taskId && r.CaptureJson != null)
                .OrderBy(r => r.StartedAtUtc).ThenBy(r => r.Id).FirstOrDefaultAsync(ct);
            if (run is null || run.Status != "Pending" || run.RetryAtUtc > DateTime.UtcNow) return;
            await using var runClaim = await _claims.TryAcquireAsync(RunResource(run.Id), 1, ct);
            if (runClaim is null) return;
            // Losing either claim stops Git before another process can publish.
            using var claims = CancellationTokenSource.CreateLinkedTokenSource(ct, taskClaim.Lost);
            using var publication = new Attempt(this, run.Id, runClaim, claims.Token);
            ct = publication.Token;
            var captureJson = run.CaptureJson!;
            var attemptNumber = run.AttemptCount + 1;

            try
            {
                var task = await CaptureTaskAsync(db, run, ct);
                await using var grantDb = await _factory.CreateDbContextAsync(ct);
                await ExecutionAccess.ApplyAsync(grantDb, task.WorkspaceId, task.ActorUserId, WorkspacePermission.Query);
                if(!await EnvironmentVisibility.EnvironmentAsync(grantDb,run.SourceEnvironment,WorkspacePermission.Query,ct))throw new UnauthorizedAccessException("The captured environment's query grant was revoked or cannot be established.");
                var personalAccessToken = await grantDb.RepositoryTokenAsync(task, _crypto, true);
                var objects = JsonSerializer.Deserialize<TrackedSchemaObject[]>(captureJson)
                    ?? throw new InvalidOperationException("Captured schema payload is invalid.");
                var publisher = new SchemaGitPublisher(_configuration, _logger, _claims);
                var connectionName = await db.Targets.Where(t => t.Id == task.TargetId).Select(t => t.Name).SingleOrDefaultAsync(ct)
                    ?? throw new InvalidOperationException("Registered target no longer exists.");
                var result = await publisher.PublishAsync(task, run, objects, connectionName, personalAccessToken,
                    async (attempt, hash, token) =>
                    {
                        attempt.BaseManifestHash ??= hash;
                        await db.SaveChangesAsync(token);
                    },
                    async (attempt, added, changed, removed, token) =>
                    {
                        attempt.AddedCount = added; attempt.ChangedCount = changed; attempt.RemovedCount = removed;
                        await db.SaveChangesAsync(token);
                    }, async (attempt, message, branchTip, token) =>
                    {
                        attempt.CommitMessage ??= message;
                        attempt.PushBaseCommitHash = branchTip;
                        // This conditional save must win against cancellation before Git can push.
                        attempt.Status = "Pushing";
                        await db.SaveChangesAsync(token);
                    }, ct, async token =>
                    {
                        run.Status = "Publishing";
                        run.ClaimToken = runClaim.Token;
                        run.Error = null;
                        run.AttemptCount = attemptNumber;
                        await using var transaction = await db.Database.BeginTransactionAsync(token);
                        await runClaim.EnsureHeldAsync(db, token);
                        await db.SaveChangesAsync(token);
                        await transaction.CommitAsync(token);
                    });
                run.AddedCount = result.Added; run.ChangedCount = result.Changed; run.RemovedCount = result.Removed;
                var threshold = Math.Clamp(_configuration.GetValue("SchemaPolling:LargeRemovalThreshold", 50), 1, 100000);
                if (result.Removed >= threshold)
                    _logger.LogWarning("Schema poll {RunId} removed {RemovedCount} objects (threshold {Threshold}); verify target metadata visibility", run.Id, result.Removed, threshold);
                run.Status = result.CommitHash is null ? "NoChange" : "Published";
                run.CommitHash = result.CommitHash;
                // A baseline (no earlier export in Git) is never "out of band"; neither is an
                // unchanged poll. Anything else is checked against SQL Deploy's own deployments.
                var changedObjects = result.Added + result.Changed + result.Removed;
                var isBaseline = string.Equals(run.BaseManifestHash, "<empty>", StringComparison.Ordinal);
                run.OutOfBand = result.CommitHash is not null && changedObjects > 0 && !isBaseline && run.BaselineRevision is null
                    && await OutOfBandDetector.IsOutOfBandAsync(db, task.TargetId, task.Id, run.StartedAtUtc, ct);
                run.FinishedAtUtc = DateTime.UtcNow; run.RetryAtUtc = null; run.Error = null;
                ClearCapture(run);
                await db.SaveChangesAsync(ct);
                if (run.OutOfBand)
                {
                    try { NotifyOutOfBand(connectionName, task, run); }
                    catch (Exception ex) { _logger.LogWarning("Could not raise an out-of-band change notification ({ErrorType})", ex.GetType().Name); }
                }
            }
            catch (DbUpdateConcurrencyException) { return; }
            catch (OperationCanceledException) when (ct.IsCancellationRequested && !workerToken.IsCancellationRequested) { return; }
            catch (SecretDecryptionException ex)
            {
                // A missing or broken token cannot be fixed by retrying with
                // backoff; only editing the task with a new PAT can unblock
                // it. CaptureJson must still be cleared here, or this run
                // stays "the oldest run with a capture" forever and blocks
                // every later run for the same task from ever being picked up
                // above and in ProcessRetriesAsync's queue-order check.
                run.Status = "Failed";
                run.AttemptCount = attemptNumber;
                run.FinishedAtUtc = DateTime.UtcNow;
                run.RetryAtUtc = null;
                run.Error = await SanitizeAsync(db, run, ex.Message, CancellationToken.None);
                ClearCapture(run);
                await db.SaveChangesAsync(CancellationToken.None);
                _logger.LogWarning("Schema publish {RunId} failed permanently: {Error}", run.Id, run.Error);
                await NotifyFailureAsync(db, taskId, "Git publishing needs attention", run.Error, CancellationToken.None);
            }
            catch (Exception ex)
            {
                // Keep the immutable capture at the queue head. Backoff is
                // capped, not the number of attempts: outages must not discard
                // observed intermediate states or let newer states pass them.
                var entry = db.Entry(run);
                entry.CurrentValues.SetValues(entry.OriginalValues);
                run.Status = "Pending";
                run.AttemptCount = attemptNumber;
                run.FinishedAtUtc = null;
                run.Error = await SanitizeAsync(db, run, ForGitSync(ex.Message), CancellationToken.None);
                run.RetryAtUtc = DateTime.UtcNow.AddMinutes(run.AttemptCount switch { 1 => 5, 2 => 15, _ => 60 });
                await db.SaveChangesAsync(CancellationToken.None);
                _logger.LogWarning("Schema publish {RunId} attempt {Attempt} failed: {Error}", run.Id, run.AttemptCount, run.Error);
                // One alert when a publish keeps failing (third attempt), not one per retry.
                if (run.AttemptCount == 3) await NotifyFailureAsync(db, taskId, "Git publishing keeps failing and is being retried", run.Error, CancellationToken.None);
                if (ct.IsCancellationRequested) ct.ThrowIfCancellationRequested();
            }
        }
        catch (DbUpdateConcurrencyException) { /* Cancellation won while recording a failure. */ }
        finally { gate.Release(); }
    }

    private static void ClearCapture(SchemaPollingRun run)
    {
        run.CaptureJson = null;
        run.CaptureOptionsJson = null;
        run.TaskSnapshotJson = null;
        run.BaseManifestHash = null;
        run.CommitMessage = null;
        run.PushBaseCommitHash = null;
    }

    private void NotifyOutOfBand(string connectionName, SchemaPollingTask task, SchemaPollingRun run)
    {
        if (_notifications is null || task.WorkspaceId is not (null or "legacy")) return;
        var name = string.IsNullOrWhiteSpace(task.Alias) ? connectionName : task.Alias;
        _notifications.Notify(new NotificationEvent(NotificationKinds.OutOfBandChange, $"Schema changed outside SQL Deploy: {name}",
            "Git Sync found schema changes on this connection that no SQL Deploy Apply or Rollback explains. Someone may have changed the database directly.",
            "warning", _notifications.LinkTo("schemaPolling"),
            [new("Objects added", run.AddedCount.ToString()), new("Objects changed", run.ChangedCount.ToString()), new("Objects removed", run.RemovedCount.ToString()),
             new("Commit", run.CommitHash is { Length: >= 8 } hash ? hash[..8] : run.CommitHash ?? "-")]));
    }

    // An alert must never break polling, so failures to build or send one are swallowed.
    private async Task NotifyFailureAsync(AppDbContext db, Guid taskId, string stage, string? error, CancellationToken ct)
    {
        if (_notifications is null) return;
        try
        {
            var resource = await db.SchemaPollingTasks.Where(t => t.Id == taskId).Select(t => new { t.WorkspaceId }).SingleOrDefaultAsync(ct);
            if (resource is null || resource.WorkspaceId is not (null or "legacy")) return;
            var name = await (from t in db.SchemaPollingTasks.AsNoTracking() join g in db.Targets.AsNoTracking() on t.TargetId equals g.Id
                              where t.Id == taskId select t.Alias ?? g.Name).FirstOrDefaultAsync(ct) ?? "an unknown connection";
            _notifications.Notify(new NotificationEvent(NotificationKinds.SchemaPollingFailed, $"Git Sync failed for {name}",
                $"{stage}: {error}", "error", _notifications.LinkTo("schemaPolling")));
        }
        catch (Exception ex) { _logger.LogWarning("Could not raise a Git Sync failure notification ({ErrorType})", ex.GetType().Name); }
    }

    // A Git Sync task is not a reviewed request: it is repaired by saving it again as a user who can run it.
    internal const string GitSyncRemedy = "Edit this Git Sync task and save it to bind a current execution account and its credentials.";
    internal static string ForGitSync(string message) => message.Replace(ExecutionAccess.NewRequest, GitSyncRemedy, StringComparison.Ordinal);

    private static string NormalizeScript(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').TrimEnd() + "\n";
    private int MaxCaptureAttempts => Math.Clamp(_configuration.GetValue("SchemaPolling:MaxCaptureAttempts", 3), 1, 10);

    internal static bool RetryableCapture(Exception exception) => exception is TimeoutException
        || exception is Microsoft.Data.SqlClient.SqlException sql && sql.Errors.Cast<Microsoft.Data.SqlClient.SqlError>().Any(error =>
            new[] { -2, 53, 64, 121, 233, 258, 596, 1205, 10053, 10054, 10060, 10061, 10928, 10929, 40197, 40501, 40613, 49918, 49919, 49920 }.Contains(error.Number)
            // Outside Windows the driver reports a refused or broken connection without a number. A rejected certificate has one.
            || error is { Number: 0, Class: >= 20 });

    private static async Task<SchemaPollingTask> CaptureTaskAsync(AppDbContext db, SchemaPollingRun run, CancellationToken ct)
    {
        if (!await db.SchemaPollingTasks.AnyAsync(t => t.Id == run.TaskId, ct)) throw new InvalidOperationException("Polling task was removed.");
        return run.TaskSnapshotJson is null ? await db.SchemaPollingTasks.AsNoTracking().SingleAsync(t => t.Id == run.TaskId, ct)
            : JsonSerializer.Deserialize<SchemaPollingTask>(run.TaskSnapshotJson) ?? throw new InvalidOperationException("Capture task snapshot is invalid.");
    }

    private async Task RetryCaptureAsync(Guid id, CancellationToken ct)
    {
        await using var db = await _factory.CreateDbContextAsync(ct);
        var run = await db.SchemaPollingRuns.SingleAsync(r => r.Id == id, ct);
        var gate = _taskGates.GetOrAdd(run.TaskId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        HeldClaim? runClaim = null;
        try {
            await using var taskClaim = await _claims.TryAcquireAsync(TaskResource(run.TaskId), 1, ct);
            if (taskClaim is null) return;
            await db.Entry(run).ReloadAsync(ct);
            if (run.Status != "CaptureRetry" || run.RetryAtUtc > DateTime.UtcNow
                || await db.SchemaPollingRuns.AnyAsync(r => r.TaskId == run.TaskId && (r.Status == "Capturing" || r.Status == "Publishing" || r.Status == "Pushing"), ct)) return;
            runClaim = await _claims.TryAcquireAsync(RunResource(run.Id), 1, ct);
            if (runClaim is null) return;
            run.Status = "Capturing";
            run.ClaimToken = runClaim.Token;
            run.Error = null;
            run.RetryAtUtc = null;
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await taskClaim.EnsureHeldAsync(db, ct);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
        }
        catch (DbUpdateConcurrencyException) { if (runClaim is not null) await runClaim.DisposeAsync(); return; }
        catch { if (runClaim is not null) await runClaim.DisposeAsync(); throw; }
        finally { gate.Release(); }
        await CaptureAndQueueAsync(run.TaskId, run.Id, runClaim, ct);
    }

    private async Task<string> SanitizeAsync(AppDbContext db, SchemaPollingRun run, string message, CancellationToken ct)
    {
        var secrets = new List<string?>();
        try {
            var task = await CaptureTaskAsync(db, run, ct);
            var encrypted = await db.ConnectionProfiles.Where(p => p.TargetId == task.TargetId).Select(p => p.EncryptedSecret).ToListAsync(ct);
            encrypted.Add(task.EncryptedToken);
            encrypted.Add(await db.Targets.Where(t => t.Id == task.TargetId).Select(t => t.EncryptedConnectionString).SingleOrDefaultAsync(ct) ?? "");
            if (task.RepositoryCredentialId is { } credential) encrypted.Add(await db.RepositoryCredentials.Where(p => p.Id == credential).Select(p => p.EncryptedSecret).SingleOrDefaultAsync(ct) ?? "");
            foreach (var value in encrypted.Where(value => value.Length > 0)) {
                try { secrets.Add(_crypto.Decrypt(value)); } catch (SecretDecryptionException) { }
            }
        } catch { return "Operation failed; diagnostic details unavailable while sanitizing the error."; }
        return ErrorRedactor.Sanitize(message, secrets);
    }
}

internal sealed record PublishResult(int Added, int Changed, int Removed, string? CommitHash);

internal sealed class SchemaGitPublisher(IConfiguration configuration, ILogger logger, WorkClaims? claims = null)
{
    private readonly WorkClaims _claims = claims ?? WorkClaims.Disabled;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> Locks = new(StringComparer.OrdinalIgnoreCase);

    public async Task<PublishResult> PublishAsync(SchemaPollingTask task, SchemaPollingRun run, TrackedSchemaObject[] objects, string connectionName, string personalAccessToken, Func<SchemaPollingRun, string, CancellationToken, Task> rememberBaseManifest, Func<SchemaPollingRun, int, int, int, CancellationToken, Task> rememberDiff, Func<SchemaPollingRun, string, string, CancellationToken, Task> rememberPush, CancellationToken ct, Func<CancellationToken, Task>? beginPublishing = null)
    {
        Validate(task);
        var key = task.RepositoryUrl + "\n" + task.Branch;
        var gate = Locks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        // Pending captures from the old exporter retain their SQL, but use the
        // current layout when published after an upgrade.
        objects = objects.Select(o => o with { File = SchemaPollingFiles.FileName(o.Key) }).ToArray();
        if (objects.Select(o => o.File).Distinct(StringComparer.OrdinalIgnoreCase).Count() != objects.Length)
            throw new InvalidOperationException("Schema object names produce conflicting Git paths.");
        await gate.WaitAsync(ct);
        try
        {
            // Pushes are never forced, so Git itself rejects a publisher that lost
            // this claim after another process moved the branch.
            await using var claim = await _claims.AcquireAsync("repository/" + key.ToLowerInvariant(), 1, ct);
            using var held = CancellationTokenSource.CreateLinkedTokenSource(ct, claim.Lost);
            ct = held.Token;
            // Keep the run queued until its repository branch is available.
            if (beginPublishing is not null) await beginPublishing(ct);
            return await PublishLockedAsync(task, run, objects, connectionName, personalAccessToken, rememberBaseManifest, rememberDiff, rememberPush, ct);
        }
        finally { gate.Release(); }
    }

    private async Task<PublishResult> PublishLockedAsync(SchemaPollingTask task, SchemaPollingRun run, TrackedSchemaObject[] objects, string connectionName, string personalAccessToken, Func<SchemaPollingRun, string, CancellationToken, Task> rememberBaseManifest, Func<SchemaPollingRun, int, int, int, CancellationToken, Task> rememberDiff, Func<SchemaPollingRun, string, string, CancellationToken, Task> rememberPush, CancellationToken ct)
    {
        using (var checkout = new SchemaGitCheckout(configuration, logger))
        {
            var work = checkout.WorkingDirectory;
            var env = GitProcess.BasicAuthEnv(personalAccessToken);
            var branchRef = $"refs/heads/{task.Branch}";
            await Git(work, ["init", "--quiet"], env, ct);
            await Git(work, ["remote", "add", "origin", task.RepositoryUrl], env, ct);
            await Git(work, ["fetch", "--quiet", "--no-tags", "--depth=1", "origin", branchRef], env, ct);
            var branchTip = (await Git(work, ["rev-parse", "FETCH_HEAD"], env, ct)).Output.Trim();
            if (run.CommitMessage is not null && run.PushBaseCommitHash != branchTip)
            {
                // A previous attempt may have reached the remote before its result
                // was recorded. Search recent history before pulling the whole branch.
                var match = await FindPublishedRunAsync(work, run.Id, env, ct);
                var shallowFile = Path.Combine(work, ".git", "shallow");
                foreach (var depth in new[] { "--deepen=8", "--unshallow" })
                {
                    if (match.Length != 0 || !File.Exists(shallowFile)) break;
                    await Git(work, ["fetch", "--quiet", "--no-tags", depth, "origin", branchRef], env, ct);
                    match = await FindPublishedRunAsync(work, run.Id, env, ct);
                }
                if (match.Length != 0) return new PublishResult(run.AddedCount, run.ChangedCount, run.RemovedCount, match);
                branchTip = (await Git(work, ["rev-parse", "FETCH_HEAD"], env, ct)).Output.Trim();
            }
            await Git(work, ["checkout", "--quiet", "--detach", "FETCH_HEAD"], env, ct);
            var gitPath = SchemaPollingFiles.ConnectionPath(connectionName);
            EnsureSafeTaskPath(work, gitPath);
            var targetDirectory = Path.Combine(work, gitPath);
            var manifestPath = Path.Combine(targetDirectory, "manifest.json");
            var priorGitPath = gitPath;
            var foundPrior = false;
            // Locate this task's previous export, including the legacy GUID
            // directory and a connection folder renamed since the last poll.
            EnsureSafeTaskPath(work, "schemas");
            var schemaRoot = Path.Combine(work, "schemas");
            if (Directory.Exists(schemaRoot))
            {
                foreach (var directory in Directory.EnumerateDirectories(schemaRoot))
                {
                    var candidatePath = "schemas/" + Path.GetFileName(directory);
                    EnsureSafeTaskPath(work, candidatePath);
                    var candidateManifest = Path.Combine(directory, "manifest.json");
                    if (!File.Exists(candidateManifest)) continue;
                    EnsureRegularFile(candidateManifest);
                    var candidate = JsonSerializer.Deserialize<TrackedSchemaManifest>(await File.ReadAllTextAsync(candidateManifest, ct));
                    if (candidate?.TaskId != task.Id && !(candidate?.TaskId is null && Path.GetFileName(directory) == task.Id.ToString("D"))) continue;
                    if (foundPrior) throw new InvalidOperationException("Multiple remote schema folders belong to this polling task.");
                    foundPrior = true;
                    priorGitPath = candidatePath;
                }
            }
            var priorDirectory = Path.Combine(work, priorGitPath);
            var priorManifestPath = Path.Combine(priorDirectory, "manifest.json");
            if (File.Exists(manifestPath))
            {
                EnsureRegularFile(manifestPath);
                var owner = JsonSerializer.Deserialize<TrackedSchemaManifest>(await File.ReadAllTextAsync(manifestPath, ct));
                if (owner?.TaskId != task.Id) throw new InvalidOperationException("The connection's Git folder belongs to another polling task.");
            }
            else if (Directory.Exists(targetDirectory) && Directory.EnumerateFileSystemEntries(targetDirectory).Any())
                throw new InvalidOperationException("The connection's Git folder already contains untracked schema files.");
            var old = new Dictionary<string, ManifestEntry>(StringComparer.Ordinal);
            var priorVersion = 0;
            string? priorScope = null;
            string? priorExporter = null;
            string baselineHash;
            if (File.Exists(priorManifestPath))
            {
                EnsureRegularFile(priorManifestPath);
                var manifestText = await File.ReadAllTextAsync(priorManifestPath, ct);
                baselineHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(manifestText))).ToLowerInvariant();
                var manifest = JsonSerializer.Deserialize<TrackedSchemaManifest>(manifestText);
                priorVersion = manifest?.Version ?? 0;
                priorScope = manifest?.Scope; priorExporter = manifest?.Exporter;
                foreach (var entry in manifest?.Objects ?? [])
                {
                    if (entry.File != SchemaPollingFiles.FileName(entry.Key) && entry.File != SchemaPollingFiles.UnderscoreFileName(entry.Key)
                        && entry.File != SchemaPollingFiles.LegacyFileName(entry.Key))
                        throw new InvalidOperationException("Remote schema manifest contains an invalid object path.");
                    old[entry.Key] = entry;
                }
            }
            else baselineHash = "<empty>";
            // Compare using the rules saved with the immutable capture. Keep the
            // previous SQL and metadata for ignored-only edits, otherwise Git
            // would still commit formatting changes despite an unchanged hash.
            foreach (var item in objects)
            {
                if (item.Comparison is null || !old.TryGetValue(item.Key, out var prior)) continue;
                var priorFile = Path.Combine(priorDirectory, prior.File);
                EnsureSafeTaskPath(work, priorGitPath + "/" + prior.File);
                EnsureRegularFile(priorFile);
                if (!File.Exists(priorFile)) continue;
                var previousSql = await File.ReadAllTextAsync(priorFile, ct);
                // Omission of COLLATE is an export choice: rewrite the file once,
                // even if comparison would otherwise ignore that difference.
                if (item.Comparison.IgnoreColumnCollation && SchemaPollingScripting.RequiresCollationRewrite(item.Script, previousSql, item.Key)) continue;
                if (SchemaPollingScripting.Equivalent(item.Script, previousSql, item.Comparison))
                {
                    var index = Array.IndexOf(objects, item);
                    objects[index] = item with { Script = previousSql, Sha256 = prior.Sha256, Structure = prior.Structure };
                }
            }
            var current = objects.ToDictionary(o => o.Key, o => o, StringComparer.Ordinal);
            var added = current.Keys.Except(old.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            var removed = old.Keys.Except(current.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            var changed = current.Keys.Intersect(old.Keys, StringComparer.Ordinal).Where(k => current[k].Sha256 != old[k].Sha256).Order(StringComparer.Ordinal).ToArray();
            if (run.BaseManifestHash is null) await rememberBaseManifest(run, baselineHash, ct);
            else if (!string.Equals(run.BaseManifestHash, baselineHash, StringComparison.Ordinal))
                throw new InvalidOperationException("Remote schema path changed since this capture began; the run remains pending until that path is reconciled.");
            await rememberDiff(run, added.Length, changed.Length, removed.Length, ct);
            foreach (var oldEntry in old.Values)
            {
                EnsureSafeTaskPath(work, priorGitPath + "/" + oldEntry.File);
                var oldFile = Path.Combine(priorDirectory, oldEntry.File);
                EnsureRegularFile(oldFile);
                if (priorGitPath != gitPath || !current.ContainsKey(oldEntry.Key) || (current.TryGetValue(oldEntry.Key, out var updated) && updated.File != oldEntry.File))
                    if (File.Exists(oldFile)) File.Delete(oldFile);
            }
            if (priorGitPath != gitPath && File.Exists(priorManifestPath)) File.Delete(priorManifestPath);
            Directory.CreateDirectory(targetDirectory);
            foreach (var item in objects)
            {
                var objectPath = Path.Combine(targetDirectory, item.File);
                EnsureSafeTaskPath(work, gitPath + "/" + item.File);
                EnsureRegularFile(objectPath);
                Directory.CreateDirectory(Path.GetDirectoryName(objectPath)!);
                await File.WriteAllTextAsync(objectPath, item.Script, new UTF8Encoding(false), ct);
            }
            var entries = objects.OrderBy(o => o.Key, StringComparer.Ordinal).Select(o => new ManifestEntry(o.Key, o.File, o.Sha256, o.Structure)).ToArray();
            await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(new TrackedSchemaManifest(2, entries, SchemaPollingFiles.ScopeFor(run.CaptureOptionsJson), task.Id, SchemaPollingFiles.Exporter), new JsonSerializerOptions { WriteIndented = true }) + "\n", new UTF8Encoding(false), ct);
            var stagePaths = priorGitPath == gitPath ? new[] { gitPath } : new[] { gitPath, priorGitPath };
            await Git(work, new[] { "add", "--" }.Concat(stagePaths).ToArray(), env, ct);
            var diff = await Git(work, ["diff", "--cached", "--quiet", "--", gitPath], env, ct, allowExitCode: 1);
            if (diff.ExitCode == 0) return new PublishResult(added.Length, changed.Length, removed.Length, null);
            var scopeRevision = priorVersion == 2 && priorScope != SchemaPollingFiles.ScopeFor(run.CaptureOptionsJson);
            var exporterRevision = priorVersion != 0 && priorExporter is not null && priorExporter != SchemaPollingFiles.Exporter;
            run.BaselineRevision = priorVersion == 0 ? "Initial" : exporterRevision || priorVersion != 2 ? "Exporter" : scopeRevision ? "Scope" : null;
            var message = run.CommitMessage ?? SchemaCommitMessageBuilder.Build(task, run, priorVersion, scopeRevision,
                old, current, added, changed, removed, priorVersion != 0 && (priorGitPath != gitPath || old.Values.Any(e => e.File != SchemaPollingFiles.FileName(e.Key))), exporterRevision);
            await Git(work, ["-c", "user.name=SQL Deploy", "-c", "user.email=sqldeploy@localhost", "commit", "--quiet", "-m", message], env, ct);
            var hash = (await Git(work, ["rev-parse", "HEAD"], env, ct)).Output.Trim();
            await rememberPush(run, message, branchTip, ct);
            await Git(work, ["push", "origin", $"HEAD:{branchRef}"], env, ct);
            return new PublishResult(added.Length, changed.Length, removed.Length, hash);
        }
    }

    private async Task<string> FindPublishedRunAsync(string work, Guid runId, IDictionary<string, string?> env, CancellationToken ct) =>
        (await Git(work, ["log", "FETCH_HEAD", $"--grep=^Capture-Run: {runId:D}$", "--format=%H", "-1"], env, ct)).Output.Trim();

    private async Task<GitResult> Git(string work, string[] args, IDictionary<string, string?> env, CancellationToken ct, int allowExitCode = 0)
    {
        var (exitCode, output) = await GitProcess.RunAsync(configuration["SchemaPolling:GitExecutable"], work, args, env, ct, allowExitCode);
        return new GitResult(exitCode, output);
    }

    private static void EnsureSafeTaskPath(string work, string relativePath)
    {
        var current = work;
        foreach (var part in relativePath.Split('/','\\'))
        {
            current = Path.Combine(current, part);
            if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("Remote schema task path contains a symbolic link.");
        }
    }

    private static void EnsureRegularFile(string path)
    {
        if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("Remote schema object file is a symbolic link.");
    }

    private static void Validate(SchemaPollingTask task)
    {
        // task.RepositoryUrl is normalized by GitRepositoryValidation before it
        // is ever saved (see SchemaPollingController), so this just guards
        // against data written some other way.
        GitRepositoryValidation.NormalizeHttpsUrl(task.RepositoryUrl);
        if (string.IsNullOrWhiteSpace(task.Branch) || task.Branch.StartsWith('-') || task.Branch.Contains("..", StringComparison.Ordinal) || task.Branch.Contains(' ')) throw new InvalidOperationException("Branch name is invalid.");
    }

    private sealed record GitResult(int ExitCode, string Output);
}

internal static class GitRepositoryValidation
{
    // Azure DevOps (and some other hosts) routinely hand out HTTPS clone URLs
    // with the org name embedded as a bare username, e.g.
    // https://myorg@dev.azure.com/myorg/project/_git/repo. That isn't a
    // secret, so it's stripped rather than rejected. An actual password
    // component (user:pass@) is still rejected: that would otherwise land in
    // the unencrypted RepositoryUrl column instead of the personal access
    // token, which is stored separately and encrypted.
    public static string NormalizeHttpsUrl(string repositoryUrl)
    {
        var validHttps = Uri.TryCreate(repositoryUrl, UriKind.Absolute, out var uri) && uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase);
        if (!validHttps) throw new InvalidOperationException("RepositoryUrl must be an HTTPS URL.");
        if (uri!.UserInfo.Contains(':', StringComparison.Ordinal)) throw new InvalidOperationException("RepositoryUrl must not contain an embedded password; the personal access token is supplied separately.");
        return string.IsNullOrEmpty(uri.UserInfo) ? repositoryUrl : uri.Scheme + "://" + uri.Authority + uri.PathAndQuery + uri.Fragment;
    }
}

// Shared by the publisher (which checks out a working tree) and the branch
// browser (which only needs a bare `ls-remote`), so the two never diverge on
// how the PAT is injected or how a failed git invocation is reported.
internal static class GitProcess
{
    public static Dictionary<string, string?> BasicAuthEnv(string personalAccessToken) => new()
    {
        // Injected via env, never argv or disk, so the token never appears in
        // a process listing or a checked-out git config file.
        ["GIT_CONFIG_COUNT"] = "3",
        ["GIT_CONFIG_KEY_0"] = "http.extraHeader",
        ["GIT_CONFIG_VALUE_0"] = "Authorization: Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(":" + personalAccessToken)),
        // After a redirect Git sends this header to the new host as well, so a
        // repository that moved must be configured with its new URL.
        ["GIT_CONFIG_KEY_1"] = "http.followRedirects",
        ["GIT_CONFIG_VALUE_1"] = "false",
        // Only this token identifies the application, never one stored on the host.
        ["GIT_CONFIG_KEY_2"] = "credential.helper",
        ["GIT_CONFIG_VALUE_2"] = "",
    };

    public static async Task<(int ExitCode, string Output)> RunAsync(string? gitExecutable, string workingDirectory, string[] args, IDictionary<string, string?> env, CancellationToken ct, int allowExitCode = 0, string? standardInput = null)
    {
        var start = new ProcessStartInfo(gitExecutable ?? "git") { WorkingDirectory = workingDirectory, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = standardInput is not null, StandardInputEncoding=standardInput is null?null:new UTF8Encoding(false), StandardOutputEncoding=Encoding.UTF8, StandardErrorEncoding=Encoding.UTF8, UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        foreach (var pair in env) start.Environment[pair.Key] = pair.Value;
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        using var process = StartGit(start);
        var outputTask = process.StandardOutput.ReadToEndAsync(ct);
        var errorTask = process.StandardError.ReadToEndAsync(ct);
        try {
            if(standardInput is not null){await process.StandardInput.WriteAsync(standardInput.AsMemory(),ct);process.StandardInput.Close();}
            await process.WaitForExitAsync(ct);
        } catch(OperationCanceledException) {try{if(!process.HasExited)process.Kill(entireProcessTree:true);}catch(InvalidOperationException){}throw;}
        var knownSecrets = env.Values.Where(value => !string.IsNullOrEmpty(value)).SelectMany(value => {
            const string prefix = "Authorization: Basic ";
            if (!value!.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return Array.Empty<string?>();
            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(value[prefix.Length..]));
            return new[] {value, decoded, decoded[(decoded.IndexOf(':')+1)..]};
        }).ToArray();
        var output = await outputTask; var error = ErrorRedactor.Sanitize(await errorTask, knownSecrets);
        if (process.ExitCode != 0 && process.ExitCode != allowExitCode) throw new InvalidOperationException($"Git {args[0]} failed ({process.ExitCode}): {error.Trim()}");
        return (process.ExitCode, output);
    }

    // A missing executable otherwise surfaces as the OS's bare "The system
    // cannot find the file specified" (naming the checkout directory, not
    // Git), which is nearly impossible to diagnose from the run history and
    // is not an InvalidOperationException, so the branch-discovery endpoint
    // would also turn it into a 500 instead of a readable message.
    private static Process StartGit(ProcessStartInfo start)
    {
        try { return Process.Start(start) ?? throw new InvalidOperationException("Could not start Git."); }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 2)
        {
            throw new InvalidOperationException($"Git executable '{start.FileName}' was not found on the API host. Install Git on the host's system PATH, or set SchemaPolling:GitExecutable to its full path, then restart the API.", ex);
        }
    }
}

// Lists remote branches without cloning: used by the UI to offer a branch
// picker once a repository URL and PAT are entered, before a task exists.
internal sealed class SchemaGitRemoteBrowser
{
    private readonly IConfiguration _configuration;
    public SchemaGitRemoteBrowser(IConfiguration configuration) => _configuration = configuration;

    public async Task<IReadOnlyList<string>> DiscoverBranchesAsync(string repositoryUrl, string personalAccessToken, CancellationToken ct)
    {
        var normalizedUrl = GitRepositoryValidation.NormalizeHttpsUrl(repositoryUrl);
        var env = GitProcess.BasicAuthEnv(personalAccessToken);
        var (_, output) = await GitProcess.RunAsync(_configuration["SchemaPolling:GitExecutable"], Path.GetTempPath(), ["ls-remote", "--heads", "--refs", normalizedUrl], env, ct);

        const string prefix = "refs/heads/";
        var branches = new List<string>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var tab = line.IndexOf('\t');
            if (tab < 0) continue;
            var refName = line[(tab + 1)..].Trim();
            if (refName.StartsWith(prefix, StringComparison.Ordinal)) branches.Add(refName[prefix.Length..]);
        }
        branches.Sort(StringComparer.OrdinalIgnoreCase);
        return branches;
    }
}
