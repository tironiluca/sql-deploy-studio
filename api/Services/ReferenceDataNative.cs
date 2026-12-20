using System.Data.Common;
using System.Globalization;
using System.Text;
using Dapper;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

public static partial class ReferenceDataService
{
    // MySQL's schema is its database. Use the same logical schema name on
    // both sides while every metadata and data query stays in DATABASE().
    internal const string MySqlCurrent = "current";

    private static async Task<ReferenceTableMetadata[]> NativeTablesAsync(string engine, string value, CancellationToken ct)
    {
        await using var db = TargetConnections.Create(engine, value);
        await db.OpenAsync(ct);
        bool pg = engine == DatabaseEngines.PostgreSql;
        if (!pg && db.Database.Length == 0) throw new InvalidOperationException("Select a MySQL database on the connection first.");
        var keys = await db.QueryAsync<(string Schema,string Name,string? Column)>(new CommandDefinition(pg ? """
            SELECT n.nspname, c.relname, a.attname
            FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid=c.relnamespace
            LEFT JOIN pg_catalog.pg_constraint p ON p.conrelid=c.oid AND p.contype='p'
            LEFT JOIN LATERAL unnest(p.conkey) WITH ORDINALITY AS k(num,seq) ON true
            LEFT JOIN pg_catalog.pg_attribute a ON a.attrelid=c.oid AND a.attnum=k.num
            WHERE c.relkind IN ('r','p') AND n.nspname NOT IN ('information_schema','pg_catalog')
              AND left(n.nspname,3)<>'pg_' AND has_table_privilege(c.oid,'SELECT')
            ORDER BY n.nspname,c.relname,k.seq
            """ : """
            SELECT t.table_schema, t.table_name, k.column_name
            FROM information_schema.tables t
            LEFT JOIN information_schema.key_column_usage k ON BINARY t.table_schema=BINARY k.table_schema
              AND BINARY t.table_name=BINARY k.table_name AND k.constraint_name='PRIMARY'
            WHERE BINARY t.table_schema=BINARY DATABASE() AND t.table_type='BASE TABLE' AND t.engine='InnoDB'
            ORDER BY t.table_name,k.ordinal_position
            """, commandTimeout:30, cancellationToken:ct));
        var relationships = await NativeCatalog.RelationshipsAsync(engine,value,ct);
        return keys.GroupBy(k => (k.Schema,k.Name)).Select(group =>
        {
            var dependencies = relationships.Where(f => !f.IsDisabled && f.FromSchema == group.Key.Schema && f.FromTable == group.Key.Name)
                .Select(f => new ReferenceDependency(f.ForeignKeyName, !pg && f.ToSchema == db.Database ? MySqlCurrent : f.ToSchema,
                    f.ToTable, f.FromColumn, f.ToColumn)).OrderBy(f => f.Name,StringComparer.Ordinal).ThenBy(f => f.Column,StringComparer.Ordinal).ToArray();
            return new ReferenceTableMetadata(pg ? group.Key.Schema : MySqlCurrent, group.Key.Name,
                group.Where(k => k.Column != null).Select(k => k.Column!).ToArray(), dependencies);
        }).ToArray();
    }

    private static string NativeTable(string engine, ReferenceTableSpec spec)
    {
        if (engine == DatabaseEngines.MySql && spec.Schema != MySqlCurrent)
            throw new InvalidOperationException("Use current as the MySQL schema. Each connection uses its own selected database.");
        return (engine == DatabaseEngines.MySql ? "" : NativeSql.Quote(engine,spec.Schema)+".") + NativeSql.Quote(engine,spec.Table);
    }

    private const string PgShape = """
        SELECT c.column_name, c.data_type, c.character_maximum_length, c.numeric_precision, c.numeric_scale,
          c.is_nullable, c.is_identity='YES' OR coalesce(c.column_default LIKE 'nextval(%',false),
          c.is_generated<>'NEVER',
          concat_ws('|',c.udt_name,c.character_maximum_length,c.numeric_precision,c.numeric_scale,
            c.datetime_precision,c.is_nullable,c.is_identity,c.identity_generation,c.is_generated,
            coalesce(c.column_default LIKE 'nextval(%',false)::int) AS shape_signature
        FROM information_schema.columns c
        JOIN information_schema.tables t USING(table_schema,table_name)
        WHERE t.table_type='BASE TABLE' AND c.table_schema=@s AND c.table_name=@t
        """;
    private const string MyShape = """
        SELECT c.column_name, c.data_type, c.character_maximum_length, c.numeric_precision, c.numeric_scale,
          c.is_nullable, c.extra LIKE '%auto_increment%', c.generation_expression<>'',
          concat_ws('|',c.column_type,c.is_nullable,c.extra,c.character_set_name,c.collation_name) AS shape_signature
        FROM information_schema.columns c
        JOIN information_schema.tables t ON BINARY t.table_schema=BINARY c.table_schema AND BINARY t.table_name=BINARY c.table_name
        WHERE t.table_type='BASE TABLE' AND t.engine='InnoDB' AND BINARY c.table_schema=BINARY DATABASE() AND BINARY c.table_name=BINARY @t
        """;

