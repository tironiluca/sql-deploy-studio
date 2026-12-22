using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

public sealed record VerifyMigrationsRequest(Guid ScratchTargetId, string[] Versions);
public sealed record VerifyStep(string Name, string Status, string? Detail = null);
public sealed record VerifyDifference(string Key, string Type, string Status);
public sealed record MigrationVerificationView(bool Passed, string ScratchTargetName, string[] Versions, VerifyStep[] Steps,
    VerifyDifference[] Differences, int UpChangedObjects, string[] Log);

public static class VerifyStatuses
{
    public const string Passed = "Passed";
    public const string Failed = "Failed";
    public const string Skipped = "Skipped";
    public const string Info = "Info";
}

// Proves a migration's Down script really undoes its Up script, by running both
// on a scratch database and comparing the schema before and after.
//
// This genuinely applies and rolls back the migrations on the scratch database,
// so the caller must have established that it is disposable (see
// MigrationVerifyController, which requires a SCRATCH/SANDBOX tag). The scratch
// database is left as it started when Down is correct, which makes the check
// repeatable; if Down is wrong it is left with the leftover difference, which
// is exactly what the report lists.
//
// Only schema is compared. A migration that changes data but not structure, or a
// Down script that cannot restore data it deleted, is outside what this can prove.
public sealed class MigrationVerifyService
{
    private readonly MigrationRunner _runner;
    private readonly int _timeout;
    private readonly int _lockTimeout;
    public MigrationVerifyService(MigrationRunner runner, IConfiguration? configuration = null)
    {
        _runner = runner;
        _timeout = Math.Clamp(configuration?.GetValue("Deployment:SqlCommandTimeoutSeconds", 120) ?? 120, 1, 3600);
        _lockTimeout = Math.Clamp(configuration?.GetValue("Deployment:DatabaseLockTimeoutSeconds", 30) ?? 30, 1, 600);
    }

    // Whitespace/comment-insensitive: SQL Server may re-format a restored
    // procedure body, which is not a real behavioural difference.
    internal static readonly SchemaCompareOptions CompareOptions = new(
        IgnoreCase: false, IgnoreWhitespace: true, IgnoreComments: true, IgnoreIdentifierDelimiters: true,
        DefaultSchema: "dbo", IgnoreDefaultSchemaQualifiers: true);

