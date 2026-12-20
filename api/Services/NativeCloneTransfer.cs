using System.Data;
using System.Data.Common;
using System.Text;
using System.Text.RegularExpressions;
using Dapper;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

internal sealed partial class NativeClone
{
    private sealed record Column(string Name, string Type, bool Nullable, bool Identity, long? Length);
    private sealed record Relation(string Type, string[] Columns, CloneTableKey? Parent, string[] Referenced);
    private const string OrdinaryTypes = @"^(?:(?:tinyint|smallint|mediumint|int|integer|bigint|real|double precision|double|float|numeric|decimal|char|character|character varying|varchar|varbinary|binary|bit|timestamp|time|datetime)(?:\(\d{1,6}(?:,\d{1,6})?\))?(?: unsigned| with time zone| without time zone)?|date|boolean|uuid|bytea|text|tinytext|mediumtext|longtext|blob|tinyblob|mediumblob|longblob|json|jsonb)\z";

    private async Task<Column[]> ColumnsAsync(DbConnection db, DbTransaction tx, CloneTableKey table, CancellationToken ct)
    {
        var sql = pg ? """
            SELECT a.attname, pg_catalog.format_type(a.atttypid,a.atttypmod), NOT a.attnotnull,
                pg_catalog.pg_get_serial_sequence(pg_catalog.quote_ident(n.nspname)||'.'||pg_catalog.quote_ident(c.relname),a.attname) IS NOT NULL,
                CASE WHEN a.atttypmod > 4 THEN a.atttypmod-4 END,
                a.attgenerated <> '' OR t.typnamespace <> 'pg_catalog'::regnamespace
            FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid=c.relnamespace
            JOIN pg_catalog.pg_attribute a ON a.attrelid=c.oid JOIN pg_catalog.pg_type t ON t.oid=a.atttypid
            WHERE n.nspname=@schema AND c.relname=@name AND c.relkind='r' AND a.attnum>0 AND NOT a.attisdropped ORDER BY a.attnum
            """ : """
            SELECT c.column_name,c.column_type,c.is_nullable='YES',c.extra LIKE '%auto_increment%',
                c.character_maximum_length, c.generation_expression<>'' OR t.engine<>'InnoDB'
            FROM information_schema.columns c JOIN information_schema.tables t ON BINARY t.table_schema=BINARY c.table_schema AND BINARY t.table_name=BINARY c.table_name
            WHERE (BINARY c.table_schema=BINARY DATABASE() OR (@@lower_case_table_names<>0 AND c.table_schema=DATABASE())) AND BINARY c.table_name=BINARY @name AND t.table_type='BASE TABLE' ORDER BY c.ordinal_position
            """;
        var rows = (await db.QueryAsync<(string Name,string Type,bool Nullable,bool Identity,long? Length,bool Unsupported)>(
            Cmd(sql,ct,tx,new{schema=table.Schema,name=table.Name}))).ToArray();
        if (rows.Length == 0 || rows.Any(c => c.Unsupported || !Regex.IsMatch(c.Type, OrdinaryTypes, RegexOptions.CultureInvariant)))
            throw new InvalidOperationException("Unsupported native table, storage engine, generated expression or type.");
        return rows.Select(c => new Column(c.Name,c.Type,c.Nullable,c.Identity,c.Length)).ToArray();
    }

