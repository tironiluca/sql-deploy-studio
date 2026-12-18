using System.Data;
using System.Numerics;
using Microsoft.Data.SqlClient;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

public sealed partial class DatabaseCloneService
{
    private const int CommandTimeoutSeconds = 120;
    private const int TableRowBudget = 1_000_000;
    private readonly SchemaCompareService schema;
    private readonly int lockTimeout;
    public DatabaseCloneService(SchemaCompareService schema, IConfiguration? configuration = null)
    {
        this.schema = schema;
        lockTimeout = Math.Clamp(configuration?.GetValue("Deployment:DatabaseLockTimeoutSeconds", 30) ?? 30, 1, 600);
    }

    public sealed record ClonePreviewTable(string Schema, string Name, bool HasIdentity, long RowCount);
    public sealed record ClonePreviewResult(bool DestinationIsEmpty, IReadOnlyList<ClonePreviewTable> Tables);

    internal const string ContainsObjects = """
        EXISTS (SELECT 1 FROM sys.objects WHERE is_ms_shipped=0 AND parent_object_id=0)
        OR EXISTS (SELECT 1 FROM sys.schemas WHERE schema_id>4 AND schema_id NOT BETWEEN 16384 AND 16393)
        OR EXISTS (SELECT 1 FROM sys.types WHERE is_user_defined=1)
        """;

    internal static async Task<bool> IsEmptyDestinationAsync(SqlConnection destination, CancellationToken ct)
    {
        await using var command = new SqlCommand($"SELECT CASE WHEN DB_ID()<=4 OR {ContainsObjects} THEN 0 ELSE 1 END", destination);
        return (int)(await command.ExecuteScalarAsync(ct))! == 1;
    }

