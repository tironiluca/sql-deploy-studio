using System.Globalization;
using System.Text;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

public static partial class ReferenceDataService
{
    private static string[] NativeWarnings(string engine) =>
    [
        engine == DatabaseEngines.MySql
            ? "Run the complete MySQL script on InnoDB in one repeatable-read or serializable transaction. Roll back on any error."
            : "Run the complete PostgreSQL script in one transaction. Explicit identity inserts do not advance sequences.",
        "A scalar subquery returning two rows means the captured schema or data changed. Compare again. Ignored columns are outside the checks."
    ];

    private static string NativeScript(string engine, ReferenceTableSpec spec, ReferenceRows before, ReferenceRows after, ReferenceChange[] changes)
    {
        if (before.Columns.Select(c=>c.Name).Append(spec.Table).Append(spec.Schema)
            .Any(name=>name.Any(char.IsControl) || name.Contains("--",StringComparison.Ordinal) || name.Contains("{{",StringComparison.Ordinal)))
            throw new InvalidOperationException("The selected object names are unsuitable for migration scripts.");
        var pg = engine == DatabaseEngines.PostgreSql;
        var table = NativeTable(engine,spec);
        var sql = new StringBuilder();
        string QuoteName(string name) => NativeSql.Quote(engine,name);
        static string Hex(string value) => Convert.ToHexString(Encoding.UTF8.GetBytes(value));
        string StringLiteral(string value) => pg
            ? $"pg_catalog.convert_from(pg_catalog.decode('{Hex(value)}','hex'),'UTF8')"
            : $"CONVERT(X'{Hex(value)}' USING utf8mb4)";
        string Value(ReferenceColumn column,string? value)
        {
            if (value is null) return "NULL";
            if (Text(column)) return StringLiteral(value);
            if (column.Type is "binary" or "varbinary")
            {
                var hex=Convert.ToHexString(Convert.FromHexString(value));
                return pg ? $"pg_catalog.decode('{hex}','hex')" : $"X'{hex}'";
            }
            if (column.Type == "bit") return value switch { "1"=>"TRUE", "0"=>"FALSE", _=>throw new InvalidOperationException("Invalid boolean.") };
            if (column.Type == "uniqueidentifier") return $"'{Guid.Parse(value):D}'";
            if (column.Type is "datetime" or "datetime2" or "date")
            {
                var format=column.Type=="date" ? "yyyy-MM-dd" : "yyyy-MM-dd HH:mm:ss.ffffff";
                return "'" + DateTime.ParseExact(value,format,CultureInfo.InvariantCulture).ToString(format,CultureInfo.InvariantCulture) + "'";
            }
            return decimal.Parse(value,NumberStyles.Float,CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
        }
        string Predicate(string?[] row) => string.Join(" AND ",before.Columns.Select((column,i)=>
        {
            var name = QuoteName(column.Name);
            if (row[i] is null) return name+" IS NULL";
            var literal = Value(column,row[i]);
            if (Text(column)) return pg
                ? $"pg_catalog.convert_to({name},'UTF8')=pg_catalog.convert_to({literal},'UTF8')"
                : $"BINARY CONVERT({name} USING utf8mb4)=BINARY {literal}";
            return $"{name}={literal}";
        }));
        // Both servers abort the statement on a scalar subquery cardinality
        // violation, independent of MySQL's optional strict arithmetic modes.
        void Require(string predicate) =>
            sql.AppendLine($"SELECT (SELECT 1 UNION ALL SELECT 1 WHERE NOT ({predicate})) AS reference_check;");
        void AssertRows(ReferenceRows data)
        {
            Require($"(SELECT COUNT(*) FROM {table})={data.Rows.Length}");
            foreach (var row in data.Rows) Require($"EXISTS (SELECT 1 FROM {table} WHERE {Predicate(row)})");
        }
        if (pg) sql.AppendLine($"LOCK TABLE {table} IN EXCLUSIVE MODE;");
        else sql.AppendLine($"SELECT 1 FROM {table} FOR UPDATE;");
        var shape = (pg ? PgShape : MyShape).Replace("@s",StringLiteral(spec.Schema)).Replace("@t",StringLiteral(spec.Table));
        foreach (var column in before.Columns)
        {
            var signature = column.NativeType ?? throw new InvalidOperationException("Missing native column metadata.");
            var exact = pg ? "" : "BINARY ";
            Require($"EXISTS (SELECT 1 FROM ({shape}) m WHERE {exact}m.column_name={StringLiteral(column.Name)} AND {exact}m.shape_signature={StringLiteral(signature)})");
        }
        AssertRows(before);
        foreach (var change in changes)
        {
            if (change.Kind=="Insert")
            {
                var identity = pg && before.Columns.Any(c=>c.Identity) ? " OVERRIDING SYSTEM VALUE" : "";
                var names = string.Join(",",before.Columns.Select(c=>QuoteName(c.Name)));
                var values = string.Join(",",before.Columns.Select((c,i)=>Value(c,change.After![i])));
                sql.AppendLine($"INSERT INTO {table} ({names}){identity} VALUES ({values});");
            }
            else if (change.Kind=="Delete") sql.AppendLine($"DELETE FROM {table} WHERE {Predicate(change.Before!)};");
            else
            {
                var assignments = before.Columns.Select((column,i)=>(column,i))
                    .Where(p=>!p.column.Identity && !spec.Keys.Contains(p.column.Name,StringComparer.OrdinalIgnoreCase))
                    .Select(p=>QuoteName(p.column.Name)+"="+Value(p.column,change.After![p.i])).ToArray();
                if (assignments.Length == 0) throw new InvalidOperationException("Key-only rows cannot be updated.");
                sql.AppendLine($"UPDATE {table} SET {string.Join(",",assignments)} WHERE {Predicate(change.Before!)};");
            }
        }
        AssertRows(after);
        return sql.ToString();
    }
}
