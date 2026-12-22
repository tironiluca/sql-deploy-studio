using Dapper;
using Microsoft.Data.SqlClient;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

public sealed record ImpactCaptureResult(DatabaseIdentity Identity, ImpactCatalog Catalog);

public sealed partial class ImpactCapture
{
    private readonly Func<string, bool, CancellationToken, Task<ImpactCaptureResult>> capture;
    public ImpactCapture() { capture = CaptureAsync; }
    internal ImpactCapture(Func<string, bool, CancellationToken, Task<ImpactCaptureResult>> capture) { this.capture = capture; }
    public Task<ImpactCaptureResult> ReadAsync(string connection, bool blocking, CancellationToken ct, string engine = DatabaseEngines.SqlServer) =>
        engine == DatabaseEngines.SqlServer ? capture(connection, blocking, ct) : CaptureNativeAsync(engine,connection,blocking,ct);

    private static async Task<ImpactCaptureResult> CaptureAsync(string connectionString, bool blocking, CancellationToken ct)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct);
        CommandDefinition Command(string sql) => new(sql, commandTimeout: 30, cancellationToken: ct);
        if (await connection.ExecuteScalarAsync<int?>(Command("SELECT HAS_PERMS_BY_NAME(DB_NAME(),'DATABASE','VIEW DEFINITION')")) != 1)
            throw new UnauthorizedAccessException("Impact capture requires database metadata visibility.");
        var identity = await TargetMigrationJournal.IdentityAsync(connection, ct);
        var rows = (await connection.QueryAsync<CatalogRow>(Command("""
            SELECT TOP (5001) o.object_id Id, s.name [Schema], o.name Name,
              CASE o.type WHEN 'U' THEN 'Table' WHEN 'V' THEN 'View' WHEN 'P' THEN 'StoredProcedure'
                WHEN 'PC' THEN 'StoredProcedure' WHEN 'FN' THEN 'Function' WHEN 'IF' THEN 'Function'
                WHEN 'TF' THEN 'Function' WHEN 'FS' THEN 'Function' WHEN 'FT' THEN 'Function'
                WHEN 'TR' THEN 'Trigger' WHEN 'SN' THEN 'Synonym' WHEN 'SO' THEN 'Sequence' ELSE o.type_desc END Type
            FROM sys.objects o JOIN sys.schemas s ON s.schema_id=o.schema_id
            WHERE o.is_ms_shipped=0 ORDER BY s.name,o.name,o.object_id
            """))).ToArray();
        var nodes = rows.Take(5000).ToDictionary(r => r.Id, r => new ImpactNode($"{r.Type}|{r.Schema}|{r.Name}", r.Schema, r.Name, r.Type));
        var references = (await connection.QueryAsync<ReferenceRow>(Command("""
            SELECT TOP (20001) d.referencing_id FromId,d.referenced_id ToId,
                d.referenced_server_name ServerName,d.referenced_database_name DatabaseName,
                d.referenced_schema_name SchemaName,d.referenced_entity_name EntityName,'Expression' Kind
            FROM sys.sql_expression_dependencies d JOIN sys.objects o ON o.object_id=d.referencing_id
            WHERE o.is_ms_shipped=0 AND d.referenced_entity_name IS NOT NULL
            ORDER BY d.referencing_id,d.referenced_id,d.referenced_entity_name
            """))).ToList();
        references.AddRange(await connection.QueryAsync<ReferenceRow>(Command("""
            SELECT TOP (20001) parent_object_id FromId,referenced_object_id ToId,'ForeignKey' Kind
            FROM sys.foreign_keys ORDER BY object_id
            """)));
        references.AddRange(await connection.QueryAsync<ReferenceRow>(Command("""
            SELECT TOP (5001) object_id FromId,PARSENAME(base_object_name,4) ServerName,
              PARSENAME(base_object_name,3) DatabaseName,PARSENAME(base_object_name,2) SchemaName,
              PARSENAME(base_object_name,1) EntityName,'Synonym' Kind
            FROM sys.synonyms ORDER BY object_id
            """)));
        var allNodes = nodes.Values.ToDictionary(n => n.Key, StringComparer.Ordinal);
        var edges = new List<ImpactEdge>();
        foreach (var reference in references.Take(45000))
        {
            if (!nodes.TryGetValue(reference.FromId, out var from)) continue;
            ImpactNode? to = null;
            bool external = !string.IsNullOrEmpty(reference.ServerName) || !string.IsNullOrEmpty(reference.DatabaseName) && !string.Equals(reference.DatabaseName, identity.Database, StringComparison.OrdinalIgnoreCase);
            if (!external && reference.ToId.HasValue) nodes.TryGetValue(reference.ToId.Value, out to);
            if (!external && to is null && reference.SchemaName is not null)
                to = nodes.Values.FirstOrDefault(n => n.Schema == reference.SchemaName && n.Name == reference.EntityName);
            if (to is null)
            {
                var key = $"Unresolved|{reference.ServerName}|{reference.DatabaseName}|{reference.SchemaName}|{reference.EntityName ?? reference.ToId?.ToString()}";
                to = new(key, reference.SchemaName ?? "?", reference.EntityName ?? "?", "Unknown", true, external);
                allNodes.TryAdd(key, to);
            }
            edges.Add(new(from.Key, to.Key, reference.Kind));
        }
        string sizeStatus = "AvailableApproximate";
        try
        {
            var sizes = await connection.QueryAsync<SizeRow>(Command("""
                WITH row_counts AS (SELECT object_id,SUM(rows) [RowCount] FROM sys.partitions WHERE index_id IN (0,1) GROUP BY object_id),
                sizes AS (SELECT p.object_id,SUM(CONVERT(bigint,a.total_pages))*8192 AllocatedBytes FROM sys.partitions p
                  JOIN sys.allocation_units a ON (a.type IN (1,3) AND a.container_id=p.hobt_id) OR (a.type=2 AND a.container_id=p.partition_id) GROUP BY p.object_id)
                SELECT TOP (5001) r.object_id Id,r.[RowCount],s.AllocatedBytes FROM row_counts r LEFT JOIN sizes s ON s.object_id=r.object_id ORDER BY r.object_id
                """));
            foreach (var size in sizes) if (nodes.TryGetValue(size.Id, out var node)) allNodes[node.Key] = node with { ApproximateRows = size.RowCount, AllocatedBytes = size.AllocatedBytes };
        }
        catch (SqlException) { sizeStatus = "Unavailable"; }
        string blockingStatus = blocking ? "Sampled" : "NotRequested";
        BlockingSample[] samples = [];
        if (blocking)
        {
            try
            {
                // Without this permission the view lists only the caller's own session
                // and raises no error, which would read as "nothing is blocked".
                if (await connection.ExecuteScalarAsync<int>(Command("""
                    SELECT CASE WHEN CONVERT(int,SERVERPROPERTY('EngineEdition'))=5
                      THEN CASE WHEN 1 IN (HAS_PERMS_BY_NAME(DB_NAME(),'DATABASE','VIEW DATABASE STATE'),HAS_PERMS_BY_NAME(DB_NAME(),'DATABASE','VIEW DATABASE PERFORMANCE STATE')) THEN 1 ELSE 0 END
                      ELSE CASE WHEN 1 IN (HAS_PERMS_BY_NAME(NULL,NULL,'VIEW SERVER STATE'),HAS_PERMS_BY_NAME(NULL,NULL,'VIEW SERVER PERFORMANCE STATE')) THEN 1 ELSE 0 END END
                    """)) != 1) blockingStatus = "PermissionUnavailable";
                else samples = (await connection.QueryAsync<BlockingSample>(Command("""
                    SELECT TOP (101) CONVERT(int,session_id) SessionId,CONVERT(int,blocking_session_id) BlockingSessionId,
                      COALESCE(wait_type,'') WaitType,CONVERT(bigint,wait_time) WaitMilliseconds
                    FROM sys.dm_exec_requests WHERE database_id=DB_ID() AND blocking_session_id<>0 AND session_id<>@@SPID ORDER BY session_id
                    """))).ToArray();
                if (samples.Length > 100) blockingStatus = "Truncated";
            }
            catch (SqlException ex) when (ex.Number is 229 or 297 or 300) { blockingStatus = "PermissionUnavailable"; }
            catch (SqlException) { blockingStatus = "Unavailable"; }
        }
        return new(identity, new(allNodes.Values.ToArray(), edges.Distinct().ToArray(), sizeStatus, blockingStatus, samples.Take(100).ToArray(), rows.Length > 5000 || references.Count > 20000));
    }
    private sealed record CatalogRow(int Id, string Schema, string Name, string Type);
    private sealed class ReferenceRow
    {
        public int FromId { get; set; }
        public int? ToId { get; set; }
        public string? ServerName { get; set; }
        public string? DatabaseName { get; set; }
        public string? SchemaName { get; set; }
        public string? EntityName { get; set; }
        public string Kind { get; set; } = "";
    }
    private sealed record SizeRow(int Id, long RowCount, long? AllocatedBytes);
}

