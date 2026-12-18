using System.Data;
using Microsoft.Data.SqlClient;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

/// <summary>
/// Reads SQL Server's system catalog. This service intentionally never executes
/// database objects; data retrieval is delegated to SqlExecutor's guarded,
/// rolled-back SELECT path.
/// </summary>
public sealed class DatabaseExplorerService
{
    private const int CatalogTimeoutSeconds = 15;
    private const int MaxDefinitionLength = 100_000;

    public async Task<DatabaseCatalogView> GetCatalogAsync(string connectionString)
    {
        await using var connection = await OpenAsync(connectionString);
        var tables = await ReadAsync(connection, @"
SELECT s.name AS [Schema], t.name AS [Name], COUNT(c.column_id) AS ColumnCount
FROM sys.tables t
JOIN sys.schemas s ON s.schema_id = t.schema_id
LEFT JOIN sys.columns c ON c.object_id = t.object_id
WHERE t.is_ms_shipped = 0
GROUP BY s.name, t.name
ORDER BY s.name, t.name");
        var views = await ReadAsync(connection, @"
SELECT s.name AS [Schema], v.name AS [Name]
FROM sys.views v JOIN sys.schemas s ON s.schema_id = v.schema_id
WHERE v.is_ms_shipped = 0
ORDER BY s.name, v.name");
        var routines = await ReadAsync(connection, @"
SELECT s.name AS [Schema], o.name AS [Name],
       CASE WHEN o.type IN ('P', 'PC') THEN 'procedure'
            WHEN o.type IN ('FN', 'FS') THEN 'scalarFunction'
            ELSE 'tableFunction' END AS [Type]
FROM sys.objects o JOIN sys.schemas s ON s.schema_id = o.schema_id
WHERE o.is_ms_shipped = 0 AND o.type IN ('P', 'PC', 'FN', 'IF', 'TF', 'FS', 'FT')
ORDER BY s.name, o.name");
        var types = await ReadAsync(connection, @"
SELECT s.name AS [Schema], t.name AS [Name],
       CASE WHEN t.is_table_type = 1 THEN 'tableType' ELSE 'userDefinedType' END AS [Type],
       b.name AS TypeName, t.max_length AS MaxLength, t.precision AS [Precision], t.scale AS Scale, t.is_nullable AS IsNullable
FROM sys.types t JOIN sys.schemas s ON s.schema_id = t.schema_id
LEFT JOIN sys.types b ON b.user_type_id = t.system_type_id AND b.user_type_id = b.system_type_id
WHERE t.is_user_defined = 1
ORDER BY s.name, t.name");
        var synonyms = await ReadAsync(connection, @"
SELECT s.name AS [Schema], sy.name AS [Name], sy.base_object_name AS BaseObjectName
FROM sys.synonyms sy JOIN sys.schemas s ON s.schema_id = sy.schema_id
ORDER BY s.name, sy.name");

        return new DatabaseCatalogView(
            tables.Select(row => new DatabaseTableView(String(row, "Schema"), String(row, "Name"), Int32(row, "ColumnCount"))).ToArray(),
            views.Select(row => new DatabaseNamedObjectView(String(row, "Schema"), String(row, "Name"))).ToArray(),
            routines.Select(row => new DatabaseRoutineView(String(row, "Schema"), String(row, "Name"), String(row, "Type"))).ToArray(),
            types.Select(row => new DatabaseTypeView(String(row, "Schema"), String(row, "Name"), String(row, "Type"),
                NullableString(row, "TypeName") is null ? null : FormatType(row), Boolean(row, "IsNullable"))).ToArray(),
            synonyms.Select(row => new DatabaseSynonymView(String(row, "Schema"), String(row, "Name"), String(row, "BaseObjectName"))).ToArray());
    }

    public async Task<DatabaseObjectDetailView?> GetObjectAsync(string connectionString, string schema, string name)
    {
        await using var connection = await OpenAsync(connectionString);
        var objectRows = await ReadAsync(connection, @"
SELECT o.object_id AS ObjectId, s.name AS [Schema], o.name AS [Name],
       CASE o.type
         WHEN 'U' THEN 'table' WHEN 'V' THEN 'view'
         WHEN 'P' THEN 'procedure' WHEN 'PC' THEN 'procedure'
         WHEN 'FN' THEN 'scalarFunction' WHEN 'FS' THEN 'scalarFunction'
         WHEN 'IF' THEN 'tableFunction' WHEN 'TF' THEN 'tableFunction' WHEN 'FT' THEN 'tableFunction' ELSE o.type END AS [Type],
       OBJECT_DEFINITION(o.object_id) AS [Definition],
       ISNULL(m.uses_ansi_nulls, CAST(1 AS bit)) AS UsesAnsiNulls,
       ISNULL(m.uses_quoted_identifier, CAST(1 AS bit)) AS UsesQuotedIdentifier
FROM sys.objects o JOIN sys.schemas s ON s.schema_id = o.schema_id
LEFT JOIN sys.sql_modules m ON m.object_id = o.object_id
WHERE o.is_ms_shipped = 0 AND s.name = @schema AND o.name = @name",
            new SqlParameter("@schema", SqlDbType.NVarChar, 128) { Value = schema },
            new SqlParameter("@name", SqlDbType.NVarChar, 128) { Value = name });
        if (objectRows.Count == 0) return null;

        var objectId = Int32(objectRows[0], "ObjectId");
        var columns = await ReadColumnsAsync(connection, objectId);
        var parameterRows = await ReadAsync(connection, @"
SELECT p.parameter_id AS Ordinal, p.name AS [Name], ty.name AS TypeName, p.max_length AS MaxLength,
       p.precision AS [Precision], p.scale AS Scale, p.is_output AS IsOutput
FROM sys.parameters p JOIN sys.types ty ON ty.user_type_id = p.user_type_id
WHERE p.object_id = @objectId ORDER BY p.parameter_id",
            new SqlParameter("@objectId", SqlDbType.Int) { Value = objectId });

        var definition = NullableString(objectRows[0], "Definition");
        var truncated = definition?.Length > MaxDefinitionLength;
        if (truncated) definition = definition![..MaxDefinitionLength];
        return new DatabaseObjectDetailView(
            String(objectRows[0], "Schema"), String(objectRows[0], "Name"), String(objectRows[0], "Type"), definition, truncated, columns,
            parameterRows.Select(row => new DatabaseParameterView(
                Int32(row, "Ordinal"), NullableString(row, "Name"), FormatType(row), Boolean(row, "IsOutput"))).ToArray(),
            Boolean(objectRows[0], "UsesAnsiNulls"), Boolean(objectRows[0], "UsesQuotedIdentifier"));
    }

    public async Task<DatabaseObjectDetailView?> GetTypeAsync(string connectionString, string schema, string name)
    {
        await using var connection = await OpenAsync(connectionString);
        var rows = await ReadAsync(connection, @"
SELECT s.name AS [Schema], t.name AS [Name], tt.type_table_object_id AS ObjectId
FROM sys.types t JOIN sys.schemas s ON s.schema_id = t.schema_id
LEFT JOIN sys.table_types tt ON tt.user_type_id = t.user_type_id
WHERE t.is_user_defined = 1 AND s.name = @schema AND t.name = @name",
            new SqlParameter("@schema", SqlDbType.NVarChar, 128) { Value = schema },
            new SqlParameter("@name", SqlDbType.NVarChar, 128) { Value = name });
        if (rows.Count == 0) return null;
        var tableType = rows[0]["ObjectId"] is not null;
        return new(String(rows[0], "Schema"), String(rows[0], "Name"), tableType ? "tableType" : "userDefinedType", null, false,
            tableType ? await ReadColumnsAsync(connection, Int32(rows[0], "ObjectId")) : [], []);
    }

    private static async Task<DatabaseColumnView[]> ReadColumnsAsync(SqlConnection connection, int objectId)
    {
        var rows = await ReadAsync(connection, @"
SELECT c.column_id AS Ordinal, c.name AS [Name], ty.name AS TypeName, c.max_length AS MaxLength,
       c.precision AS [Precision], c.scale AS Scale, c.is_nullable AS IsNullable,
       c.is_identity AS IsIdentity, c.is_computed AS IsComputed,
       CAST(CASE WHEN c.generated_always_type <> 0 THEN 1 ELSE 0 END AS bit) AS IsGeneratedAlways
FROM sys.columns c JOIN sys.types ty ON ty.user_type_id = c.user_type_id
WHERE c.object_id = @objectId ORDER BY c.column_id",
            new SqlParameter("@objectId", SqlDbType.Int) { Value = objectId });
        return rows.Select(row => new DatabaseColumnView(
                Int32(row, "Ordinal"), String(row, "Name"), FormatType(row), Boolean(row, "IsNullable"),
                Boolean(row, "IsIdentity"), Boolean(row, "IsComputed"), Boolean(row, "IsGeneratedAlways"))).ToArray();
    }

    public async Task<DatabaseRelationshipView[]> GetRelationshipsAsync(string connectionString)
    {
        await using var connection = await OpenAsync(connectionString);
        var rows = await ReadAsync(connection, @"
SELECT fk.name AS ForeignKeyName, ps.name AS ParentSchema, pt.name AS ParentTable, pc.name AS ParentColumn,
       rs.name AS ReferencedSchema, rt.name AS ReferencedTable, rc.name AS ReferencedColumn,
       fk.is_disabled AS IsDisabled
FROM sys.foreign_keys fk
JOIN sys.foreign_key_columns fkc ON fkc.constraint_object_id = fk.object_id
JOIN sys.tables pt ON pt.object_id = fk.parent_object_id
JOIN sys.schemas ps ON ps.schema_id = pt.schema_id
JOIN sys.columns pc ON pc.object_id = pt.object_id AND pc.column_id = fkc.parent_column_id
JOIN sys.tables rt ON rt.object_id = fk.referenced_object_id
JOIN sys.schemas rs ON rs.schema_id = rt.schema_id
JOIN sys.columns rc ON rc.object_id = rt.object_id AND rc.column_id = fkc.referenced_column_id
ORDER BY ps.name, pt.name, fk.name, fkc.constraint_column_id");
        return rows.Select(row => new DatabaseRelationshipView(
            String(row, "ForeignKeyName"), String(row, "ParentSchema"), String(row, "ParentTable"), String(row, "ParentColumn"),
            String(row, "ReferencedSchema"), String(row, "ReferencedTable"), String(row, "ReferencedColumn"), Boolean(row, "IsDisabled"))).ToArray();
    }

    private static async Task<SqlConnection> OpenAsync(string connectionString)
    {
        var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        return connection;
    }

    private static async Task<List<Dictionary<string, object?>>> ReadAsync(SqlConnection connection, string sql, params SqlParameter[] parameters)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = CatalogTimeoutSeconds;
        command.Parameters.AddRange(parameters);
        await using var reader = await command.ExecuteReaderAsync();
        var result = new List<Dictionary<string, object?>>();
        while (await reader.ReadAsync())
        {
            var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            for (var index = 0; index < reader.FieldCount; index++) row[reader.GetName(index)] = reader.IsDBNull(index) ? null : reader.GetValue(index);
            result.Add(row);
        }
        return result;
    }

    private static string String(IReadOnlyDictionary<string, object?> row, string key) => NullableString(row, key) ?? string.Empty;
    private static string? NullableString(IReadOnlyDictionary<string, object?> row, string key) => row.TryGetValue(key, out var value) ? value?.ToString() : null;
    private static int Int32(IReadOnlyDictionary<string, object?> row, string key) => Convert.ToInt32(row[key], System.Globalization.CultureInfo.InvariantCulture);
    private static bool Boolean(IReadOnlyDictionary<string, object?> row, string key) => Convert.ToBoolean(row[key], System.Globalization.CultureInfo.InvariantCulture);

    private static string FormatType(IReadOnlyDictionary<string, object?> row)
    {
        var type = String(row, "TypeName");
        var maxLength = Int32(row, "MaxLength");
        // sys.columns stores Unicode lengths in bytes. -1 is SQL Server's
        // sentinel for MAX and must not be divided (which would display 0).
        if ((type is "nvarchar" or "nchar") && maxLength != -1) maxLength /= 2;
        if (type is "varchar" or "nvarchar" or "char" or "nchar" or "varbinary" or "binary") return $"{type}({(maxLength == -1 ? "max" : maxLength)})";
        if (type is "decimal" or "numeric") return $"{type}({Int32(row, "Precision")},{Int32(row, "Scale")})";
        if (type is "datetime2" or "datetimeoffset" or "time") return $"{type}({Int32(row, "Scale")})";
        return type;
    }
}