    // Bookkeeping that runs, backfills and clones create themselves, not part of the schema under test.
    private static readonly HashSet<string> BookkeepingTables = new(
        ["__schema_migrations", "__schema_migration_steps", "__sql_deploy_backfills", "__sql_deploy_sandbox"], StringComparer.OrdinalIgnoreCase);
    private static IReadOnlyDictionary<string, SchemaSnapshotObject> WithoutHistory(IReadOnlyDictionary<string, SchemaSnapshotObject> schema)
        => schema.Where(kv => !IsHistoryTable(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
    internal static bool IsHistoryTable(string key) => key.StartsWith("Table|dbo|", StringComparison.OrdinalIgnoreCase) && BookkeepingTables.Contains(key["Table|dbo|".Length..]);

    public async Task<MigrationVerificationView> VerifyAsync(string connectionString, string scratchName, IReadOnlyList<Migration> all, IReadOnlyList<string> versions, string user,
        string engine = DatabaseEngines.SqlServer, CancellationToken ct = default)
    {
        var steps = new List<VerifyStep>();
        var log = new List<string>();
        Task Publish(string message) { lock (log) log.Add(message); return Task.CompletedTask; }
        MigrationVerificationView Result(bool passed, IEnumerable<VerifyDifference>? differences = null, int upChanged = 0)
            => new(passed, scratchName, versions.ToArray(), steps.ToArray(), (differences ?? []).ToArray(), upChanged, log.ToArray());

        // 1. Preconditions: every version exists, has a Down script, and is still pending on the scratch database.
        var selected = new List<Migration>();
        var problems = new List<string>();
        foreach (var version in versions.Distinct(StringComparer.Ordinal))
        {
            var found = all.FirstOrDefault(m => m.Version == version);
            if (found is null) problems.Add($"{version}: no such migration file");
            else if (string.IsNullOrWhiteSpace(found.UpSql)) problems.Add($"{version}: its Up script is empty");
            else if (string.IsNullOrWhiteSpace(found.DownSql)) problems.Add($"{version}: it has no Down script to verify");
            else selected.Add(found);
        }
        if (selected.Count == 0 && problems.Count == 0) problems.Add("Choose at least one migration.");
        if (problems.Count > 0)
        {
            steps.Add(new("Check migrations", VerifyStatuses.Failed, string.Join("; ", problems)));
            return Result(false);
        }

        if (engine != DatabaseEngines.SqlServer) return await VerifyNativeAsync();

        try { return await _runner.WithDatabaseLockAsync(connectionString,VerifyLockedAsync); }
        catch (Exception exception) { steps.Add(new("Connect to scratch database", VerifyStatuses.Failed, exception.Message)); return Result(false); }

        async Task<MigrationVerificationView> VerifyNativeAsync()
        {
            var phase = "Connect to scratch database";
            var changed = 0;
            try
            {
                await using var connection = TargetConnections.Create(engine, connectionString);
                await connection.OpenAsync(ct);
                Task<IReadOnlyDictionary<string, SchemaSnapshotObject>> CaptureAsync()
                    => NativeSchema.CaptureAsync(engine, connection, null, ct);
                await using var lease = await NativeMigrations.LockAsync(connection, _lockTimeout, ct);
                await NativeMigrations.CheckOutstandingAsync(connection, ct);

                phase = "Check migrations";
                var history = await NativeMigrations.HistoryAsync(connection, ct);
                var apply = MigrationOrder.Sort(selected).Select(m => m.Version).ToArray();
                if (all.GroupBy(m => m.Version).Any(group => group.Count() > 1)
                    || history.Any(row => apply.Contains(row.Version)))
                {
                    steps.Add(new(phase, VerifyStatuses.Failed, "Choose unique, pending migrations on the scratch database."));
                    return Result(false);
                }
                // Validate both directions before any write, including the
                // hashes of already applied versions required for rollback.
                MigrationRunner.ValidateIntegrity(all, history.ToDictionary(h => h.Version, h => Convert.FromHexString(h.Hash)));
                foreach (var migration in selected)
                {
                    NativeMigrations.ValidateScript(engine, migration, "Up", DryRunMode.None);
                    NativeMigrations.ValidateScript(engine, migration, "Down", DryRunMode.None);
                }
                steps.Add(new(phase, VerifyStatuses.Passed));

                phase = "Read schema before";
                var before = await CaptureAsync();
                steps.Add(new(phase, VerifyStatuses.Passed, $"{before.Count} objects."));
                phase = "Apply Up";
                try
                {
                    await NativeMigrations.RunLockedAsync(connection, all, apply, "Up", user, ct, timeout:_timeout, publish:Publish);
                }
                catch (Exception ex) when (ex is not MigrationOutcomeUnknownException and not OperationCanceledException)
                {
                    steps.Add(new(phase, VerifyStatuses.Failed, "The selected migrations could not all be applied."));
                    phase = "Clean up";
                    await NativeMigrations.CheckOutstandingAsync(connection, ct);
                    var partial = (await NativeMigrations.HistoryAsync(connection, ct)).Where(row => apply.Contains(row.Version)).Select(row => row.Version).ToArray();
                    if (partial.Length > 0)
                        await NativeMigrations.RunLockedAsync(connection, all, partial, "Down", user, ct, timeout:_timeout, publish:Publish);
                    steps.Add(new(phase, VerifyStatuses.Info, "Rolled back any confirmed partial application."));
                    return Result(false);
                }
                steps.Add(new(phase, VerifyStatuses.Passed, $"Applied {string.Join(", ", apply)}."));

                // A failed observation must not prevent the Down step.
                try
                {
                    var afterUp = await CaptureAsync();
                    changed = SchemaCompareService.Compare(before, afterUp, null).Count(item => item.Status != "Identical");
                    steps.Add(new("Schema after Up", VerifyStatuses.Info, $"{changed} captured object(s) changed."));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    steps.Add(new("Schema after Up", VerifyStatuses.Skipped, "Could not read the intermediate schema."));
                }
                phase = "Apply Down";
                await NativeMigrations.RunLockedAsync(connection, all, apply, "Down", user, ct, timeout:_timeout, publish:Publish);
                steps.Add(new(phase, VerifyStatuses.Passed));
                phase = "Compare schema";
                var finalHistory = await NativeMigrations.HistoryAsync(connection, ct);
                if (!history.SequenceEqual(finalHistory))
                {
                    steps.Add(new(phase, VerifyStatuses.Failed, "Migration history differs after rollback."));
                    return Result(false, upChanged:changed);
                }
                var after = await CaptureAsync();
                var differences = SchemaCompareService.Compare(before, after, null).Where(item => item.Status != "Identical")
                    .Select(item => new VerifyDifference(item.Key, item.Type, DescribeDifference(item.Status))).ToArray();
                steps.Add(new(phase, differences.Length == 0 ? VerifyStatuses.Passed : VerifyStatuses.Failed,
                    $"{differences.Length} captured object(s) differ after rollback."));
                return Result(differences.Length == 0, differences, changed);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                steps.Add(new(phase, VerifyStatuses.Failed, ex is MigrationOutcomeUnknownException
                    ? "The database outcome is uncertain. Inspect the migration history and reconcile before retrying."
                    : "Verification failed. Check the database, grants and migration history before retrying."));
                return Result(false, upChanged:changed);
            }
        }

        async Task<MigrationVerificationView> VerifyLockedAsync()
        {
        try { await _runner.EnsureHistoryTableAsync(connectionString); }
        catch (Exception ex) { steps.Add(new("Connect to scratch database", VerifyStatuses.Failed, ex.Message)); return Result(false); }

        var alreadyApplied = (await _runner.GetAppliedVersionsAsync(connectionString)).Intersect(selected.Select(m => m.Version), StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (alreadyApplied.Length > 0)
        {
            steps.Add(new("Check migrations", VerifyStatuses.Failed,
                $"Already applied on the scratch database: {string.Join(", ", alreadyApplied)}. Refresh the scratch database from a source that does not have them (Clone Database), then verify again."));
            return Result(false);
        }
        steps.Add(new("Check migrations", VerifyStatuses.Passed, $"{selected.Count} migration(s) ready, each with an Up and a Down script."));

        // 2. Schema before.
        IReadOnlyDictionary<string, SchemaSnapshotObject> before;
        try { before = WithoutHistory(await SchemaCompareService.CaptureSchemaAsync(connectionString, null)); }
        catch (Exception ex) { steps.Add(new("Read schema before", VerifyStatuses.Failed, ex.Message)); return Result(false); }
        steps.Add(new("Read schema before", VerifyStatuses.Passed, $"{before.Count} objects."));

        // 3. Apply Up. If it fails part-way, undo whatever did get applied so the scratch database is not left half-migrated.
        IReadOnlyList<string> applied;
        try { applied = await _runner.RunUpAsync(connectionString, all, selected.Select(m => m.Version), DryRunMode.None, user, Publish); }
        catch (MigrationOutcomeUnknownException ex)
        {
            steps.Add(new("Apply Up", VerifyStatuses.Failed, ex.Message));
            steps.Add(new("Clean up", VerifyStatuses.Skipped, "The outcome is uncertain. Inspect database effects and migration history before attempting cleanup or another verification."));
            return Result(false);
        }
        catch (Exception ex)
        {
            steps.Add(new("Apply Up", VerifyStatuses.Failed, ex.Message));
            await TryUndoPartialAsync(connectionString, all, selected, steps, Publish);
            return Result(false);
        }
        steps.Add(new("Apply Up", VerifyStatuses.Passed, $"Applied {string.Join(", ", applied)}."));

        // 4. Schema after Up (informational: shows the migration actually changed something).
        var upChanged = 0;
        try
        {
            var afterUp = WithoutHistory(await SchemaCompareService.CaptureSchemaAsync(connectionString, null));
            upChanged = SchemaCompareService.Compare(before, afterUp, CompareOptions).Count(o => o.Status != "Identical");
            steps.Add(upChanged > 0
                ? new("Schema after Up", VerifyStatuses.Info, $"{upChanged} object(s) changed.")
                : new("Schema after Up", VerifyStatuses.Info, "No schema objects changed. If this migration only changes data, its Down script cannot be verified here."));
        }
        catch (Exception ex) { steps.Add(new("Schema after Up", VerifyStatuses.Skipped, ex.Message)); }

        // 5. Apply Down, newest first.
        try { await _runner.RollbackAppliedAsync(connectionString, all, applied, Publish); }
        catch (Exception ex)
        {
            steps.Add(new("Apply Down", VerifyStatuses.Failed, ex.Message));
            steps.Add(new("Compare schema", VerifyStatuses.Skipped, "The scratch database still has the migration applied."));
            return Result(false, upChanged: upChanged);
        }
        steps.Add(new("Apply Down", VerifyStatuses.Passed, $"Rolled back {string.Join(", ", applied.Reverse())}."));

        // 6. Schema after Down must equal the schema before.
        try
        {
            var afterDown = WithoutHistory(await SchemaCompareService.CaptureSchemaAsync(connectionString, null));
            var differences = SchemaCompareService.Compare(before, afterDown, CompareOptions)
                .Where(o => o.Status != "Identical")
                .Select(o => new VerifyDifference(o.Key, o.Type, DescribeDifference(o.Status))).ToArray();
            if (differences.Length == 0)
            {
                steps.Add(new("Compare schema", VerifyStatuses.Passed, "The schema after Down matches the schema before Up."));
                return Result(true, upChanged: upChanged);
            }
            steps.Add(new("Compare schema", VerifyStatuses.Failed, $"{differences.Length} object(s) differ after Down."));
            return Result(false, differences, upChanged);
        }
        catch (Exception ex)
        {
            steps.Add(new("Compare schema", VerifyStatuses.Failed, ex.Message));
            return Result(false, upChanged: upChanged);
        }
        }
    }

    // "Before" is the source side of the compare, "after Down" the destination.
    internal static string DescribeDifference(string status) => status switch
    {
        "SourceOnly" => "Missing after Down (it existed before Up)",
        "DestinationOnly" => "Left behind by Down (it did not exist before Up)",
        _ => "Changed by Up and not restored by Down",
    };

    private async Task TryUndoPartialAsync(string connectionString, IReadOnlyList<Migration> all, IReadOnlyList<Migration> selected, List<VerifyStep> steps, Func<string, Task> publish)
    {
        try
        {
            var leftovers = (await _runner.GetAppliedVersionsAsync(connectionString)).Intersect(selected.Select(m => m.Version), StringComparer.Ordinal).ToArray();
            if (leftovers.Length == 0) { steps.Add(new("Clean up", VerifyStatuses.Info, "Nothing was left applied.")); return; }
            await _runner.RollbackAppliedAsync(connectionString, all, leftovers, publish);
            steps.Add(new("Clean up", VerifyStatuses.Info, $"Rolled back the partially applied {string.Join(", ", leftovers)}."));
        }
        catch (Exception ex) { steps.Add(new("Clean up", VerifyStatuses.Failed, "Could not undo what was applied: " + ex.Message)); }
    }
}