    private async Task<Relation[]> KeysAsync(DbConnection db, DbTransaction tx, CloneTableKey table, CancellationToken ct)
    {
        var sql = pg ? """
            SELECT k.conname,k.contype::text,a.attname,ns.nspname,p.relname,b.attname
            FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid=c.relnamespace
            JOIN pg_catalog.pg_constraint k ON k.conrelid=c.oid
            JOIN LATERAL unnest(k.conkey) WITH ORDINALITY AS col(num,pos) ON true
            JOIN pg_catalog.pg_attribute a ON a.attrelid=c.oid AND a.attnum=col.num
            LEFT JOIN pg_catalog.pg_class p ON p.oid=k.confrelid
            LEFT JOIN pg_catalog.pg_namespace ns ON ns.oid=p.relnamespace
            LEFT JOIN pg_catalog.pg_attribute b ON b.attrelid=p.oid AND b.attnum=k.confkey[col.pos::int]
            WHERE n.nspname=@schema AND c.relname=@name AND k.contype IN ('p','u','f') ORDER BY k.conname,col.pos
            """ : """
            SELECT constraint_name,CASE WHEN constraint_name='PRIMARY' THEN 'p' WHEN referenced_table_name IS NULL THEN 'u' ELSE 'f' END,
                column_name,referenced_table_schema,referenced_table_name,referenced_column_name
            FROM information_schema.key_column_usage WHERE (BINARY table_schema=BINARY DATABASE() OR (@@lower_case_table_names<>0 AND table_schema=DATABASE())) AND BINARY table_name=BINARY @name ORDER BY constraint_name,ordinal_position
            """;
        var keys = await db.QueryAsync<(string Key,string Type,string Name,string? Schema,string? Parent,string? Referenced)>(
            Cmd(sql,ct,tx,new{schema=table.Schema,name=table.Name}));
        return keys.GroupBy(k => (k.Key,k.Type)).Select(group =>
        {
            var first = group.First();
            return new Relation(first.Type, group.Select(i => Quote(i.Name)).ToArray(),
                first.Parent == null ? null : new(first.Schema!, first.Parent),
                group.Where(i => i.Referenced != null).Select(i => Quote(i.Referenced!)).ToArray());
        }).ToArray();
    }

    private string Text(string value) => Decode(Convert.ToHexString(Encoding.UTF8.GetBytes(value)));
    private string Decode(string hex) => pg ? $"pg_catalog.convert_from(pg_catalog.decode('{hex}','hex'),'UTF8')" : $"CONVERT(UNHEX('{hex}') USING utf8mb4)";
    private static bool Binary(Column column) => Regex.IsMatch(column.Type, "^(binary|varbinary|.*blob)");
    private static string FilterType(Column column) => column.Type.Split('(', ' ')[0] switch
    {
        "smallint" or "tinyint" or "mediumint" or "int" or "integer" => "Int",
        "bigint" => "BigInt", "decimal" or "numeric" => "Decimal",
        "boolean" or "bit" => "Bit", "uuid" => "UniqueIdentifier", "date" or "datetime" or "timestamp" => "DateTime2",
        "varchar" or "char" or "character" or "text" or "tinytext" or "mediumtext" or "longtext" => "NVarChar",
        _ => ""
    };

    private string SelectColumn(Column column, CloneMask? mask)
    {
        var name = Quote(column.Name);
        var type = FilterType(column);
        var expression = mask?.Kind switch
        {
            null => name,
            "Null" when column.Nullable => "NULL",
            "Zero" when type is "Int" or "BigInt" or "Decimal" || column.Type is "real" or "float" or "double" or "double precision" =>
                $"CASE WHEN {name} IS NOT NULL THEN 0 END",
            "Zero" when column.Type is "boolean" or "bit(1)" => $"CASE WHEN {name} IS NOT NULL THEN FALSE END",
            "Redact" when type == "NVarChar" => $"CASE WHEN {name} IS NOT NULL THEN 'X' END",
            "Hash" when type == "NVarChar" && column.Length is null or >= 64 =>
                pg ? $"pg_catalog.encode(pg_catalog.sha256(pg_catalog.convert_to(@salt || {name}::text,'UTF8')),'hex')"
                   : $"SHA2(CONCAT(@salt,{name}),256)",
            _ => throw new InvalidOperationException("A mask is incompatible with its column type, length or nullability.")
        };
        // A provider-independent text representation avoids rounding large
        // decimals and keeps every data value out of SQL syntax and directives.
        if (pg) return $"pg_catalog.encode(pg_catalog.convert_to(({expression})::text,'UTF8'),'hex')";
        if (Binary(column)) return $"HEX({expression})";
        if (column.Type.StartsWith("bit(", StringComparison.Ordinal)) expression = $"CAST({expression} AS UNSIGNED)";
        return $"HEX(CAST({expression} AS CHAR CHARACTER SET utf8mb4))";
    }

