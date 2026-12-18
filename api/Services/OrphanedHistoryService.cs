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

    public async Task<OrphanedHistoryEntry[]> PreviewAsync(string connectionString,IReadOnlyList<Migration> files,CancellationToken ct)
    {
        await using var connection=new SqlConnection(connectionString);await connection.OpenAsync(ct);
        return Preview(await TargetMigrationJournal.IdentityAsync(connection,ct),files,await ReadAsync(connection,null,ct));
    }

    public async Task<string[]> DeleteAsync(string connectionString,Func<IReadOnlyList<Migration>> loadFiles,OrphanedHistorySelection[] selected,CancellationToken ct)
    {
        await using var connection=new SqlConnection(connectionString);await connection.OpenAsync(ct);
        await using var lease=await DatabaseWriteLock.AcquireAsync(connection,lockTimeout,ct);
        await TargetMigrationJournal.CheckOutstandingAsync(connection,ct);
        var identity=await TargetMigrationJournal.IdentityAsync(connection,ct);
        await using var transaction=(SqlTransaction)await connection.BeginTransactionAsync(System.Data.IsolationLevel.Serializable,ct);
        var history=await ReadAsync(connection,transaction,ct);
        // Reload the workspace library at confirmation time: a restored script
        // must never have its history removed using an older preview.
        var versions=ValidateSelection(Preview(identity,loadFiles(),history),selected);
        foreach(var version in versions) {
            var removed=await connection.ExecuteAsync(new CommandDefinition("DELETE FROM dbo.__schema_migrations WHERE version=@version",new {version},transaction,timeout,cancellationToken:ct));
            if(removed!=1)throw new InvalidOperationException("Migration history changed during deletion. Refresh the preview.");
        }
        try { await transaction.CommitAsync(ct); }
        catch(Exception ex) { throw new InvalidOperationException("Could not confirm history deletion. Refresh Fleet before retrying.",ex); }
        return versions;
    }

    private async Task<AppliedMigrationRow[]> ReadAsync(SqlConnection connection,SqlTransaction? transaction,CancellationToken ct)
    {
        if(await connection.ExecuteScalarAsync<int>(new CommandDefinition("SELECT CASE WHEN OBJECT_ID('dbo.__schema_migrations','U') IS NULL THEN 0 ELSE 1 END",transaction:transaction,commandTimeout:timeout,cancellationToken:ct))==0)return [];
        var rows=await connection.QueryAsync<(string Version,byte[] Hash,DateTime? AppliedAt,string? AppliedBy)>(new CommandDefinition(
            "SELECT version,hash,applied_at,applied_by FROM dbo.__schema_migrations"+(transaction is null?"":" WITH(UPDLOCK,HOLDLOCK)"),transaction:transaction,commandTimeout:timeout,cancellationToken:ct));
        return rows.Select(r=>new AppliedMigrationRow(r.Version,r.Hash,r.AppliedAt.HasValue?DateTime.SpecifyKind(r.AppliedAt.Value,DateTimeKind.Utc):null,r.AppliedBy)).ToArray();
    }
}
