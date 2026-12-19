using System.Data;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

public static partial class ReferenceDataService
{
    private static readonly string[] Supported=["tinyint","smallint","int","bigint","decimal","numeric","money","smallmoney","bit","char","nchar","varchar","nvarchar","uniqueidentifier","date","datetime","smalldatetime","datetime2","datetimeoffset","time","binary","varbinary"];
    public static string Quote(string name)=>"["+name.Replace("]","]]",StringComparison.Ordinal)+"]";
    public static void Validate(ReferenceTableSpec spec)
    {
        static bool Name(string? value)=>value is {Length:>0 and <=128} && !value.Contains('\0');
        if(!Name(spec.Schema) || !Name(spec.Table) || spec.Keys is not {Length:>0 and <=16} || spec.Keys.Any(k=>!Name(k)) || spec.Keys.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=spec.Keys.Length
            || spec.IgnoredColumns is {Length:>64} || (spec.IgnoredColumns ?? []).Any(k=>!Name(k)) || spec.Keys.Intersect(spec.IgnoredColumns ?? [],StringComparer.OrdinalIgnoreCase).Any()
            || spec.StringComparison is not ("Ordinal" or "OrdinalIgnoreCase") || spec.IdentityMode is not ("Reject" or "Preserve" or "Ignore") || spec.MaxRows is <1 or >2000)
            throw new InvalidOperationException("Declare one table, 1–16 unique nonignored keys, supported comparison/identity rules and a row limit of 1–2000.");
    }
    public static async Task<ReferenceRows> ReadAsync(string connectionString,ReferenceTableSpec spec,CancellationToken ct=default, string engine=DatabaseEngines.SqlServer)
    {
        Validate(spec);
        if (engine != DatabaseEngines.SqlServer) return await ReadNativeAsync(engine, connectionString, spec, ct);
        await using var connection=new SqlConnection(connectionString);await connection.OpenAsync(ct);
        await using var transaction=(SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable,ct);
        await using var metadata=connection.CreateCommand();metadata.Transaction=transaction;metadata.CommandTimeout=30;
        metadata.CommandText="SELECT c.name,t.name,c.is_identity,c.is_computed,c.generated_always_type,c.max_length,c.precision,c.scale,c.is_nullable FROM sys.columns c JOIN sys.types t ON t.user_type_id=c.user_type_id JOIN sys.tables o ON o.object_id=c.object_id JOIN sys.schemas s ON s.schema_id=o.schema_id WHERE s.name=@schema AND o.name=@table ORDER BY c.column_id";
        metadata.Parameters.AddWithValue("@schema",spec.Schema);metadata.Parameters.AddWithValue("@table",spec.Table);
        var columns=new List<ReferenceColumn>();
        await using(var reader=await metadata.ExecuteReaderAsync(ct)) {
            while(await reader.ReadAsync(ct)) {
                var name=reader.GetString(0);var type=reader.GetString(1);var identity=reader.GetBoolean(2);
                if((spec.IgnoredColumns ?? []).Contains(name,StringComparer.OrdinalIgnoreCase) || identity && spec.IdentityMode=="Ignore")continue;
                if(reader.GetBoolean(3) || reader.GetByte(4)!=0 || type is "timestamp" or "rowversion") {
                    if(spec.Keys.Contains(name,StringComparer.OrdinalIgnoreCase))throw new InvalidOperationException("Computed, generated and rowversion columns cannot be comparison keys.");
                    continue;
                }
                if(!Supported.Contains(type) || reader.GetInt16(5)==-1 || reader.GetInt16(5)>8000 || type is "decimal" or "numeric" && reader.GetByte(6)>28)
                    throw new InvalidOperationException("Ignore unsupported, unbounded or high-precision columns before comparison. Supported scalar values must fit the documented limits.");
                if(identity && spec.IdentityMode=="Reject")throw new InvalidOperationException("Choose Preserve or Ignore explicitly for a table with identity columns.");
                if(identity && !spec.Keys.Contains(name,StringComparer.OrdinalIgnoreCase))throw new InvalidOperationException("A preserved identity column must be a declared comparison key.");
                columns.Add(new(name,type,identity,reader.GetInt16(5),reader.GetByte(6),reader.GetByte(7),reader.GetBoolean(8)));
            }
        }
        if(columns.Count is 0 or >64 || spec.Keys.Any(k=>!columns.Any(c=>c.Name.Equals(k,StringComparison.OrdinalIgnoreCase))))throw new InvalidOperationException("The table or declared keys are unavailable; compare at most 64 supported columns.");
        await using var command=connection.CreateCommand();command.Transaction=transaction;command.CommandTimeout=30;
        command.CommandText=$"SELECT TOP ({spec.MaxRows+1}) {string.Join(",",columns.Select(c=>Quote(c.Name)))} FROM {Quote(spec.Schema)}.{Quote(spec.Table)} WITH (HOLDLOCK) ORDER BY {string.Join(",",spec.Keys.Select(Quote))}";
        var rows=new List<string?[]>();var size=0;
        await using(var reader=await command.ExecuteReaderAsync(ct))while(await reader.ReadAsync(ct)) {
            if(rows.Count>=spec.MaxRows)throw new InvalidOperationException("The table exceeds the declared row limit; narrow the supported reference-data scope.");
            var row=new string?[columns.Count];
            for(var i=0;i<row.Length;i++) {
                var value=reader.GetValue(i);
                row[i]=value switch {DBNull=>null,byte[] bytes=>Convert.ToHexString(bytes),DateTime date=>date.ToString("O",CultureInfo.InvariantCulture),DateTimeOffset date=>date.ToString("O",CultureInfo.InvariantCulture),TimeSpan time=>time.ToString("c",CultureInfo.InvariantCulture),bool bit=>bit?"1":"0",decimal number=>number.ToString("G29",CultureInfo.InvariantCulture),IFormattable number=>number.ToString(null,CultureInfo.InvariantCulture),_=>value.ToString()};
                size+=row[i]?.Length ?? 0;
                if(row[i]?.Length>8000 || size>2_000_000)throw new InvalidOperationException("Reference data exceeds the bounded capture size.");
            }
            rows.Add(row);
        }
        await transaction.RollbackAsync(CancellationToken.None);
        var result=new ReferenceRows(columns.ToArray(),rows.ToArray());Index(spec,result);return result;
    }
    private static bool Text(ReferenceColumn column)=>column.Type is "char" or "varchar" or "nchar" or "nvarchar";
    private static string Key(ReferenceTableSpec spec,ReferenceRows data,string?[] row)
    {
        return JsonSerializer.Serialize(spec.Keys.Select(name=>{
            var index=Array.FindIndex(data.Columns,c=>c.Name.Equals(name,StringComparison.OrdinalIgnoreCase));
            var value=row[index] ?? throw new InvalidOperationException("Comparison keys cannot contain NULL.");
            return Text(data.Columns[index]) && spec.StringComparison=="OrdinalIgnoreCase"?value.ToUpperInvariant():value;
        }));
    }
    private static SortedDictionary<string,string?[]> Index(ReferenceTableSpec spec,ReferenceRows data)
    {
        Validate(spec);
        if(data.Columns.Length is 0 or >64 || data.Columns.Any(c=>!Supported.Contains(c.Type)) || spec.Keys.Any(k=>!data.Columns.Any(c=>c.Name.Equals(k,StringComparison.OrdinalIgnoreCase))) || data.Rows.Any(r=>r.Length!=data.Columns.Length))throw new InvalidOperationException("The comparison capture has an invalid column shape.");
        var result=new SortedDictionary<string,string?[]>(StringComparer.Ordinal);
        foreach(var row in data.Rows)if(!result.TryAdd(Key(spec,data,row),row))throw new InvalidOperationException("Declared keys are not unique under the selected string comparison rules.");
        return result;
    }
    public static string Fingerprint(ReferenceCapture capture)=>ReleaseService.Hash(JsonSerializer.Serialize(capture));
    public static ReferenceChange[] Compare(ReferenceTableSpec spec,ReferenceCapture capture)
    {
        if(!capture.Source.Columns.SequenceEqual(capture.Destination.Columns))throw new InvalidOperationException("Compared columns, types and identity behavior must match on both sides.");
        var source=Index(spec,capture.Source);var destination=Index(spec,capture.Destination);var changes=new List<ReferenceChange>();
        foreach(var key in source.Keys.Union(destination.Keys,StringComparer.Ordinal).Order(StringComparer.Ordinal)) {
            source.TryGetValue(key,out var after);destination.TryGetValue(key,out var before);
            var equal=before is not null && after is not null && before.Select((value,i)=>string.Equals(value,after[i],Text(capture.Source.Columns[i]) && spec.StringComparison=="OrdinalIgnoreCase"?StringComparison.OrdinalIgnoreCase:StringComparison.Ordinal)).All(x=>x);
            if(equal)continue;
            var kind=before is null?"Insert":after is null?"Delete":"Update";
            if(before is not null && after is not null){after=after.ToArray();foreach(var name in spec.Keys){var i=Array.FindIndex(capture.Source.Columns,c=>c.Name.Equals(name,StringComparison.OrdinalIgnoreCase));after[i]=before[i];}}
            changes.Add(new(ReleaseService.Hash(kind+"\0"+key),kind,key,before,after));
        }
        return changes.ToArray();
    }
    public static SchemaMigrationDraftView Build(ReferenceTableSpec spec,ReferenceCapture capture,string[] selectedIds,bool includeDeletes,DateTime now, string engine=DatabaseEngines.SqlServer)
    {
        var all=Compare(spec,capture);var ids=selectedIds.Distinct().ToHashSet(StringComparer.Ordinal);
        if(ids.Count==0 || ids.Except(all.Select(c=>c.Id)).Any())throw new InvalidOperationException("Select concrete changes from the current preview.");
        var changes=all.Where(c=>ids.Contains(c.Id)).ToArray();
        if(changes.Any(c=>c.Kind=="Delete") && !includeDeletes)throw new InvalidOperationException("Explicitly enable deletes before selecting deleted rows.");
        var expected=Index(spec,capture.Destination);
        foreach(var change in changes){if(change.After is null)expected.Remove(change.Key);else expected[change.Key]=change.After;}
        var post=new ReferenceRows(capture.Destination.Columns,expected.Values.ToArray());
        string Generate(ReferenceRows before, ReferenceRows after, ReferenceChange[] edits) =>
            engine == DatabaseEngines.SqlServer ? Script(spec,before,after,edits) : NativeScript(engine,spec,before,after,edits);
        var up=Generate(capture.Destination,post,changes);
        var reverse=changes.Reverse().Select(c=>new ReferenceChange(c.Id,c.Kind=="Insert"?"Delete":c.Kind=="Delete"?"Insert":"Update",c.Key,c.After,c.Before)).ToArray();
        var down=Generate(post,capture.Destination,reverse);
        var content=$"-- +migrate Transaction Atomic\n-- Reference-data preview SHA256: {Fingerprint(capture)}\n-- +migrate Up\n{up}\n-- +migrate Down\n{down}";
        if(content.Length>900000)throw new InvalidOperationException("The generated migration exceeds the supported size; reduce the reviewed change set.");
        var version=now.ToString("yyyyMMddHHmmssfff",CultureInfo.InvariantCulture);
        return new(version+"_reference_data.sql",version,content,changes.Length,engine != DatabaseEngines.SqlServer ? NativeWarnings(engine) : ["Review the data payload before saving. Generated SQL holds a table write lock and rejects changed compared rows. Ignored columns are outside the guarantee. Use release approval, SQL validation gates and a disposable Up/Down test."]);
    }
    private static string Script(ReferenceTableSpec spec,ReferenceRows before,ReferenceRows after,ReferenceChange[] changes)
    {
        var table=Quote(spec.Schema)+"."+Quote(spec.Table);var sql=new StringBuilder("IF @@TRANCOUNT = 0 THROW 51000, 'Reference data requires an atomic transaction.', 1;\n");
        var nameColumn=new ReferenceColumn("name","nvarchar");
        foreach(var column in before.Columns) {
            var metadata=column.Size!=0?$" AND c.max_length={column.Size} AND c.precision={column.Precision} AND c.scale={column.Scale} AND c.is_nullable={(column.Nullable?1:0)}":"";
            sql.AppendLine($"IF NOT EXISTS (SELECT 1 FROM sys.columns c JOIN sys.types t ON t.user_type_id=c.user_type_id WHERE c.object_id=OBJECT_ID({Literal(nameColumn,table)},N'U') AND c.name={Literal(nameColumn,column.Name)} AND t.name=N'{column.Type}' AND c.is_computed=0 AND c.generated_always_type=0 AND c.is_identity={(column.Identity?1:0)}{metadata})");
            sql.AppendLine(AbortCheck("Reference schema changed; compare and review again."));
        }
        sql.Append(AssertRows(table,before));
        var identity=before.Columns.Any(c=>c.Identity);if(identity)sql.AppendLine($"SET IDENTITY_INSERT {table} ON;\nBEGIN TRY");
        foreach(var change in changes) {
            if(change.Kind=="Insert")sql.AppendLine($"INSERT INTO {table} ({string.Join(",",before.Columns.Select(c=>Quote(c.Name)))}) VALUES ({string.Join(",",before.Columns.Select((c,i)=>Literal(c,change.After![i]))) });");
            else if(change.Kind=="Delete")sql.AppendLine($"DELETE FROM {table} WHERE {Predicate(before,change.Before!)};");
            else {
                var setters=before.Columns.Select((c,i)=>(c,i)).Where(p=>!p.c.Identity && !spec.Keys.Contains(p.c.Name,StringComparer.OrdinalIgnoreCase)).Select(p=>Quote(p.c.Name)+" = "+Literal(p.c,change.After![p.i])).ToArray();
                if(setters.Length==0)throw new InvalidOperationException("Key-only rows cannot be updated. Use matching keys or review inserts/deletes.");
                sql.AppendLine($"UPDATE {table} SET {string.Join(",",setters)} WHERE {Predicate(before,change.Before!)};");
            }
        }
        if(identity)sql.AppendLine($"SET IDENTITY_INSERT {table} OFF;\nEND TRY\nBEGIN CATCH\nSET IDENTITY_INSERT {table} OFF;\nTHROW;\nEND CATCH;");
        sql.Append(AssertRows(table,after));return sql.ToString();
    }
    private static string AssertRows(string table,ReferenceRows data)
    {
        var failure = AbortCheck("Reference data changed; compare and review again.");
        var sql = new StringBuilder($"IF (SELECT COUNT_BIG(*) FROM {table} WITH (TABLOCKX,HOLDLOCK)) <> {data.Rows.Length}\n").AppendLine(failure);
        foreach (var row in data.Rows)
        {
            sql.AppendLine($"IF NOT EXISTS (SELECT 1 FROM {table} WHERE {Predicate(data,row)})");
            sql.AppendLine(failure);
        }
        return sql.ToString();
    }