    private string Value(Column column, string hex)
    {
        if (!hex.All(char.IsAsciiHexDigit) || hex.Length % 2 != 0) throw new InvalidOperationException("Invalid encoded value.");
        if (pg) return $"CAST({Decode(hex)} AS {column.Type})";
        if (column.Type.StartsWith("bit(", StringComparison.Ordinal)) return $"CAST({Decode(hex)} AS UNSIGNED)";
        return Binary(column) ? $"UNHEX('{hex}')" : Decode(hex);
    }

    private async Task<long> RowsAsync(DbConnection db, DbTransaction tx, CloneTableKey table, Column[] columns,
        CloneScriptRequest request, string salt, Func<string,Task> execute, bool bounded, CancellationToken ct)
    {
        var masks = request.Masks.Where(m => m.Schema == table.Schema && m.Table == table.Name).ToDictionary(m => m.Column);
        if (masks.Keys.Any(k => !columns.Any(c => c.Name == k))) throw new InvalidOperationException("A mask column is unavailable.");
        var selected = columns.Select(c => SelectColumn(c, masks.GetValueOrDefault(c.Name))).ToArray();
        var where = new List<string>();
        var values = new List<BoundSqlParameter>();
        foreach (var filter in request.Filters.Where(f => f.Schema == table.Schema && f.Table == table.Name))
        {
            var column = columns.SingleOrDefault(c => c.Name == filter.Column) ?? throw new InvalidOperationException("A subset column is unavailable.");
            var field = Quote(column.Name);
            if (filter.Operator is "IsNull" or "IsNotNull")
            {
                where.Add(field + (filter.Operator == "IsNull" ? " IS NULL" : " IS NOT NULL"));
                continue;
            }
            if (filter.Type != FilterType(column)) throw new InvalidOperationException("A filter does not match the column type.");
            var op = filter.Operator switch { "Equal"=>"=", "NotEqual"=>"<>", "Greater"=>">", "Less"=>"<", _=>throw new InvalidOperationException() };
            var parameter = "filter" + values.Count;
            values.Add(new(parameter, filter.Type, filter.Value!.Value));
            where.Add($"{field} {op} @{parameter}");
        }
        await using var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandTimeout = 120;
        command.CommandText = $"SELECT {string.Join(", ", selected)} FROM {(pg ? "ONLY " : "")}{Name(table)}"
            + (where.Count == 0 ? "" : " WHERE " + string.Join(" AND ",where));
        NativeSql.AddParameters(command, values);
        if (masks.Values.Any(m => m.Kind == "Hash"))
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = "@salt";
            parameter.Value = salt;
            command.Parameters.Add(parameter);
        }
        var insert = $"INSERT INTO {Name(table)} ({string.Join(", ",columns.Select(c => Quote(c.Name)))}) VALUES ";
        var rows = new StringBuilder();
        long count = 0;
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var row = new string[columns.Length];
            for (var i = 0; i < columns.Length; ++i)
                row[i] = reader.IsDBNull(i) ? "NULL" : Value(columns[i], reader.GetString(i));
            if (rows.Length > 0) rows.Append(",\n");
            rows.Append('(').AppendJoin(", ",row).Append(')');
            count++;
            if (bounded && count > 1_000_000) throw new InvalidOperationException("The selected table exceeds the one-million-row sandbox budget. Refine the filters.");
            if (rows.Length >= 128 * 1024) { await execute(insert + rows); rows.Clear(); }
        }
        if (rows.Length > 0) await execute(insert + rows);
        return count;
    }

    private async Task<(int TableCount,long RowCount)> TransferAsync(DbConnection db, CloneScriptRequest request, string salt,
        Func<string,Task> execute, Func<string,string,string,Task>? record, Func<string,int,long,Task>? progress, CancellationToken ct)
    {
        // MySQL TIMESTAMP depends on the session zone; use UTC on both sides.
        if (!pg) await db.ExecuteAsync(Cmd("SET SESSION time_zone='+00:00'",ct));
        await using var tx = request.UseReadCommitted
            ? db is MySqlConnector.MySqlConnection mysql
                ? await mysql.BeginTransactionAsync(IsolationLevel.ReadCommitted, true, ct)
                : await db.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct)
            : await NativeSql.BeginReadAsync(db, ct);
        if (pg)
        {
            if (request.UseReadCommitted) await db.ExecuteAsync(Cmd("SET TRANSACTION READ ONLY",ct,tx));
            await db.ExecuteAsync(Cmd("SET LOCAL search_path TO pg_catalog; SET LOCAL DateStyle TO 'ISO,YMD'; SET LOCAL TimeZone TO 'UTC'",ct,tx));
        }
        var all = (await TablesAsync(db, tx, ct)).Select(t => new CloneTableKey(t.Schema,t.Name)).ToHashSet();
        var selected = request.DataTables.ToHashSet();
        var omitted = (request.ExcludedTables ?? []).ToHashSet();
        if (!selected.IsSubsetOf(all) || !omitted.IsSubsetOf(all) || selected.Overlaps(omitted)
            || request.Masks.Any(m => !selected.Contains(new(m.Schema,m.Table)))
            || request.Filters.Any(f => !selected.Contains(new(f.Schema,f.Table))))
            throw new InvalidOperationException("Refresh the preview and use exact table and column names.");
        var tables = all.Except(omitted).ToHashSet();
        if (tables.Count == 0) throw new InvalidOperationException("Include at least one ordinary table.");
        if (progress != null) await progress("Creating native table schema",0,0);
        if (pg)
            foreach (var schema in tables.Select(t => t.Schema).Distinct().Where(s => s != "public"))
            {
                await execute($"CREATE SCHEMA {Quote(schema)}");
                if (record != null) await record("schema",schema,"");
            }
        var foreignKeys = new List<string>();
        long total = 0;
        int copied = 0;
        foreach (var table in tables)
        {
            var columns = await ColumnsAsync(db,tx,table,ct);
            var definitions = columns.Select(c => Quote(c.Name) + " " + c.Type
                + (c.Identity ? pg ? " GENERATED BY DEFAULT AS IDENTITY" : " AUTO_INCREMENT" : "")
                + (c.Nullable ? "" : " NOT NULL")).ToList();
            var name = Name(table);
            foreach (var key in await KeysAsync(db,tx,table,ct))
            {
                var fields = "(" + string.Join(", ",key.Columns) + ")";
                if (key.Type is "p" or "u") definitions.Add((key.Type == "p" ? "PRIMARY KEY " : "UNIQUE ") + fields);
                else if (key.Parent is not null && tables.Contains(key.Parent))
                    foreignKeys.Add($"ALTER TABLE {name} ADD FOREIGN KEY {fields} REFERENCES {Name(key.Parent)} ({string.Join(", ",key.Referenced)})");
                else if (key.Parent == null || !omitted.Contains(key.Parent))
                    throw new InvalidOperationException("A foreign key references an unavailable or external table.");
            }
            await execute($"CREATE TABLE {name} ({string.Join(", ",definitions)})" + (pg ? "" : " ENGINE=InnoDB DEFAULT CHARACTER SET=utf8mb4"));
            if (record != null) await record("table",table.Schema,table.Name);
            if (selected.Contains(table))
            {
                total += await RowsAsync(db,tx,table,columns,request,salt,execute,record != null,ct);
                if (pg)
                    foreach (var c in columns.Where(c => c.Identity))
                        await execute($"SELECT pg_catalog.setval(pg_catalog.pg_get_serial_sequence({Text(name)},{Text(c.Name)}), GREATEST(COALESCE(MAX({Quote(c.Name)}),0)+1,1),false) FROM {name}");
            }
            copied++;
            if (progress != null) await progress("Copying native tables",copied,total);
        }
        if (progress != null) await progress("Validating native foreign keys",copied,total);
        foreach (var fk in foreignKeys) await execute(fk);
        await tx.RollbackAsync(ct);
        return (copied,total);
    }
}
