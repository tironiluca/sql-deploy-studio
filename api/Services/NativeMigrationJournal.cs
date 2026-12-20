using System.Data.Common;
using System.Diagnostics;
using Dapper;
using Npgsql;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

// Native sessions are never pooled. Both advisory locks are owned by the
// connection and survive the individual migration transactions.
internal static partial class NativeMigrations
{
    internal static string HistoryTable(DbConnection db) => db is NpgsqlConnection ? "public.__schema_migrations" : "__schema_migrations";
    private static string Journal(DbConnection db) => db is NpgsqlConnection ? "public.__schema_migration_steps" : "__schema_migration_steps";
    private static string Utc(DbConnection db) => db is NpgsqlConnection ? "(clock_timestamp() AT TIME ZONE 'UTC')" : "UTC_TIMESTAMP(6)";
    private static CommandDefinition Cmd(string sql, CancellationToken ct, object? args = null, DbTransaction? tx = null, int timeout = 30)
        => new(sql, args, tx, commandTimeout:timeout, cancellationToken:ct);

    internal static async Task<DatabaseIdentity> IdentityAsync(DbConnection connection, CancellationToken ct)
    {
        var row = await connection.QuerySingleAsync<(string Server, string Database)>(Cmd(connection is NpgsqlConnection
            ? "SELECT concat('postgresql://',inet_server_addr(),':',inet_server_port()), current_database()"
            : "SELECT CONCAT('mysql://',@@server_uuid), DATABASE()", ct));
        if (string.IsNullOrEmpty(row.Database)) throw new InvalidOperationException("Choose a database before planning migrations.");
        return new(row.Server, row.Database);
    }

    internal static async Task<IAsyncDisposable> LockAsync(DbConnection connection, int seconds, CancellationToken ct)
    {
        // PostgreSQL advisory keys already have database scope. MySQL named
        // locks are server-wide, so derive a bounded key for this database.
        if (connection is NpgsqlConnection)
        {
            const long lockId = 0x53514C4445504C;
            var started = Stopwatch.GetTimestamp();
            while (!await connection.ExecuteScalarAsync<bool>(Cmd("SELECT pg_catalog.pg_try_advisory_lock(@lockId)", ct, new { lockId })))
            {
                if (Stopwatch.GetElapsedTime(started).TotalSeconds >= seconds)
                    throw new InvalidOperationException("Timed out waiting for the PostgreSQL deployment lock.");
                await Task.Delay(150, ct);
            }
            return new NativeLease(connection, "SELECT pg_catalog.pg_advisory_unlock(@lockId)", new { lockId });
        }
        var database = await connection.ExecuteScalarAsync<string>(Cmd("SELECT DATABASE()", ct));
        if (string.IsNullOrEmpty(database)) throw new InvalidOperationException("Choose a database before deploying migrations.");
        var key = "SqlDeploy:" + ReleaseService.Hash(database.ToUpperInvariant())[..50];
        if (await connection.ExecuteScalarAsync<int?>(Cmd("SELECT GET_LOCK(@key,@seconds)", ct, new {key,seconds}, timeout:seconds+5)) != 1)
            throw new InvalidOperationException("Could not obtain the MySQL deployment lock.");
        return new NativeLease(connection, "SELECT RELEASE_LOCK(@key)", new {key});
    }

