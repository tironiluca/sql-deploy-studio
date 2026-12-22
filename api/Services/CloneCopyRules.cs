using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

public sealed record CloneJobSpec(CreateCloneJobRequest Request,string MaskSalt);
public sealed record CloneCopyOptions(Guid JobId,CloneJobSpec Spec,Func<string,int,long,Task>? Progress=null);
internal sealed record CloneColumn(string Name,string Type,bool Nullable,int MaxLength);
internal sealed record CloneSelection(string Columns,string Where,SqlParameter[] Parameters);
internal static class CloneCopyRules
{
    internal static void Validate(CreateCloneJobRequest request) {
        if (request.SourceTargetId == Guid.Empty || request.DestinationTargetId == Guid.Empty ||
            request.SourceTargetId == request.DestinationTargetId || !request.IsolatedDisposableDestination)
            throw new InvalidOperationException("Choose different source/disposable destination connections and confirm isolation.");
        ValidateSelection(new(request.SourceTargetId, request.DataTables, request.Filters, request.Masks, request.ExcludedTables, request.UseReadCommitted));
    }

    internal static void ValidateSelection(CloneScriptRequest request) {
        static bool Identifier(string? s)=>s is {Length:>0 and <=128} && !s.Contains('\0');
        if(request.SourceTargetId==Guid.Empty || request.DataTables is null || request.Filters is not {Length:<=100} || request.Masks is not {Length:<=200}
            || request.DataTables.Any(t=>t is null || !Identifier(t.Schema) || !Identifier(t.Name))
            || request.ExcludedTables?.Any(t=>t is null || !Identifier(t.Schema) || !Identifier(t.Name) || request.DataTables.Contains(t)) == true
            || request.Filters.Any(f=>f is null || !Identifier(f.Schema) || !Identifier(f.Table) || !Identifier(f.Column) || f.Operator is not("Equal" or "NotEqual" or "Greater" or "Less" or "IsNull" or "IsNotNull") || !ReleaseService.ParameterTypes.Contains(f.Type) || f.Operator is not("IsNull" or "IsNotNull") && f.Value is null)
            || request.Masks.Any(m=>m is null || !Identifier(m.Schema) || !Identifier(m.Table) || !Identifier(m.Column) || m.Kind is not("Null" or "Zero" or "Redact" or "Hash"))
            || request.Masks.Select(m=>(m.Schema.ToUpperInvariant(),m.Table.ToUpperInvariant(),m.Column.ToUpperInvariant())).Distinct().Count()!=request.Masks.Length
            || request.Filters.Any(f=>!request.DataTables.Any(t=>t.Schema.Equals(f.Schema,StringComparison.OrdinalIgnoreCase) && t.Name.Equals(f.Table,StringComparison.OrdinalIgnoreCase)))
            || request.Masks.Any(m=>!request.DataTables.Any(t=>t.Schema.Equals(m.Schema,StringComparison.OrdinalIgnoreCase) && t.Name.Equals(m.Table,StringComparison.OrdinalIgnoreCase)))
            || JsonSerializer.Serialize(request).Length>200_000)
            throw new InvalidOperationException("Choose valid tables, typed filters and supported masks for the selected data.");
        try{foreach(var filter in request.Filters.Where(f=>f.Operator is not("IsNull" or "IsNotNull")))TypedSqlParameters.Validate(new("filter",filter.Type,filter.Value!.Value));}
        catch(Exception ex) when(ex is FormatException or OverflowException or InvalidOperationException){throw new InvalidOperationException("A subset value does not match its declared type.");}
    }
    internal static async Task<CloneSelection> SelectAsync(SqlConnection source,SqlTransaction transaction,string schema,string table,string[] columns,CloneRowFilter[] filters,CloneMask[] masks,string salt,CancellationToken ct) {
        var metadata=(await source.QueryAsync<CloneColumn>(new CommandDefinition("SELECT c.name AS Name,TYPE_NAME(c.system_type_id) AS Type,c.is_nullable AS Nullable,CONVERT(int,c.max_length) AS MaxLength FROM sys.columns c JOIN sys.tables t ON t.object_id=c.object_id JOIN sys.schemas s ON s.schema_id=t.schema_id WHERE s.name=@schema AND t.name=@table",new{schema,table},transaction,commandTimeout:30,cancellationToken:ct))).ToDictionary(c=>c.Name,StringComparer.OrdinalIgnoreCase);
        return Build(columns,metadata,filters.Where(f=>f.Schema.Equals(schema,StringComparison.OrdinalIgnoreCase) && f.Table.Equals(table,StringComparison.OrdinalIgnoreCase)).ToArray(),masks.Where(m=>m.Schema.Equals(schema,StringComparison.OrdinalIgnoreCase) && m.Table.Equals(table,StringComparison.OrdinalIgnoreCase)).ToArray(),salt);
    }
    internal static CloneSelection Build(string[] columns,IReadOnlyDictionary<string,CloneColumn> metadata,CloneRowFilter[] filters,CloneMask[] masks,string salt) {
        var parameters=new List<SqlParameter>();var where=new List<string>();
        foreach(var filter in filters) {
            if(!metadata.TryGetValue(filter.Column,out var column))throw new InvalidOperationException("A subset column is unavailable.");
            var quoted=SandboxAccess.Quote(column.Name);
            if(filter.Operator is "IsNull" or "IsNotNull"){where.Add(quoted+(filter.Operator=="IsNull"?" IS NULL":" IS NOT NULL"));continue;}
            var expected=filter.Type switch{"Int"=>new[]{"int","smallint","tinyint"},"BigInt"=>new[]{"bigint"},"Decimal"=>new[]{"decimal","numeric","money","smallmoney"},"Bit"=>new[]{"bit"},"UniqueIdentifier"=>new[]{"uniqueidentifier"},"DateTime2"=>new[]{"datetime2","datetime","smalldatetime","date"},_=>new[]{"nvarchar","varchar","nchar","char"}};
            if(!expected.Contains(column.Type))throw new InvalidOperationException("A subset parameter type differs from its SQL column.");
            var name="cloneFilter"+parameters.Count;parameters.Add(TypedSqlParameters.Create(new(name,filter.Type,filter.Value!.Value)));
            where.Add(quoted+(filter.Operator switch{"Equal"=>" = ","NotEqual"=>" <> ","Greater"=>" > ",_=>" < "})+"@"+name);
        }
        if(masks.Any(m=>!columns.Contains(m.Column,StringComparer.OrdinalIgnoreCase)))throw new InvalidOperationException("Mask only insertable columns.");
        var selected=columns.Select(name=>{
            var quoted=SandboxAccess.Quote(name);var mask=masks.SingleOrDefault(m=>m.Column.Equals(name,StringComparison.OrdinalIgnoreCase));if(mask is null)return quoted;
            var column=metadata[name];string expression;
            if(mask.Kind=="Null" && column.Nullable)expression="NULL";
            else if(mask.Kind=="Zero" && new[]{"int","bigint","smallint","tinyint","decimal","numeric","money","smallmoney","bit","float","real"}.Contains(column.Type))expression=$"CASE WHEN {quoted} IS NULL THEN NULL ELSE 0 END";
            else if(mask.Kind=="Redact" && new[]{"nvarchar","varchar","nchar","char"}.Contains(column.Type))expression=$"CASE WHEN {quoted} IS NULL THEN NULL ELSE N'X' END";
            else if(mask.Kind=="Hash" && (column.Type=="nvarchar" && (column.MaxLength==-1 || column.MaxLength>=128) || column.Type=="varchar" && (column.MaxLength==-1 || column.MaxLength>=64)))expression=$"CASE WHEN {quoted} IS NULL THEN NULL ELSE CONVERT(varchar(64),HASHBYTES('SHA2_256',@cloneMaskSalt+CONVERT(varbinary(max),CONVERT(nvarchar(max),{quoted}))),2) END";
            else throw new InvalidOperationException("A mask is incompatible with the destination column type, length or nullability.");
            return expression+" AS "+quoted;
        });
        if(masks.Any(m=>m.Kind=="Hash"))parameters.Add(new SqlParameter("@cloneMaskSalt",System.Data.SqlDbType.VarBinary,32){Value=Convert.FromHexString(salt)});
        return new(string.Join(", ",selected),where.Count==0?"":" WHERE "+string.Join(" AND ",where),parameters.ToArray());
    }
    internal static CloneJobSpec CreateSpec(CreateCloneJobRequest request)=>new(request,CreateSalt());
    internal static string CreateSalt()=>Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
}