    private static async Task<ReferenceRows> ReadNativeAsync(string engine,string value,ReferenceTableSpec spec,CancellationToken ct)
    {
        var pg = engine == DatabaseEngines.PostgreSql;
        var table = NativeTable(engine,spec);
        await using var db = TargetConnections.Create(engine,value);
        await db.OpenAsync(ct);
        await using var tx = await NativeSql.BeginReadAsync(db,ct);
        var columns = new List<ReferenceColumn>();
        var expressions = new List<string>();
        var metadata = new CommandDefinition((pg ? PgShape : MyShape) + " ORDER BY c.ordinal_position",
            new {s=spec.Schema,t=spec.Table},tx,30,cancellationToken:ct);
        await using (var reader = await db.ExecuteReaderAsync(metadata))
        {
            while (await reader.ReadAsync(ct))
            {
                var name=reader.GetString(0);
                var raw=reader.GetString(1);
                var identity=Convert.ToBoolean(reader.GetValue(6),CultureInfo.InvariantCulture);
                var generated=Convert.ToBoolean(reader.GetValue(7),CultureInfo.InvariantCulture);
                if (generated || (spec.IgnoredColumns ?? []).Contains(name,StringComparer.OrdinalIgnoreCase)
                    || identity && spec.IdentityMode=="Ignore") continue;
                if (identity && (spec.IdentityMode!="Preserve" || !spec.Keys.Contains(name,StringComparer.Ordinal)))
                    throw new InvalidOperationException("Preserve generated identities as comparison keys or explicitly ignore them.");
                var type = raw switch
                {
                    "integer" or "mediumint" => "int", "character" => "char",
                    "character varying" or "text" or "tinytext" or "mediumtext" or "longtext" => "varchar",
                    "boolean" => "bit", "uuid" => "uniqueidentifier", "timestamp without time zone" => "datetime2",
                    "bytea" or "blob" or "tinyblob" or "mediumblob" or "longblob" => "varbinary",
                    "decimal" or "numeric" or "tinyint" or "smallint" or "int" or "bigint" or "char" or "varchar"
                        or "datetime" or "date" or "binary" or "varbinary" => raw,
                    _ => throw new InvalidOperationException("Ignore unsupported native columns before comparing this table.")
                };
                if (type is "decimal" or "numeric" && (reader.IsDBNull(3) || Convert.ToInt32(reader.GetValue(3))>28))
                    throw new InvalidOperationException("Numeric reference columns require a declared precision of at most 28.");
                var signature=reader.GetString(8);
                var column=new ReferenceColumn(name,type,identity,Nullable:reader.GetString(5)=="YES",NativeType:signature);
                columns.Add(column);
                var field=NativeSql.Quote(engine,name);
                expressions.Add(type switch {
                    "varchar" or "char" => $"LEFT({field},8001)",
                    "varbinary" or "binary" => $"SUBSTRING({field},1,4001)",
                    "tinyint" when !pg => $"CAST({field} AS SIGNED)",
                    _ => field
                });
            }
        }
        if (columns.Count is 0 or >64 || columns.DistinctBy(c=>c.Name,StringComparer.OrdinalIgnoreCase).Count()!=columns.Count ||
            spec.Keys.Any(k=>!columns.Any(c=>c.Name==k)))
            throw new InvalidOperationException("Select a visible table with at most 64 distinct scalar columns and exact, non-generated keys.");
        var order=string.Join(",",spec.Keys.Select(k=>NativeSql.Quote(engine,k)));
        var command=new CommandDefinition($"SELECT {string.Join(",",expressions)} FROM {table} ORDER BY {order} LIMIT {spec.MaxRows+1}", transaction:tx,commandTimeout:30,cancellationToken:ct);
        var rows=new List<string?[]>();
        var size=0;
        await using (var reader=await db.ExecuteReaderAsync(command))
        {
            while (await reader.ReadAsync(ct))
            {
                if (rows.Count>=spec.MaxRows) throw new InvalidOperationException("The table exceeds the declared row limit.");
                var row=new string?[columns.Count];
                for (var i=0;i<row.Length;i++)
                {
                    row[i]=reader.GetValue(i) switch {
                        DBNull => null, byte[] bytes => Convert.ToHexString(bytes),
                        DateTime date when columns[i].Type=="date" => date.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture),
                        DateTime date => date.ToString("yyyy-MM-dd HH:mm:ss.ffffff",CultureInfo.InvariantCulture),
                        DateOnly date => date.ToString("yyyy-MM-dd",CultureInfo.InvariantCulture),
                        bool flag => flag?"1":"0", decimal number => number.ToString("G29",CultureInfo.InvariantCulture),
                        IFormattable number => number.ToString(null,CultureInfo.InvariantCulture),
                        string text => text, _ => throw new InvalidOperationException("Unsupported native reference value.")
                    };
                    size+=row[i]?.Length ?? 0;
                    if (row[i]?.Length>8000 || size>2_000_000) throw new InvalidOperationException("Reference data exceeds the bounded capture size.");
                }
                rows.Add(row);
            }
        }
        await tx.RollbackAsync(ct);
        var result=new ReferenceRows(columns.ToArray(),rows.ToArray());
        Index(spec,result);
        return result;
    }
}