    private sealed class NativeLease(DbConnection connection, string sql, object args) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            // A broken session has already lost its advisory lock. Never mask
            // an uncertain outcome with a second error from lock cleanup.
            try { await connection.ExecuteScalarAsync(Cmd(sql, CancellationToken.None, args, timeout:5)); }
            catch { await connection.CloseAsync(); }
        }
    }

    private static Task<bool> ExistsAsync(DbConnection connection, string name, CancellationToken ct) =>
        connection.ExecuteScalarAsync<bool>(Cmd(connection is NpgsqlConnection
            ? "SELECT pg_catalog.to_regclass('public.' || @name) IS NOT NULL"
            : "SELECT EXISTS(SELECT 1 FROM information_schema.tables WHERE table_schema=DATABASE() AND table_name=@name)",
            ct, new {name}));

    internal static async Task CheckOutstandingAsync(DbConnection connection, CancellationToken ct)
    {
        if (await ExistsAsync(connection,"__schema_migration_steps",ct) &&
            await connection.ExecuteScalarAsync<int>(Cmd($"SELECT COUNT(*) FROM {Journal(connection)} WHERE state='Running'",ct)) != 0)
            throw new InvalidOperationException("Reconcile pending migration receipts before writing to this database.");
    }

    internal static async Task<PlanHistory[]> HistoryAsync(DbConnection connection, CancellationToken ct)
    {
        if (!await ExistsAsync(connection, "__schema_migrations", ct)) return [];
        var entries = await connection.QueryAsync<(string Version, byte[] Hash)>(Cmd(
            $"SELECT version,hash FROM {HistoryTable(connection)} ORDER BY id", ct));
        return entries.Select(item => new PlanHistory(item.Version, Convert.ToHexString(item.Hash))).ToArray();
    }

    private static async Task EnsureAsync(DbConnection db, CancellationToken ct, DbTransaction? tx = null)
    {
        var pg = db is NpgsqlConnection;
        var suffix = pg ? "" : " ENGINE=InnoDB DEFAULT CHARACTER SET=utf8mb4 COLLATE=utf8mb4_bin";
        var binary = pg ? "bytea" : "binary(32)";
        var date = pg ? "timestamp without time zone" : "datetime(6)";
        var sequence = pg ? "bigserial" : "bigint AUTO_INCREMENT";
        if (tx is not null || !await ExistsAsync(db, "__schema_migrations", ct))
            await db.ExecuteAsync(Cmd($"""
                CREATE TABLE IF NOT EXISTS {HistoryTable(db)}(
                    id {sequence} UNIQUE, version varchar(64) PRIMARY KEY,
                    hash {binary} NOT NULL, applied_at {date} NOT NULL, applied_by varchar(255))
                {suffix}
                """, ct, tx:tx));
        if (tx is not null) return;
        if (!await ExistsAsync(db,"__schema_migration_steps",ct))
            await db.ExecuteAsync(Cmd($"""
                CREATE TABLE IF NOT EXISTS {Journal(db)}(
                    step_id varchar(32) PRIMARY KEY, operation_id varchar(32) NOT NULL,
                    version varchar(64) NOT NULL, direction varchar(4) NOT NULL,
                    migration_hash {binary} NOT NULL, script_hash {binary} NOT NULL,
                    state varchar(32) NOT NULL, started_at {date} NOT NULL, finished_at {date})
                {suffix}
                """, ct));
    }

    private static Task StartReceiptAsync(DbConnection db, Guid id, Guid operationId, Migration migration, string direction, CancellationToken ct) =>
        db.ExecuteAsync(Cmd($"""
            INSERT INTO {Journal(db)} (step_id,operation_id,version,direction,migration_hash,script_hash,state,started_at)
            VALUES (@step,@operation,@version,@direction,@hash,@script,'Running',{Utc(db)})
            """,ct,new {step=id.ToString("N"),operation=operationId.ToString("N"),version=migration.Version,
                direction,hash=migration.Sha256,script=TargetMigrationJournal.ScriptHash(migration,direction)}));

    private static async Task CompleteReceiptAsync(DbConnection db, Guid id, string state, CancellationToken ct, DbTransaction? tx = null)
    {
        var changed = await db.ExecuteAsync(Cmd(
            $"UPDATE {Journal(db)} SET state=@state,finished_at={Utc(db)} WHERE step_id=@step AND state='Running'",
            ct,new {state,step=id.ToString("N")},tx));
        if (changed != 1) throw new InvalidOperationException("The migration receipt changed during execution.");
    }

    internal static async Task<MigrationReceipt?> ReadReceiptAsync(DbConnection db, Guid step, CancellationToken ct)
    {
        if (!await ExistsAsync(db,"__schema_migration_steps",ct)) return null;
        var row = await db.QuerySingleOrDefaultAsync<(string Operation, string Version, string Direction, byte[] Hash, byte[] Script, string State, DateTime? Finished)>(
            Cmd($"SELECT operation_id,version,direction,migration_hash,script_hash,state,finished_at FROM {Journal(db)} WHERE step_id=@step",
                ct, new { step=step.ToString("N") }));
        return row.Operation is null ? null : new MigrationReceipt { StepId=step, OperationId=Guid.ParseExact(row.Operation,"N"),
            Version=row.Version, Direction=row.Direction, MigrationHash=row.Hash, ScriptHash=row.Script, State=row.State, FinishedAtUtc=row.Finished };
    }

    internal static async Task<bool> HistoryMatchesAsync(DbConnection db, DeploymentStep step, CancellationToken ct)
    {
        if (!await ExistsAsync(db,"__schema_migrations",ct)) return false;
        var hash = await db.QuerySingleOrDefaultAsync<byte[]>(Cmd($"SELECT hash FROM {HistoryTable(db)} WHERE version=@version",ct,new {version=step.Version}));
        return step.Direction == "Down" ? hash is null : hash is not null && Convert.ToHexString(hash) == step.MigrationHash;
    }

    internal static Task ReviewAsync(DbConnection db, Guid step, Guid operation, CancellationToken ct) =>
        db.ExecuteAsync(Cmd($"UPDATE {Journal(db)} SET state='Reviewed',finished_at={Utc(db)} WHERE step_id=@step AND operation_id=@operation AND state='Running'",
            ct,new {step=step.ToString("N"),operation=operation.ToString("N")}));
}