    // RAISERROR leaves the transaction open under XACT_ABORT so the runner can confirm rollback.
    private static string AbortCheck(string message) => $"BEGIN RAISERROR (N'{message}', 16, 1); RETURN; END;";

    private static string Predicate(ReferenceRows data,string?[] row)=>string.Join(" AND ",data.Columns.Select((c,i)=>row[i] is null?Quote(c.Name)+" IS NULL":Text(c)?$"CONVERT(varbinary(max),CONVERT(nvarchar(max),{Quote(c.Name)})) = 0x{Convert.ToHexString(Encoding.Unicode.GetBytes(row[i]!))}":Quote(c.Name)+" = "+Literal(c,row[i])));
    private static string Literal(ReferenceColumn column,string? value)
    {
        if(value is null)return "NULL";
        if(Text(column))return "CONVERT(nvarchar(max),0x"+Convert.ToHexString(Encoding.Unicode.GetBytes(value))+")";
        if(column.Type is "binary" or "varbinary"){Convert.FromHexString(value);return "0x"+value;}
        if(column.Type is "tinyint" or "smallint" or "int" or "bigint")return long.Parse(value,CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
        if(column.Type is "decimal" or "numeric" or "money" or "smallmoney")return decimal.Parse(value,CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture);
        if(column.Type=="bit")return value is "0" or "1"?value:throw new InvalidOperationException("Invalid bit capture.");
        if(column.Type=="uniqueidentifier")return "'"+Guid.Parse(value)+"'";
        if(column.Type=="time")return "CONVERT(time,N'"+TimeSpan.Parse(value,CultureInfo.InvariantCulture).ToString("c",CultureInfo.InvariantCulture)+"')";
        var date=DateTimeOffset.Parse(value,CultureInfo.InvariantCulture,DateTimeStyles.RoundtripKind);
        return "CONVERT("+column.Type+",N'"+(column.Type=="datetimeoffset"?date.ToString("O",CultureInfo.InvariantCulture):date.DateTime.ToString("O",CultureInfo.InvariantCulture))+"',127)";
    }
}