public static class ImpactGraphs
{
    public const string Coverage = "Partial static catalog references only. Dynamic SQL, encrypted modules, server objects and uncaptured features may be missing. External references are named but never followed. Row/page counts are approximate. Blocking is a point-in-time database sample, not a complete wait history. Durations describe target migration steps, not individual objects; timestamps are not causal proof.";

    public static ImpactGraph Build(ImpactCatalog catalog, string[] roots, int depth, string direction)
    {
        if (roots is not { Length: > 0 and <= 100 } || roots.Any(r => string.IsNullOrWhiteSpace(r) || r.Length > 500) || roots.Distinct(StringComparer.Ordinal).Count() != roots.Length || depth is < 0 or > 3 || direction is not ("UsedBy" or "DependsOn" or "Both"))
            throw new ArgumentException("Select 1–100 distinct catalog keys, depth 0–3, and UsedBy, DependsOn or Both.");
        var available = catalog.Nodes.ToDictionary(n => n.Key, StringComparer.Ordinal);
        var selected = roots.Where(available.ContainsKey).ToHashSet(StringComparer.Ordinal);
        var frontier = selected.ToHashSet(StringComparer.Ordinal);
        bool truncated = catalog.Truncated;
        for (int i = 0; i < depth && frontier.Count > 0; i++)
        {
            var next = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var edge in catalog.Edges)
            {
                if (direction is "DependsOn" or "Both" && frontier.Contains(edge.From)) next.Add(edge.To);
                if (direction is "UsedBy" or "Both" && frontier.Contains(edge.To)) next.Add(edge.From);
            }
            next.ExceptWith(selected);
            frontier.Clear();
            foreach (var key in next.Where(available.ContainsKey))
            {
                if (selected.Count >= 500) { truncated = true; break; }
                selected.Add(key); frontier.Add(key);
            }
        }
        var edges = catalog.Edges.Where(e => selected.Contains(e.From) && selected.Contains(e.To)).Distinct().OrderBy(e => e.From, StringComparer.Ordinal).ThenBy(e => e.To, StringComparer.Ordinal).ThenBy(e => e.Kind, StringComparer.Ordinal).Take(2001).ToArray();
        return new(selected.Order(StringComparer.Ordinal).Select(k => available[k]).ToArray(), edges.Take(2000).ToArray(), roots.Where(r => !available.ContainsKey(r)).ToArray(), truncated || edges.Length > 2000);
    }
}
