using Microsoft.Data.SqlClient;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

public static class MigrationStates
{
    // Applied here and the stored hash matches the file's Up script.
    public const string Applied = "Applied";
    // A migration file this target has not applied yet.
    public const string Pending = "Pending";
    // Applied here, but the file's Up script has since changed (the next Apply
    // would stop with "Drift detected").
    public const string Drifted = "Drifted";
    // Applied here, but no migration file with that version exists any more.
    public const string Orphaned = "Orphaned";
}

public sealed record AppliedMigrationRow(string Version, byte[] Hash, DateTime? AppliedAt, string? AppliedBy);
public sealed record MigrationStatusRequest(Guid[]? TargetIds, string[]? Tags);
public sealed record MigrationColumnView(string Version, string File, bool HasDown, bool Duplicate, bool MissingFile);
public sealed record MigrationCellView(string State, DateTime? AppliedAt, string? AppliedBy);
public sealed record MigrationTargetStatusView(Guid TargetId, string TargetName, string[] Tags, string? Error, bool HasHistoryTable,
    Dictionary<string, MigrationCellView> Cells, int Applied, int Pending, int Drifted, int Orphaned);
public sealed record MigrationStatusView(MigrationColumnView[] Migrations, MigrationTargetStatusView[] Targets, DateTime GeneratedAt);

public static class MigrationStatusCalculator
{
    // One cell per version that is either a file or applied on this target.
    public static Dictionary<string, MigrationCellView> Cells(IReadOnlyList<Migration> files, IReadOnlyList<AppliedMigrationRow> applied)
    {
        var appliedByVersion = applied.GroupBy(a => a.Version, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var cells = new Dictionary<string, MigrationCellView>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            if (cells.ContainsKey(file.Version)) continue; // duplicate file versions share one column
            cells[file.Version] = appliedByVersion.TryGetValue(file.Version, out var row)
                ? new(row.Hash.AsSpan().SequenceEqual(file.Sha256) ? MigrationStates.Applied : MigrationStates.Drifted, row.AppliedAt, row.AppliedBy)
                : new(MigrationStates.Pending, null, null);
        }
        foreach (var row in appliedByVersion.Values.Where(r => !cells.ContainsKey(r.Version)))
            cells[row.Version] = new(MigrationStates.Orphaned, row.AppliedAt, row.AppliedBy);
        return cells;
    }

    // Columns are every file version plus any version applied somewhere that no
    // file has, in the same ordinal order the runner applies them.
    public static MigrationColumnView[] Columns(IReadOnlyList<Migration> files, IEnumerable<string> orphanVersions)
    {
        var columns = new List<MigrationColumnView>();
        foreach (var group in files.GroupBy(f => f.Version, StringComparer.Ordinal))
        {
            var first = group.First();
            columns.Add(new(group.Key, first.FileName, !string.IsNullOrWhiteSpace(first.DownSql), group.Count() > 1, false));
        }
        var known = columns.Select(c => c.Version).ToHashSet(StringComparer.Ordinal);
        foreach (var version in orphanVersions.Distinct(StringComparer.Ordinal).Where(v => !known.Contains(v)))
            columns.Add(new(version, string.Empty, false, false, true));
        return columns.OrderBy(c => c.Version, StringComparer.Ordinal).ToArray();
    }

    public static MigrationTargetStatusView Summarize(Target target, bool hasHistory, string? error, Dictionary<string, MigrationCellView> cells)
        => new(target.Id, target.Name, target.Tags, error, hasHistory, cells,
            cells.Values.Count(c => c.State == MigrationStates.Applied), cells.Values.Count(c => c.State == MigrationStates.Pending),
            cells.Values.Count(c => c.State == MigrationStates.Drifted), cells.Values.Count(c => c.State == MigrationStates.Orphaned));
}

// Read-only: it never creates dbo.__schema_migrations (a target that has not run
// a deployment yet simply has every migration Pending).
public sealed class MigrationStatusService
{
    private readonly CryptoService _crypto;
    private readonly int _maxConcurrency;

    public MigrationStatusService(CryptoService crypto, IConfiguration configuration)
    {
        _crypto = crypto;
        _maxConcurrency = Math.Clamp(configuration.GetValue<int?>("Deployment:MaxConcurrentTargets") ?? 10, 1, 64);
    }

    public async Task<MigrationStatusView> BuildAsync(IReadOnlyList<Target> targets, IReadOnlyList<Migration> files, CancellationToken ct = default)
    {
        using var gate = new SemaphoreSlim(_maxConcurrency);
        var reads = await Task.WhenAll(targets.Select(async target =>
        {
            await gate.WaitAsync(ct);
            try { return await ReadAsync(target, ct); }
            finally { gate.Release(); }
        }));

        var orphanVersions = reads.SelectMany(r => r.Applied.Select(a => a.Version)).Distinct(StringComparer.Ordinal)
            .Where(v => files.All(f => f.Version != v));
        var columns = MigrationStatusCalculator.Columns(files, orphanVersions);
        var views = reads.Select(r => MigrationStatusCalculator.Summarize(r.Target, r.HasHistory, r.Error,
            r.Error is null ? MigrationStatusCalculator.Cells(files, r.Applied) : new())).OrderBy(v => v.TargetName, StringComparer.OrdinalIgnoreCase).ToArray();
        return new MigrationStatusView(columns, views, DateTime.UtcNow);
    }

    private sealed record TargetRead(Target Target, bool HasHistory, IReadOnlyList<AppliedMigrationRow> Applied, string? Error);

    private async Task<TargetRead> ReadAsync(Target target, CancellationToken ct)
    {
        try
        {
            await using var conn = new SqlConnection(_crypto.Decrypt(target.EncryptedConnectionString));
            await conn.OpenAsync(ct);
            await using (var exists = new SqlCommand("SELECT CASE WHEN OBJECT_ID('dbo.__schema_migrations','U') IS NULL THEN 0 ELSE 1 END", conn) { CommandTimeout = 30 })
            {
                if (Convert.ToInt32(await exists.ExecuteScalarAsync(ct)) == 0) return new(target, false, [], null);
            }
            var rows = new List<AppliedMigrationRow>();
            await using var cmd = new SqlCommand("SELECT version, hash, applied_at, applied_by FROM dbo.__schema_migrations", conn) { CommandTimeout = 30 };
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                rows.Add(new(reader.GetString(0), (byte[])reader.GetValue(1),
                    reader.IsDBNull(2) ? null : DateTime.SpecifyKind(reader.GetDateTime(2), DateTimeKind.Utc),
                    reader.IsDBNull(3) ? null : reader.GetString(3)));
            return new(target, true, rows, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return new(target, false, [], ex.Message);
        }
    }
}
