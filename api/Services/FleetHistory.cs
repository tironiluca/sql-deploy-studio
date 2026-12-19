using System.Data.Common;
using Dapper;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

// Reading Fleet must not create deployment bookkeeping on a new target.
// Preview and confirmed deletion read the same columns and timestamp precision.
internal static class FleetHistory
{
    internal static string Table(string engine) => engine switch
    {
        DatabaseEngines.SqlServer => "dbo.__schema_migrations",
        DatabaseEngines.PostgreSql => "public.__schema_migrations",
        DatabaseEngines.MySql => "__schema_migrations",
        _ => throw new UnsupportedEngineException()
    };

    internal static async Task<AppliedMigrationRow[]?> ReadAsync(string engine, DbConnection connection,
        DbTransaction? transaction, int timeout, CancellationToken ct)
    {
        var exists = engine switch
        {
            DatabaseEngines.SqlServer => "SELECT CASE WHEN OBJECT_ID('dbo.__schema_migrations','U') IS NULL THEN 0 ELSE 1 END",
            DatabaseEngines.PostgreSql => "SELECT CASE WHEN pg_catalog.to_regclass('public.__schema_migrations') IS NULL THEN 0 ELSE 1 END",
            DatabaseEngines.MySql when connection.Database.Length > 0 =>
                "SELECT COUNT(*) FROM information_schema.tables WHERE table_schema=DATABASE() AND table_name='__schema_migrations' AND table_type='BASE TABLE'",
            _ => throw new InvalidOperationException("Choose a database for this connection.")
        };
        CommandDefinition Command(string sql) => new(sql, transaction:transaction, commandTimeout:timeout, cancellationToken:ct);
        if (await connection.ExecuteScalarAsync<int>(Command(exists)) == 0) return null;
        var locks = transaction is null ? "" : engine == DatabaseEngines.SqlServer ? " WITH(UPDLOCK,HOLDLOCK)" : " FOR UPDATE";
        var rows = await connection.QueryAsync<(string Version, byte[] Hash, DateTime? AppliedAt, string? AppliedBy)>(
            Command($"SELECT version,hash,applied_at,applied_by FROM {Table(engine)}{locks}"));
        return rows.Select(row => new AppliedMigrationRow(row.Version, row.Hash,
            row.AppliedAt is { } time ? DateTime.SpecifyKind(time, DateTimeKind.Utc) : null, row.AppliedBy)).ToArray();
    }
}
