using Dapper;
using Microsoft.Data.SqlClient;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

public sealed record PreflightFinding(string Code, bool Passed, string Summary, bool Required = true);
public sealed record SchemaPrecondition(string Key, bool Exists, string? Sha256, string Comparison = "Exact SQL; normalized line endings");
public sealed record ReleasePrerequisite(string Id, string Kind, string Name, string? Permission = null, string Scope = "DATABASE");
internal sealed record PreflightRequest(DeployMode Mode, ReleasePrerequisite[] Prerequisites, string[] SchemaKeys);

internal static class DeploymentPreflight
{
    internal static async Task<PreflightFinding[]> CheckAsync(SqlConnection connection, DeployMode mode, ReleasePrerequisite[] prerequisites, CancellationToken ct)
    {
        var findings = new List<PreflightFinding> {new("Connectivity",true,"Connection opened successfully.")};
        async Task Permission(string code,string name,string scope,string permission) {
            var allowed=await connection.ExecuteScalarAsync<int?>(new CommandDefinition("SELECT HAS_PERMS_BY_NAME(@name,@scope,@permission)",new {name,scope,permission},commandTimeout:30,cancellationToken:ct))==1;
            findings.Add(new(code,allowed,$"{scope} {name}: {permission}"));
        }
        await Permission("MetadataVisibility",connection.Database,"DATABASE","VIEW DEFINITION");
        var history=await Exists("dbo.__schema_migrations");
        var journal=await Exists("dbo.__schema_migration_steps");
        if(history)await Permission("ReadHistory","dbo.__schema_migrations","OBJECT","SELECT");
        if(mode!=DeployMode.DryRunCompile) {
            if(history)await Permission("WriteHistory","dbo.__schema_migrations","OBJECT",mode==DeployMode.Rollback?"DELETE":"INSERT");
            var needsJournal=mode is DeployMode.Apply or DeployMode.Rollback;
            if(!history || needsJournal && !journal) {
                await Permission("CreateJournalTables",connection.Database,"DATABASE","CREATE TABLE");
                await Permission("CreateDboObjects","dbo","SCHEMA","ALTER");
            }
            if(needsJournal && journal)foreach(var permission in new[]{"SELECT","INSERT","UPDATE"})await Permission("Journal"+permission,"dbo.__schema_migration_steps","OBJECT",permission);
        }
        foreach(var prerequisite in prerequisites) {
            if(prerequisite.Kind=="Permission")await Permission(prerequisite.Id,string.IsNullOrEmpty(prerequisite.Name)?connection.Database:prerequisite.Name,prerequisite.Scope,prerequisite.Permission!);
            else if(prerequisite.Kind=="ObjectExists")findings.Add(new(prerequisite.Id,await Exists(prerequisite.Name,null),"Required object: "+prerequisite.Name));
            else if(prerequisite.Kind=="DatabaseName")findings.Add(new(prerequisite.Id,connection.Database.Equals(prerequisite.Name,StringComparison.OrdinalIgnoreCase),"Expected database: "+prerequisite.Name));
            else throw new InvalidOperationException("Unsupported release prerequisite.");
        }
        var failed=findings.Where(f=>f.Required && !f.Passed).ToArray();
        if(failed.Length>0)throw new InvalidOperationException("Preflight failed: "+string.Join("; ",failed.Select(f=>f.Code+": "+f.Summary)));
        return findings.ToArray();
        async Task<bool> Exists(string name,string? type="U")=>await connection.ExecuteScalarAsync<int>(new CommandDefinition("SELECT CASE WHEN OBJECT_ID(@name,@type) IS NULL THEN 0 ELSE 1 END",new {name,type},commandTimeout:30,cancellationToken:ct))==1;
    }

    internal static SchemaPrecondition[] CompareScope(IEnumerable<string> keys,IReadOnlyDictionary<string,SchemaSnapshotObject> objects)=>keys.Order(StringComparer.Ordinal)
        .Select(key=>objects.TryGetValue(key,out var item)?new SchemaPrecondition(key,true,ReleaseService.Hash(item.CreateScript.Replace("\r\n","\n").Replace('\r','\n').Trim())):new SchemaPrecondition(key,false,null)).ToArray();

    internal static async Task<SchemaPrecondition[]> CaptureScopeAsync(SqlConnection connection,string[] keys,CancellationToken ct)
    {
        if(keys.Length==0)return [];
        var objects=await SchemaCompareService.CaptureSchemaAsync(connection,keys.Select(key=>key.Split('|')[0]).Distinct(),ct,keys);
        return CompareScope(keys,objects);
    }
    internal static void ValidateScope(SchemaPrecondition[] expected,SchemaPrecondition[] actual)
    {
        if(!expected.SequenceEqual(actual))throw new InvalidOperationException("A scoped schema precondition changed after planning. Create a new plan and approval.");
    }
}
