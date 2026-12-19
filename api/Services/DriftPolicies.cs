using System.Text.Json;
using Dapper;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;

namespace SqlDeploy.Api.Services;

public sealed record DriftSchemaCapture(DatabaseIdentity Identity,IReadOnlyDictionary<string,SchemaSnapshotObject> Objects);
public sealed class DriftCapture
{
    private readonly Func<string,string[],CancellationToken,Task<DriftSchemaCapture>> capture;
    public DriftCapture(){capture=async(connectionString,types,ct)=>{await using var connection=new Microsoft.Data.SqlClient.SqlConnection(connectionString);await connection.OpenAsync(ct);if(await connection.ExecuteScalarAsync<int?>(new CommandDefinition("SELECT HAS_PERMS_BY_NAME(DB_NAME(),'DATABASE','VIEW DEFINITION')",commandTimeout:30,cancellationToken:ct))!=1)throw new UnauthorizedAccessException("Drift capture requires database metadata visibility.");var identity=await TargetMigrationJournal.IdentityAsync(connection,ct);return new(identity,await SchemaCompareService.CaptureSchemaAsync(connection,types,ct));};}
    internal DriftCapture(Func<string,string[],CancellationToken,Task<IReadOnlyDictionary<string,SchemaSnapshotObject>>> capture){this.capture=async(c,t,ct)=>new(new("fixture","database"),await capture(c,t,ct));}
    public Task<DriftSchemaCapture> ReadAsync(string engine, string connection, string[] types, CancellationToken ct) =>
        engine == DatabaseEngines.SqlServer ? capture(connection, types, ct) : NativeSchema.CaptureDatabaseAsync(engine, connection, types, ct);
    public Task<DriftSchemaCapture> ReadAsync(string connection,string[] types,CancellationToken ct)=>capture(connection,types,ct);
}
public static class DriftPolicies
{
    public static string Hash(DriftPolicy policy)=>ReleaseService.Hash(JsonSerializer.Serialize(new{policy.Name,policy.Environment,policy.BaselineSnapshotId,policy.BaselineSha256,policy.DefinitionJson,policy.Enabled}));
    public static DriftDefinition Read(DriftPolicy policy)=>Hash(policy)==policy.Revision?JsonSerializer.Deserialize<DriftDefinition>(policy.DefinitionJson)!:throw new InvalidOperationException("The drift policy hash changed.");
    public static void Validate(SaveDriftPolicy request,SchemaSnapshot baseline) {
        var definition=request.Definition;
        var types=baseline.ObjectTypes.Length==0?SchemaCompareService.SupportedObjectTypes:baseline.ObjectTypes;
        if(string.IsNullOrWhiteSpace(request.Name) || request.Name.Length>100 || request.Environment is null || request.Environment.Length>100 || definition is null
            || definition.TargetIds is not {Length:>0 and <=100} || definition.TargetIds.Contains(Guid.Empty) || definition.TargetIds.Distinct().Count()!=definition.TargetIds.Length
            || definition.ObjectTypes is not {Length:>0 and <=10} || definition.ObjectTypes.Any(t=>!SchemaCompareService.SupportedObjectTypes.Contains(t) || !types.Contains(t))
            || definition.ObjectKeys is {Length:>500} || (definition.ObjectKeys ?? []).Any(key=>key is null || key.Split('|',3) is not {Length:3} parts || !definition.ObjectTypes.Contains(parts[0]) || parts[1].Length>128 || parts[2].Length is 0 or >128)
            || JsonSerializer.Serialize(definition).Length>100_000)throw new InvalidOperationException("Declare a bounded policy with explicit target IDs, supported baseline object types and optional Type|Schema|Name keys.");
    }
    public static IReadOnlyDictionary<string,SchemaSnapshotObject> Scope(IEnumerable<SchemaSnapshotObject> objects,DriftDefinition definition)
    {
        var items = objects.ToArray();
        var comparer = items.FirstOrDefault()?.Engine is null or DatabaseEngines.SqlServer ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        return items.Where(o => definition.ObjectTypes.Contains(o.Type) && !MigrationVerifyService.IsHistoryTable(o.Key)
            && (definition.ObjectKeys is not { Length: > 0 } || definition.ObjectKeys.Contains(o.Key, comparer))).ToDictionary(o => o.Key, comparer);
    }
    public static string Serialize(IReadOnlyDictionary<string,SchemaSnapshotObject> objects) {
        if(objects.Values.Any(o=>string.IsNullOrWhiteSpace(o.CreateScript)))throw new InvalidOperationException("A declared schema definition is unavailable; capture cannot establish drift state.");
        var json=JsonSerializer.Serialize(objects.Values.OrderBy(o=>o.Key,StringComparer.Ordinal));if(objects.Count>2000 || json.Length>10_000_000)throw new InvalidOperationException("Drift capture exceeds 2000 objects or 10 MB. Narrow its policy scope.");return json;
    }
    public static DriftFinding[] Findings(DriftPolicy policy,Target target,string databaseKey,IReadOnlyDictionary<string,SchemaSnapshotObject> baseline,IReadOnlyDictionary<string,SchemaSnapshotObject> live) {
        var definition=Read(policy);return SchemaCompareService.Compare(baseline,live,definition.Options,null).Where(o=>o.Status!="Identical").Select(o=>new DriftFinding(o.Key,o.Type,o.Status,ReleaseService.Hash(JsonSerializer.Serialize(new{policy.Revision,target=target.Id,targetRevision=target.Revision,databaseKey,o.Key,o.Status,source=ReleaseService.Hash(o.SourceDefinition ?? ""),destination=ReleaseService.Hash(o.DestinationDefinition ?? "")})))).ToArray();
    }
    public static async Task<SchemaSnapshot> BaselineAsync(AppDbContext db,Guid id,string expected) {
        var snapshot=await db.SchemaSnapshots.AsNoTracking().SingleOrDefaultAsync(s=>s.Id==id) ?? throw new InvalidOperationException("The drift baseline is unavailable.");await EnvironmentVisibility.RequireSnapshotAsync(db,snapshot);if(ReleaseService.Hash(snapshot.Content)!=expected)throw new InvalidOperationException("The baseline content changed. Review a new policy revision.");return snapshot;
    }
    public static async Task<object> ViewAsync(AppDbContext db,DriftObservation observation,DateTime now) {
        if(!await EnvironmentVisibility.EnvironmentAsync(db,observation.Environment,WorkspacePermission.Query))throw new UnauthorizedAccessException("This drift environment is not visible.");
        await BaselineAsync(db,observation.BaselineSnapshotId,observation.BaselineSha256);
        var current=await db.DriftPolicies.AsNoTracking().SingleAsync(p=>p.Id==observation.PolicyId);var currentRevision=current.Enabled && current.Revision==observation.PolicyRevision;
        var decisions=await db.DriftDecisions.AsNoTracking().Where(d=>d.PolicyId==observation.PolicyId && d.TargetId==observation.TargetId && d.PolicyRevision==observation.PolicyRevision).OrderByDescending(d=>d.CreatedAtUtc).Take(2001).ToArrayAsync();
        var revoked=decisions.Where(d=>d.Kind=="Revoke" && d.RevokesId.HasValue).Select(d=>d.RevokesId!.Value).ToHashSet();
        var active=decisions.Where(d=>d.Kind!="Revoke" && d.ExpiresAtUtc>now && !revoked.Contains(d.Id)).ToArray();
        var findings=JsonSerializer.Deserialize<DriftFinding[]>(observation.FindingsJson) ?? [];
        return new{observation.Id,observation.PolicyId,observation.PolicyRevision,observation.BaselineSnapshotId,observation.BaselineSha256,observation.TargetId,observation.Environment,observation.Status,observation.Fingerprint,createdAtUtc=DateTime.SpecifyKind(observation.CreatedAtUtc,DateTimeKind.Utc),
            currentRevision,findings=findings.Select(f=>new{f.ObjectKey,f.Type,f.Status,f.Fingerprint,excepted=currentRevision && active.Any(d=>d.Kind=="Exception" && d.ObjectKey==f.ObjectKey && d.FindingFingerprint==f.Fingerprint),acknowledged=currentRevision && active.Any(d=>d.Kind=="Acknowledge" && d.ObjectKey==f.ObjectKey && d.FindingFingerprint==f.Fingerprint)}),
            decisions=decisions.Take(2000).Select(d=>new{d.Id,d.Kind,d.ObjectKey,d.FindingFingerprint,d.Reason,d.ActorUserId,d.RevokesId,expiresAtUtc=DateTime.SpecifyKind(d.ExpiresAtUtc,DateTimeKind.Utc),createdAtUtc=DateTime.SpecifyKind(d.CreatedAtUtc,DateTimeKind.Utc)}),decisionsTruncated=decisions.Length>2000,
            coverage=new{complete=false,scope="Declared SQL catalog object types/keys only; dynamic SQL, external/server objects and uncaptured features are not proven covered."}};
    }
}
