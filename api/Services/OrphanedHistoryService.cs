using SqlDeploy.Api.Models;
using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;

namespace SqlDeploy.Api.Services;

public sealed record OrphanedHistoryEntry(string Version,string Revision,DateTime? AppliedAt,string? AppliedBy);
public sealed record OrphanedHistorySelection(string Version,string Revision);
public sealed record OrphanedHistoryRequest(Guid TargetId,OrphanedHistorySelection[] Entries,bool Confirmed=false);

public sealed class OrphanedHistoryService(IConfiguration configuration)
{
    private readonly int timeout=Math.Clamp(configuration.GetValue("Deployment:SqlCommandTimeoutSeconds",120),1,3600);
    private readonly int lockTimeout=Math.Clamp(configuration.GetValue("Deployment:DatabaseLockTimeoutSeconds",30),1,600);

    internal static OrphanedHistoryEntry[] Preview(DatabaseIdentity identity,IReadOnlyList<Migration> files,IReadOnlyList<AppliedMigrationRow> history)
    {
        var known=files.Select(m=>m.Version).ToHashSet(StringComparer.Ordinal);
        return history.Where(row=>!known.Contains(row.Version)).OrderBy(row=>row.Version,StringComparer.Ordinal)
            .Select(row=>new OrphanedHistoryEntry(row.Version,ReleaseService.Hash(JsonSerializer.Serialize(new {
                identity,row.Version,Hash=Convert.ToHexString(row.Hash),row.AppliedAt,row.AppliedBy
            })),row.AppliedAt,row.AppliedBy)).ToArray();
    }

    internal static void ValidateRequest(OrphanedHistoryRequest request)
    {
        if(!request.Confirmed)throw new InvalidOperationException("Confirm deletion of the selected orphaned history entries.");
        if(request.TargetId==Guid.Empty || request.Entries is not {Length:>0 and <=1000}
            || request.Entries.Any(e=>e is null || string.IsNullOrWhiteSpace(e.Version) || e.Version.Length>64 || e.Revision is null || e.Revision.Length!=64 || !e.Revision.All(char.IsAsciiHexDigit))
            || request.Entries.Select(e=>e.Version).Distinct(StringComparer.Ordinal).Count()!=request.Entries.Length)
            throw new InvalidOperationException("Select 1 to 1000 distinct entries from the orphaned history preview.");
    }

    internal static string[] ValidateSelection(OrphanedHistoryEntry[] current,OrphanedHistorySelection[] selected)
    {
        foreach(var entry in selected) {
            var row=current.SingleOrDefault(r=>r.Version==entry.Version);
            if(row is null || row.Revision!=entry.Revision)
                throw new InvalidOperationException($"Orphaned history for {entry.Version} changed or its script was restored. Refresh the preview before deleting history.");
        }
        return selected.Select(e=>e.Version).ToArray();
    }

    public async Task<OrphanedHistoryEntry[]> PreviewAsync(string connectionString, IReadOnlyList<Migration> files, CancellationToken ct,
        string engine = DatabaseEngines.SqlServer)
    {
        await using var connection = TargetConnections.Create(engine, connectionString);
        await connection.OpenAsync(ct);
        var identity = connection is SqlConnection sql ? await TargetMigrationJournal.IdentityAsync(sql, ct)
            : await NativeMigrations.IdentityAsync(connection, ct);
        return Preview(identity, files, await FleetHistory.ReadAsync(engine, connection, null, timeout, ct) ?? []);
    }

    public async Task<string[]> DeleteAsync(string connectionString, Func<IReadOnlyList<Migration>> loadFiles, OrphanedHistorySelection[] selected,
        CancellationToken ct, string engine = DatabaseEngines.SqlServer)
    {
        await using var connection = TargetConnections.Create(engine, connectionString);
        await connection.OpenAsync(ct);
        var sql = connection as SqlConnection;
        await using var lease = sql is not null ? await DatabaseWriteLock.AcquireAsync(sql, lockTimeout, ct)
            : await NativeMigrations.LockAsync(connection, lockTimeout, ct);
        if (sql is not null) await TargetMigrationJournal.CheckOutstandingAsync(sql, ct);
        else await NativeMigrations.CheckOutstandingAsync(connection, ct);
        var identity = sql is not null ? await TargetMigrationJournal.IdentityAsync(sql, ct)
            : await NativeMigrations.IdentityAsync(connection, ct);
        await using var transaction = await connection.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
        var history = await FleetHistory.ReadAsync(engine, connection, transaction, timeout, ct) ?? [];
        // Reload the workspace library at confirmation time: a restored script
        // must never have its history removed using an older preview.
        var versions = ValidateSelection(Preview(identity, loadFiles(), history), selected);
        foreach (var version in versions)
        {
            var removed = await connection.ExecuteAsync(new CommandDefinition(
                $"DELETE FROM {FleetHistory.Table(engine)} WHERE version=@version", new {version}, transaction, timeout, cancellationToken:ct));
            if (removed != 1) throw new InvalidOperationException("Migration history changed during deletion. Refresh the preview.");
        }
        try { await transaction.CommitAsync(ct); }
        catch (Exception ex) { throw new InvalidOperationException("Could not confirm history deletion. Refresh Fleet before retrying.", ex); }
        return versions;
    }
}
