using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

public static partial class ReferenceDataService
{
    // Keys and enabled foreign keys come from the catalog, never from client hints.
    public static async Task<ReferenceTableMetadata[]> CatalogAsync(string connectionString,CancellationToken ct=default,string engine=DatabaseEngines.SqlServer)
    {
        if (engine != DatabaseEngines.SqlServer) return await NativeTablesAsync(engine,connectionString,ct);
        await using var connection=new SqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var command=connection.CreateCommand();command.CommandTimeout=30;
        command.CommandText="""
            SELECT s.name,t.name,c.name
            FROM sys.tables t JOIN sys.schemas s ON s.schema_id=t.schema_id
            LEFT JOIN sys.indexes i ON i.object_id=t.object_id AND i.is_primary_key=1
            LEFT JOIN sys.index_columns ic ON ic.object_id=i.object_id AND ic.index_id=i.index_id AND ic.key_ordinal>0
            LEFT JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id
            WHERE t.is_ms_shipped=0 ORDER BY s.name,t.name,ic.key_ordinal;
            SELECT s.name,t.name,f.name,rs.name,rt.name,c.name,rc.name
            FROM sys.foreign_keys f
            JOIN sys.tables t ON t.object_id=f.parent_object_id JOIN sys.schemas s ON s.schema_id=t.schema_id
            JOIN sys.tables rt ON rt.object_id=f.referenced_object_id JOIN sys.schemas rs ON rs.schema_id=rt.schema_id
            JOIN sys.foreign_key_columns fc ON fc.constraint_object_id=f.object_id
            JOIN sys.columns c ON c.object_id=fc.parent_object_id AND c.column_id=fc.parent_column_id
            JOIN sys.columns rc ON rc.object_id=fc.referenced_object_id AND rc.column_id=fc.referenced_column_id
            WHERE f.is_disabled=0 ORDER BY s.name,t.name,f.name,fc.constraint_column_id;
            """;
        var keys=new Dictionary<ReferenceTableName,List<string>>();
        var references=new Dictionary<ReferenceTableName,List<ReferenceDependency>>();
        await using var reader=await command.ExecuteReaderAsync(ct);
        while(await reader.ReadAsync(ct)) {
            var name=new ReferenceTableName(reader.GetString(0),reader.GetString(1));
            if(!keys.TryGetValue(name,out var list))keys[name]=list=[];
            if(!reader.IsDBNull(2))list.Add(reader.GetString(2));
        }
        await reader.NextResultAsync(ct);
        while(await reader.ReadAsync(ct)) {
            var name=new ReferenceTableName(reader.GetString(0),reader.GetString(1));
            if(!references.TryGetValue(name,out var list))references[name]=list=[];
            list.Add(new(reader.GetString(2),reader.GetString(3),reader.GetString(4),reader.GetString(5),reader.GetString(6)));
        }
        return keys.Select(entry=>new ReferenceTableMetadata(entry.Key.Schema,entry.Key.Table,entry.Value.ToArray(),references.GetValueOrDefault(entry.Key)?.ToArray() ?? [])).ToArray();
    }

    public static ReferenceTableSpec[] ResolveTables(ReferenceBatchRequest request,ReferenceTableMetadata[] source,ReferenceTableMetadata[] destination)
    {
        if(request.Tables is not {Length:>0 and <=20} || request.Tables.Any(t=>t is null || string.IsNullOrEmpty(t.Schema) || string.IsNullOrEmpty(t.Table) || t.Schema.Length>128 || t.Table.Length>128)
            || request.Tables.Distinct().Count()!=request.Tables.Length)
            throw new InvalidOperationException("Select 1–20 distinct reference tables.");
        var specs=new List<ReferenceTableSpec>();
        foreach(var name in request.Tables) {
            var left=source.SingleOrDefault(t=>t.Schema==name.Schema && t.Table==name.Table);
            var right=destination.SingleOrDefault(t=>t.Schema==name.Schema && t.Table==name.Table);
            if(left is null || right is null)throw new InvalidOperationException($"Table {Quote(name.Schema)}.{Quote(name.Table)} must exist on both connections.");
            if(left.Keys.Length==0 || !left.Keys.SequenceEqual(right.Keys,StringComparer.Ordinal))
                throw new InvalidOperationException($"Table {Quote(name.Schema)}.{Quote(name.Table)} needs matching primary keys on both connections.");
            var spec=new ReferenceTableSpec(left.Schema,left.Table,left.Keys,StringComparison:request.StringComparison,IdentityMode:"Preserve",MaxRows:request.MaxRows);
            Validate(spec);specs.Add(spec);
        }
        return OrderTables(specs.ToArray(),source.Concat(destination).ToArray());
    }

    public static ReferenceTableSpec[] OrderTables(ReferenceTableSpec[] specs,ReferenceTableMetadata[] metadata)
    {
        var remaining=specs.ToDictionary(s=>new ReferenceTableName(s.Schema,s.Table));
        var ordered=new List<ReferenceTableSpec>();
        while(remaining.Count>0) {
            var ready=remaining.Where(entry=>!metadata.Where(m=>m.Schema==entry.Key.Schema && m.Table==entry.Key.Table)
                .SelectMany(m=>m.References).Any(r=>remaining.ContainsKey(new(r.Schema,r.Table))))
                .OrderBy(entry=>entry.Key.Schema,StringComparer.Ordinal).ThenBy(entry=>entry.Key.Table,StringComparer.Ordinal).ToArray();
            if(ready.Length==0)throw new InvalidOperationException("Selected tables contain a foreign-key cycle or self-reference. Use a dedicated migration for those relationships.");
            foreach(var entry in ready){ordered.Add(entry.Value);remaining.Remove(entry.Key);}
        }
        return ordered.ToArray();
    }