    public async Task<ClonePreviewResult> PreviewAsync(string sourceConnectionString, string? destinationConnectionString, CancellationToken cancellationToken = default)
    {
        const string sql = """
            SELECT s.name,t.name,CONVERT(bit,OBJECTPROPERTY(t.object_id,'TableHasIdentity')),COALESCE(SUM(p.rows),0)
            FROM sys.tables t JOIN sys.schemas s ON s.schema_id=t.schema_id
            LEFT JOIN sys.partitions p ON p.object_id=t.object_id AND p.index_id IN (0,1)
            WHERE t.is_ms_shipped=0 GROUP BY s.name,t.name,t.object_id ORDER BY s.name,t.name;
            """;
        await using var source = new SqlConnection(sourceConnectionString);
        await source.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, source);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var tables = new List<ClonePreviewTable>();
        while (await reader.ReadAsync(cancellationToken))
            tables.Add(new(reader.GetString(0), reader.GetString(1), reader.GetBoolean(2), reader.GetInt64(3)));
        if (destinationConnectionString is null) return new(true, tables);
        await using var destination = new SqlConnection(destinationConnectionString);
        await destination.OpenAsync(cancellationToken);
        return new(await IsEmptyDestinationAsync(destination, cancellationToken), tables);
    }

    internal static async Task RequireSnapshotAsync(SqlConnection source, CancellationToken ct)
    {
        await using var command = new SqlCommand("SELECT snapshot_isolation_state FROM sys.databases WHERE database_id=DB_ID()", source);
        if (Convert.ToInt32(await command.ExecuteScalarAsync(ct)) != 1)
            throw new InvalidOperationException("Snapshot copying requires ALLOW_SNAPSHOT_ISOLATION to be ON. Choose Read committed (no snapshot) or a snapshot-enabled source.");
    }

    private static async Task<IsolationLevel> ResolveSourceIsolationAsync(SqlConnection source, bool copyRows, bool useReadCommitted, CancellationToken ct)
    {
        if (!copyRows || useReadCommitted) return IsolationLevel.ReadCommitted;
        await RequireSnapshotAsync(source, ct);
        return IsolationLevel.Snapshot;
    }

    private sealed record CloneTable(CloneTableKey Key, List<string> Columns, bool Identity, string? LastValue, string? Increment)
    {
        internal string Name => Qualified(Key.Schema, Key.Name);
        internal string ColumnList => string.Join(", ", Columns.Select(SandboxAccess.Quote));
        // On a freshly created, empty table DBCC RESEED supplies the next value itself.
        internal string? Reseed(long rows) => LastValue is null ? null :
            $"DBCC CHECKIDENT ({Literal(Name)}, RESEED, {(rows == 0 ? (BigInteger.Parse(LastValue) + BigInteger.Parse(Increment!)).ToString() : LastValue)}) WITH NO_INFOMSGS;";
    }

    private static async Task<List<CloneTable>> ReadTablesAsync(SqlConnection source, SqlTransaction tx, CancellationToken ct)
    {
        const string sql = """
            SELECT s.name,t.name,c.name,ic.column_id,CONVERT(varchar(50),ic.last_value),CONVERT(varchar(50),ic.increment_value)
            FROM sys.tables t JOIN sys.schemas s ON s.schema_id=t.schema_id
            LEFT JOIN sys.identity_columns ic ON ic.object_id=t.object_id
            LEFT JOIN sys.columns c ON c.object_id=t.object_id AND c.is_computed=0 AND c.system_type_id<>189
                AND c.generated_always_type=0 AND c.is_hidden=0
            WHERE t.is_ms_shipped=0 ORDER BY s.name,t.name,c.column_id;
            """;
        await using var command = new SqlCommand(sql, source, tx);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var tables = new Dictionary<CloneTableKey, CloneTable>();
        while (await reader.ReadAsync(ct))
        {
            var key = new CloneTableKey(reader.GetString(0), reader.GetString(1));
            if (!tables.TryGetValue(key, out var table))
                tables[key] = table = new(key, [], !reader.IsDBNull(3), reader.IsDBNull(4) ? null : reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5));
            if (!reader.IsDBNull(2)) table.Columns.Add(reader.GetString(2));
        }
        return tables.Values.ToList();
    }

    public async Task<(int TableCount, long RowCount)> CloneAsync(string sourceConnectionString, string destinationConnectionString,
        IReadOnlyCollection<(string Schema, string Name)>? dataTables = null, CancellationToken cancellationToken = default, CloneCopyOptions? options = null)
    {
        var ct = cancellationToken;
        await using var source = new SqlConnection(sourceConnectionString);
        await using var destination = new SqlConnection(destinationConnectionString);
        await source.OpenAsync(ct);
        await destination.OpenAsync(ct);
        var from = await TargetMigrationJournal.IdentityAsync(source, ct);
        var to = await TargetMigrationJournal.IdentityAsync(destination, ct);
        if (SandboxAccess.Key(from.Server, from.Database) == SandboxAccess.Key(to.Server, to.Database))
            throw new InvalidOperationException("Source and destination resolve to the same physical database.");
        await using var writeLock = await DatabaseWriteLock.AcquireAsync(destination, lockTimeout, ct);
        await TargetMigrationJournal.CheckOutstandingAsync(destination, ct);
        if (!await IsEmptyDestinationAsync(destination, ct))
            throw new InvalidOperationException("Select an empty destination user database.");

        var request = options?.Spec.Request;
        var sourceIsolation = await ResolveSourceIsolationAsync(source, dataTables?.Count != 0, request?.UseReadCommitted == true, ct);
        if (options is not null)
        {
            await using var marker = new SqlCommand("CREATE TABLE dbo.__sql_deploy_sandbox(job_id uniqueidentifier NOT NULL PRIMARY KEY); INSERT dbo.__sql_deploy_sandbox VALUES(@id);", destination);
            marker.Parameters.AddWithValue("@id", options.JobId);
            await marker.ExecuteNonQueryAsync(ct);
        }
        await using var tx = (SqlTransaction)await destination.BeginTransactionAsync(ct);
        async Task Execute(string sql)
        {
            await using var command = new SqlCommand(sql, destination, tx) { CommandTimeout = CommandTimeoutSeconds };
            await command.ExecuteNonQueryAsync(ct);
        }
        async Task<long> Copy(CloneTable table, SqlDataReader reader)
        {
            if (table.Columns.Count == 0)
            {
                long rows = 0;
                while (await reader.ReadAsync(ct)) { await Execute($"INSERT {table.Name} DEFAULT VALUES;"); rows++; }
                return rows;
            }
            using var bulk = new SqlBulkCopy(destination, SqlBulkCopyOptions.KeepIdentity | SqlBulkCopyOptions.KeepNulls | SqlBulkCopyOptions.TableLock, tx)
            {
                DestinationTableName = table.Name, BulkCopyTimeout = CommandTimeoutSeconds, EnableStreaming = true
            };
            foreach (var column in table.Columns) bulk.ColumnMappings.Add(column, column);
            await bulk.WriteToServerAsync(reader, ct);
            return bulk.RowsCopied64;
        }
        var result = await TransferAsync(source, sourceIsolation, dataTables?.Select(t => new CloneTableKey(t.Schema,t.Name)).ToHashSet(),
            request?.ExcludedTables ?? [], request?.Filters ?? [], request?.Masks ?? [], options?.Spec.MaskSalt ?? "",
            Execute, Copy, options?.Progress, options is not null, options is null ? null : TableRowBudget, ct);
        await tx.CommitAsync(ct);
        return result;
    }

    private async Task<(int TableCount, long RowCount)> TransferAsync(SqlConnection source, IsolationLevel sourceIsolation, HashSet<CloneTableKey>? selected,
        CloneTableKey[] excluded, CloneRowFilter[] filters, CloneMask[] masks, string salt, Func<string,Task> execute,
        Func<CloneTable,SqlDataReader,Task<long>> copy, Func<string,int,long,Task>? progress, bool sandboxRules, int? rowBudget,
        CancellationToken ct, bool includeLocalSynonyms = false)
    {
        // These settings apply only to the source session. Yield to schema changes and deadlocks.
        await using (var settings = new SqlCommand("SET DEADLOCK_PRIORITY LOW; SET LOCK_TIMEOUT 3000;", source))
            await settings.ExecuteNonQueryAsync(ct);
        await using var sourceTx = (SqlTransaction)await source.BeginTransactionAsync(sourceIsolation, ct);
        if (sandboxRules)
        {
            const string sql = """
                IF OBJECT_ID(N'dbo.__sql_deploy_sandbox',N'U') IS NOT NULL OR EXISTS
                (SELECT 1 FROM sys.tables WHERE is_ms_shipped=0 AND (temporal_type<>0 OR is_memory_optimized=1))
                THROW 51000, 'Unsupported managed sandbox, temporal or memory-optimized source.', 1;
                """;
            await using var supported = new SqlCommand(sql, source, sourceTx);
            await supported.ExecuteNonQueryAsync(ct);
        }
        var catalog = await ReadTablesAsync(source, sourceTx, ct);
        // Existing API clients can submit case-insensitive table keys. Delimited,
        // quoted components also distinguish dots and brackets inside identifiers.
        var names = catalog.ToLookup(t => t.Name, t => t.Key, StringComparer.OrdinalIgnoreCase);
        CloneTableKey Resolve(CloneTableKey key)
        {
            var matches = names[Qualified(key.Schema, key.Name)].ToArray();
            if (matches.Length != 1) throw new InvalidOperationException("A selected table is missing or ambiguous. Refresh the preview.");
            return matches[0];
        }
        selected = selected?.Select(Resolve).ToHashSet();
        var omitted = excluded.Select(Resolve).ToHashSet();
        if (selected?.Overlaps(omitted) == true) throw new InvalidOperationException("An excluded table cannot also supply data.");
        var tables = catalog.Where(t => !omitted.Contains(t.Key)).ToArray();
        var plan = await schema.BuildClonePlanAsync(source, sourceTx, [..omitted], ct, includeLocalSynonyms);
        if (sandboxRules) SandboxSchemaPolicy.Validate(plan.BeforeData.Concat(plan.AfterData), plan.Synonyms.Count > 0);
        if (progress is not null) await progress("Creating schema", 0, 0);
        foreach (var sql in plan.BeforeData) await execute(sql);

        long total = 0;
        int copied = 0;
        foreach (var table in tables.Where(t => selected is null || selected.Contains(t.Key)))
        {
            var selection = filters.Length == 0 && masks.Length == 0 ? null :
                await CloneCopyRules.SelectAsync(source, sourceTx, table.Key.Schema, table.Key.Name, [..table.Columns], filters, masks, salt, ct);
            var columns = table.Columns.Count == 0 ? "1" : selection?.Columns ?? table.ColumnList;
            var limit = rowBudget is int max ? $"TOP ({max + 1}) " : "";
            await using var query = new SqlCommand($"SELECT {limit}{columns} FROM {table.Name}{selection?.Where} OPTION (MAXDOP 1);", source, sourceTx) { CommandTimeout = CommandTimeoutSeconds };
            if (selection is not null) query.Parameters.AddRange(selection.Parameters);
            long rows;
            await using (var reader = await query.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct))
                rows = await copy(table, reader);
            if (rows > rowBudget) throw new InvalidOperationException("A table exceeds the one-million-row budget. Refine its subset.");
            if (table.Reseed(rows) is { } reseed) await execute(reseed);
            total += rows;
            if (progress is not null) await progress("Copying rows", ++copied, total);
        }
        await sourceTx.CommitAsync(ct); // End source reads before building destination indexes and constraints.
        foreach (var sql in plan.AfterData) await execute(sql);
        if (sandboxRules)
        {
            if (progress is not null) await progress("Validating constraints", copied, total);
            foreach (var table in tables) await execute($"ALTER TABLE {table.Name} WITH CHECK CHECK CONSTRAINT ALL;");
        }
        return (tables.Length, total);
    }

    private static string Qualified(string schema, string name) => $"{SandboxAccess.Quote(schema)}.{SandboxAccess.Quote(name)}";
    private static string Literal(string value) => "N'" + value.Replace("'", "''") + "'";
}
