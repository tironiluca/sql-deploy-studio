using Microsoft.Data.SqlClient;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

public sealed record LiveForeignKey(string Schema, string Table, string Name, string ReferencedSchema, string ReferencedTable, bool Disabled, bool NotTrusted);
public sealed record LiveDependency(string Referencing, string ReferencingType, string Referenced, string ReferencedType, bool SchemaBound);
public sealed record LiveTableFeature(string Table, string Feature);
public sealed record LiveCatalog(string ServerVersion, int CompatibilityLevel, string Collation, LiveForeignKey[] ForeignKeys, LiveDependency[] Dependencies,
    LiveTableFeature[] TableFeatures, bool DependenciesTruncated);

// What a live database says about itself in the system views, read next to the
// schema compare's own snapshot of it. The two only differ when the compare
// missed something - a foreign key added since, a feature that blocks a DROP -
// which is exactly what a bug report needs to show. Read-only catalog queries.
public static class SchemaCompareLiveCatalog
{
    private const int DependencyLimit = 20000;

    public static async Task<LiveCatalog> ReadAsync(string connectionString, CancellationToken ct = default)
    {
        await using var connection = new SqlConnection(connectionString); await connection.OpenAsync(ct);
        await using var command = connection.CreateCommand(); command.CommandTimeout = 60;

        command.CommandText = "SELECT CONVERT(nvarchar(128), SERVERPROPERTY('ProductVersion')), ISNULL((SELECT compatibility_level FROM sys.databases WHERE database_id = DB_ID()), 0), ISNULL(CONVERT(nvarchar(128), DATABASEPROPERTYEX(DB_NAME(), 'Collation')), N'');";
        string version; int level; string collation;
        await using (var reader = await command.ExecuteReaderAsync(ct)) { await reader.ReadAsync(ct); version = reader.GetString(0); level = Convert.ToInt32(reader.GetValue(1)); collation = reader.GetString(2); }

        command.CommandText = @"SELECT s.name, t.name, fk.name, rs.name, rt.name, fk.is_disabled, fk.is_not_trusted
            FROM sys.foreign_keys fk JOIN sys.tables t ON t.object_id = fk.parent_object_id JOIN sys.schemas s ON s.schema_id = t.schema_id
            JOIN sys.tables rt ON rt.object_id = fk.referenced_object_id JOIN sys.schemas rs ON rs.schema_id = rt.schema_id
            WHERE t.is_ms_shipped = 0 ORDER BY s.name, t.name, fk.name;";
        var foreignKeys = new List<LiveForeignKey>();
        await using (var reader = await command.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) foreignKeys.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetBoolean(5), reader.GetBoolean(6)));

        // Objects and types in this database only; schema-bound rows are the ones that stop a DROP.
        command.CommandText = $@"SELECT TOP ({DependencyLimit + 1}) SCHEMA_NAME(o.schema_id) + N'.' + o.name, o.type_desc,
                ISNULL(d.referenced_schema_name + N'.', N'') + d.referenced_entity_name, ISNULL(ro.type_desc, d.referenced_class_desc), d.is_schema_bound_reference
            FROM sys.sql_expression_dependencies d JOIN sys.objects o ON o.object_id = d.referencing_id LEFT JOIN sys.objects ro ON ro.object_id = d.referenced_id
            WHERE d.referencing_class = 1 AND d.referenced_database_name IS NULL AND d.referenced_server_name IS NULL AND o.is_ms_shipped = 0
            ORDER BY d.is_schema_bound_reference DESC, 1, 3;";
        var dependencies = new List<LiveDependency>();
        await using (var reader = await command.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) dependencies.Add(new(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetBoolean(4)));
        var truncated = dependencies.Count > DependencyLimit;
        if (truncated) dependencies.RemoveRange(DependencyLimit, dependencies.Count - DependencyLimit);

        command.CommandText = @"SELECT s.name + N'.' + t.name, f.feature FROM sys.tables t JOIN sys.schemas s ON s.schema_id = t.schema_id
            CROSS APPLY (VALUES
                (CASE WHEN t.temporal_type <> 0 THEN N'system-versioned temporal table (' + t.temporal_type_desc + N')' END),
                (CASE WHEN t.is_memory_optimized = 1 THEN N'memory-optimized' END),
                (CASE WHEN t.is_tracked_by_cdc = 1 THEN N'change data capture' END),
                (CASE WHEN t.is_replicated = 1 OR t.is_merge_published = 1 OR t.is_schema_published = 1 THEN N'replication' END),
                (CASE WHEN t.is_filetable = 1 THEN N'FileTable' END),
                (CASE WHEN EXISTS (SELECT 1 FROM sys.change_tracking_tables ct WHERE ct.object_id = t.object_id) THEN N'change tracking' END),
                (CASE WHEN EXISTS (SELECT 1 FROM sys.fulltext_indexes fi WHERE fi.object_id = t.object_id) THEN N'full-text index' END),
                (CASE WHEN EXISTS (SELECT 1 FROM sys.security_predicates sp WHERE sp.target_object_id = t.object_id) THEN N'row-level security policy' END)
            ) f (feature) WHERE t.is_ms_shipped = 0 AND f.feature IS NOT NULL ORDER BY 1, 2;";
        var features = new List<LiveTableFeature>();
        await using (var reader = await command.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct)) features.Add(new(reader.GetString(0), reader.GetString(1)));

        return new LiveCatalog(version, level, collation, foreignKeys.ToArray(), dependencies.ToArray(), features.ToArray(), truncated);
    }
}

public sealed partial class SchemaCompareService
{
    // Foreign keys the live database has that the captured schema does not list:
    // an update script built from that capture would not know to drop them first.
    public static LiveForeignKey[] ForeignKeysMissingFromSnapshot(IReadOnlyDictionary<string, SchemaSnapshotObject> captured, LiveCatalog live)
    {
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var table in captured.Values.Where(item => item.Type == "Table" && item.ForeignKeys is not null))
            foreach (var definition in table.ForeignKeys!)
                if (TryParseConstraint(definition, out var name, out _)) known.Add($"{table.Schema}|{name}");
        return live.ForeignKeys.Where(key => !known.Contains($"{key.Schema}|{key.Name}")).ToArray();
    }
}