    public static Task<ReferenceTableCapture[]> ReadBatchAsync(string source,string destination,ReferenceTableSpec[] specs,CancellationToken ct=default,string engine=DatabaseEngines.SqlServer)
        =>ReadBatchAsync(source,destination,new ReferenceBatchRequest(Guid.Empty,Guid.Empty,specs.Select(s=>new ReferenceTableName(s.Schema,s.Table)).ToArray(),specs[0].StringComparison,specs[0].MaxRows),ct,engine);

    public static async Task<ReferenceTableCapture[]> ReadBatchAsync(string source,string destination,ReferenceBatchRequest request,CancellationToken ct=default,string engine=DatabaseEngines.SqlServer)
    {
        var sourceMetadata=await CatalogAsync(source,ct,engine);var destinationMetadata=await CatalogAsync(destination,ct,engine);
        var resolved=ResolveTables(request,sourceMetadata,destinationMetadata);
        var captures=new List<ReferenceTableCapture>();var size=0;
        foreach(var spec in resolved) {
            var capture=new ReferenceCapture(await ReadAsync(source,spec,ct,engine),await ReadAsync(destination,spec,ct,engine));
            Compare(spec,capture);
            size+=JsonSerializer.Serialize(capture).Length;
            if(size>4_000_000)throw new InvalidOperationException("Selected reference tables exceed the total capture limit; select fewer tables.");
            captures.Add(new(spec,capture,sourceMetadata.Single(m=>m.Schema==spec.Schema && m.Table==spec.Table),destinationMetadata.Single(m=>m.Schema==spec.Schema && m.Table==spec.Table)));
        }
        return captures.ToArray();
    }

    public static string Fingerprint(ReferenceTableCapture[] capture)=>ReleaseService.Hash(JsonSerializer.Serialize(capture));
    // Include the qualified table in row IDs: the same key can occur in many tables.
    public static ReferenceChange[] BatchChanges(ReferenceTableCapture table)=>Compare(table.Specification,table.Capture)
        .Where(c=>c.Kind!="Delete").Select(c=>c with {Id=BatchChangeId(table.Specification,c.Id)}).ToArray();
    private static string BatchChangeId(ReferenceTableSpec spec,string id)=>ReleaseService.Hash(JsonSerializer.Serialize(new[]{spec.Schema,spec.Table,id}));

    public static SchemaMigrationDraftView BuildBatch(ReferenceTableCapture[] captures,string[] selectedIds,DateTime now,string engine=DatabaseEngines.SqlServer)
    {
        var ids=selectedIds.ToHashSet(StringComparer.Ordinal);
        var all=captures.SelectMany(BatchChanges).ToArray();
        if(ids.Count==0 || ids.Except(all.Select(c=>c.Id)).Any())throw new InvalidOperationException("Select concrete inserts or updates from the current preview.");
        var order=OrderTables(captures.Select(c=>c.Specification).ToArray(),captures.SelectMany(c=>new[]{c.SourceMetadata,c.DestinationMetadata}).ToArray());
        var up=new List<string>();var down=new List<string>();
        foreach(var spec in order) {
            var table=captures.Single(c=>c.Specification.Schema==spec.Schema && c.Specification.Table==spec.Table);
            var selected=Compare(spec,table.Capture).Where(c=>c.Kind!="Delete" && ids.Contains(BatchChangeId(spec,c.Id))).Select(c=>c.Id).ToArray();
            if(selected.Length==0)continue;
            var draft=Build(spec,table.Capture,selected,false,now,engine);
            var sections=MigrationParser.Sections(draft.Content);
            up.Add(draft.Content[sections.Up]);
            down.Insert(0,draft.Content[sections.Down!.Value]);
        }
        var content=$"-- +migrate Transaction Atomic\n-- Reference-data preview SHA256: {Fingerprint(captures)}\n-- +migrate Up\n{string.Join("\n",up)}\n-- +migrate Down\n{string.Join("\n",down)}";
        if(content.Length>900000)throw new InvalidOperationException("The generated migration exceeds the supported size; reduce the reviewed change set.");
        var version=now.ToString("yyyyMMddHHmmssfff",CultureInfo.InvariantCulture);
        return new(version+"_reference_data.sql",version,content,ids.Count,[..engine == DatabaseEngines.SqlServer ? Array.Empty<string>() : NativeWarnings(engine), "Inserts and updates follow database foreign-key dependencies; rollback uses reverse order. Destination-only rows are retained. Review and test before execution; triggers and constraints remain active."]);
    }

    public static string QueryScript(string content,string engine=DatabaseEngines.SqlServer)
    {
        var sections=MigrationParser.Sections(content);
        // Only forward SQL is opened in Query. A migration's rollback must never run with its Up section.
        if (engine == DatabaseEngines.PostgreSql) return $"BEGIN;\n{content[sections.Up].Trim()}\nCOMMIT;\n";
        if (engine == DatabaseEngines.MySql) return $"SET TRANSACTION ISOLATION LEVEL SERIALIZABLE;\nSTART TRANSACTION;\n{content[sections.Up].Trim()}\nCOMMIT;\n";
        return "SET XACT_ABORT ON;\nBEGIN TRY\nBEGIN TRANSACTION;\n"+content[sections.Up].Trim()+
            "\nCOMMIT TRANSACTION;\nEND TRY\nBEGIN CATCH\nIF XACT_STATE() <> 0 ROLLBACK TRANSACTION;\nTHROW;\nEND CATCH;\n";
    }
}
