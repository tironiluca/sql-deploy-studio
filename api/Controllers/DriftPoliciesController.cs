using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;

namespace SqlDeploy.Api.Controllers;

[ApiController,Route("api/drift-policies")]
public sealed class DriftPoliciesController(AppDbContext db,CryptoService crypto,DriftCapture capture,MigrationParser parser,IWebHostEnvironment environment) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List() {
        var result=new List<object>();foreach(var policy in await db.DriftPolicies.AsNoTracking().Take(201).ToArrayAsync()){
            if(!await EnvironmentVisibility.EnvironmentAsync(db,policy.Environment,WorkspacePermission.Query))continue;
            try{await DriftPolicies.BaselineAsync(db,policy.BaselineSnapshotId,policy.BaselineSha256);result.Add(new{policy.Id,policy.Name,policy.Environment,policy.BaselineSnapshotId,policy.BaselineSha256,policy.Revision,policy.Enabled,definition=DriftPolicies.Read(policy)});}catch(UnauthorizedAccessException){}
        }return Ok(new{items=result.Take(200),truncated=result.Count>200});
    }
    [HttpPost]
    public Task<IActionResult> Save(SaveDriftPolicy request)=>SaveCore(null,request);
    [HttpPut("{id:guid}")]
    public Task<IActionResult> Update(Guid id,SaveDriftPolicy request)=>SaveCore(id,request);
    private async Task<IActionResult> SaveCore(Guid? id,SaveDriftPolicy request) {
        var baseline=await db.SchemaSnapshots.AsNoTracking().SingleOrDefaultAsync(s=>s.Id==request.BaselineSnapshotId);if(baseline is null)return NotFound();await EnvironmentVisibility.RequireSnapshotAsync(db,baseline);
        try{DriftPolicies.Validate(request,baseline);}catch(InvalidOperationException ex){return BadRequest(new{message=ex.Message});}
        var key=EnvironmentPolicies.EnvironmentKey(request.Environment);var targets=await db.Targets.Where(t=>request.Definition.TargetIds.Contains(t.Id)).ToArrayAsync();
        if(targets.Length!=request.Definition.TargetIds.Length || targets.Any(t=>EnvironmentPolicies.EnvironmentKey(t.Environment)!=key))return BadRequest(new{message="Every policy target must be available in its declared environment."});
        if (targets.Any(t => t.Engine != baseline.Engine)) return BadRequest(new { message = NativeSchema.DifferentEngines });
        foreach(var target in targets)await db.RequireEnvironmentAsync(target,WorkspacePermission.Query|WorkspacePermission.ManageConnections);
        var policy=id.HasValue?await db.DriftPolicies.SingleOrDefaultAsync(p=>p.Id==id):new DriftPolicy();if(policy is null)return NotFound();if(id.HasValue && policy.Revision!=request.Revision)return Conflict(new{message="The policy changed. Refresh it."});if(!id.HasValue)db.DriftPolicies.Add(policy);
        policy.Name=request.Name.Trim();policy.Environment=key;policy.BaselineSnapshotId=baseline.Id;policy.BaselineSha256=ReleaseService.Hash(baseline.Content);policy.DefinitionJson=JsonSerializer.Serialize(request.Definition);policy.Enabled=request.Enabled;policy.Revision=DriftPolicies.Hash(policy);await db.SaveChangesAsync();return Ok(new{policy.Id,policy.Revision});
    }
    public sealed record CheckRequest(string Revision,Guid[] TargetIds,Dictionary<Guid,Guid>? ProfileSelections=null);
    [HttpPost("{id:guid}/checks")]
    public async Task<IActionResult> Check(Guid id,CheckRequest request,CancellationToken ct) {
        var policy=await db.DriftPolicies.AsNoTracking().SingleOrDefaultAsync(p=>p.Id==id,ct);if(policy is null)return NotFound();if(!policy.Enabled || policy.Revision!=request.Revision)return Conflict(new{message="The enabled policy revision changed. Review it."});
        var definition=DriftPolicies.Read(policy);if(request.TargetIds is not {Length:>0 and <=20} || request.TargetIds.Distinct().Count()!=request.TargetIds.Length || request.TargetIds.Except(definition.TargetIds).Any())return BadRequest(new{message="Select 1–20 distinct targets in this policy."});
        var baseline=await DriftPolicies.BaselineAsync(db,policy.BaselineSnapshotId,policy.BaselineSha256);var baselineObjects=DriftPolicies.Scope(JsonSerializer.Deserialize<SchemaSnapshotObject[]>(baseline.Content) ?? [],definition);DriftPolicies.Serialize(baselineObjects);
        var observations=new List<DriftObservation>();foreach(var targetId in request.TargetIds){
            var target=await db.Targets.SingleOrDefaultAsync(t=>t.Id==targetId,ct);if(target is null || EnvironmentPolicies.EnvironmentKey(target.Environment)!=policy.Environment)return Conflict(new{message="A policy target changed environment or ownership."});await db.RequireEnvironmentAsync(target,WorkspacePermission.Query,ct);
            if (target.Engine != baseline.Engine) return Conflict(new { message = NativeSchema.DifferentEngines });
            var connection=await db.EngineConnectionAsync(target,crypto,profileId:request.ProfileSelections?.TryGetValue(targetId,out var selected)==true?selected:null,ct:ct);
            string status="CaptureFailed",json="",hash="",databaseKey="";DriftFinding[] findings=[];
            try{var captured=await capture.ReadAsync(target.Engine,connection,definition.ObjectTypes,ct);databaseKey=SandboxAccess.Key(captured.Identity.Server,captured.Identity.Database);var live=DriftPolicies.Scope(captured.Objects.Values,definition);json=DriftPolicies.Serialize(live);hash=ReleaseService.Hash(json);findings=DriftPolicies.Findings(policy,target,databaseKey,baselineObjects,live);status=findings.Length==0?"Clean":"Drift";}
            catch(OperationCanceledException) when(ct.IsCancellationRequested){throw;}
            catch(Exception){/* Native catalog errors may contain schema text or credentials; persist only the failure class. */}
            var observation=new DriftObservation{PolicyId=policy.Id,PolicyRevision=policy.Revision,BaselineSnapshotId=baseline.Id,BaselineSha256=policy.BaselineSha256,TargetId=target.Id,TargetRevision=target.Revision,Environment=policy.Environment,DatabaseKey=databaseKey,ActorUserId=db.ActorUserId!.Value,Status=status,LiveSha256=hash,EncryptedLiveJson=json.Length==0?"":crypto.Encrypt(json),FindingsJson=JsonSerializer.Serialize(findings),Fingerprint=ReleaseService.Hash(policy.Revision+"\0"+target.Id+"\0"+target.Revision+"\0"+databaseKey+"\0"+hash)};db.DriftObservations.Add(observation);observations.Add(observation);
        }
        await db.SaveChangesAsync(ct);var result=new List<object>();foreach(var observation in observations)result.Add(await DriftPolicies.ViewAsync(db,observation,DateTime.UtcNow));return Ok(result);
    }
    [HttpGet("{id:guid}/observations")]
    public async Task<IActionResult> Observations(Guid id) {
        if(!await db.DriftPolicies.AnyAsync(p=>p.Id==id))return NotFound();var result=new List<object>();foreach(var observation in await db.DriftObservations.AsNoTracking().Where(o=>o.PolicyId==id).OrderByDescending(o=>o.CreatedAtUtc).Take(101).ToArrayAsync())try{result.Add(await DriftPolicies.ViewAsync(db,observation,DateTime.UtcNow));}catch(UnauthorizedAccessException){}
        return Ok(new{items=result.Take(100),truncated=result.Count>100});
    }
    public sealed record DecisionRequest(Guid Id,string ObjectKey,string Fingerprint,string Kind,string Reason,DateTime ExpiresAtUtc);
    [HttpPost("observations/{observationId:guid}/decisions")]
    public async Task<IActionResult> Decide(Guid observationId,DecisionRequest request) {
        var observation=await Observation(observationId);if(observation is null)return NotFound();
        if(request.Kind=="Exception" && !db.Permissions.HasFlag(WorkspacePermission.ManageMembers))return Forbid();
        var expires=AsUtc(request.ExpiresAtUtc);if(request.Id==Guid.Empty || request.Kind is not("Acknowledge" or "Exception") || string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Length>2000 || expires<=DateTime.UtcNow || expires>DateTime.UtcNow.AddDays(30))return BadRequest(new{message="Use an acknowledgement/exception with a reason and expiry within 30 days."});
        if(!(JsonSerializer.Deserialize<DriftFinding[]>(observation.FindingsJson) ?? []).Any(f=>f.ObjectKey==request.ObjectKey && f.Fingerprint==request.Fingerprint))return Conflict(new{message="This finding differs from the observed revision."});
        var policy=await db.DriftPolicies.AsNoTracking().SingleAsync(p=>p.Id==observation.PolicyId);if(policy.Revision!=observation.PolicyRevision)return Conflict(new{message="Check the current policy revision before adding a decision."});
        bool Matches(DriftDecision d)=>d.ActorUserId==db.ActorUserId && d.ObservationId==observationId && d.ObjectKey==request.ObjectKey && d.FindingFingerprint==request.Fingerprint && d.Kind==request.Kind && d.Reason==request.Reason.Trim() && d.ExpiresAtUtc==expires;
        var existing=await db.DriftDecisions.AsNoTracking().SingleOrDefaultAsync(d=>d.Id==request.Id);if(existing is not null)return Matches(existing)?Ok(new{existing.Id}):Conflict(new{message="The decision ID contains another submission."});
        var decision=new DriftDecision{Id=request.Id,ObservationId=observation.Id,PolicyId=observation.PolicyId,PolicyRevision=observation.PolicyRevision,TargetId=observation.TargetId,ObjectKey=request.ObjectKey,FindingFingerprint=request.Fingerprint,Kind=request.Kind,Reason=request.Reason.Trim(),ActorUserId=db.ActorUserId!.Value,ExpiresAtUtc=expires};db.DriftDecisions.Add(decision);
        try{await db.SaveChangesAsync();}catch(DbUpdateException ex) when(ex.InnerException is Microsoft.Data.Sqlite.SqliteException{SqliteErrorCode:19}){db.ChangeTracker.Clear();existing=await db.DriftDecisions.AsNoTracking().SingleOrDefaultAsync(d=>d.Id==request.Id);if(existing is null)throw;return Matches(existing)?Ok(new{existing.Id}):Conflict(new{message="The decision ID contains another submission."});}return Ok(new{decision.Id});
    }
    public sealed record RevokeRequest(Guid Id,string Reason);
    [HttpPost("decisions/{id:guid}/revoke")]
    public async Task<IActionResult> Revoke(Guid id,RevokeRequest request) {
        var decision=await db.DriftDecisions.AsNoTracking().SingleOrDefaultAsync(d=>d.Id==id);if(decision is null)return NotFound();if(await Observation(decision.ObservationId) is null)return NotFound();
        if(!db.Permissions.HasFlag(WorkspacePermission.ManageMembers) && (decision.Kind!="Acknowledge" || decision.ActorUserId!=db.ActorUserId))return Forbid();
        if(request.Id==Guid.Empty || decision.Kind=="Revoke" || string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Length>2000)return BadRequest();
        if(await db.DriftDecisions.AnyAsync(d=>d.Kind=="Revoke" && d.RevokesId==id))return Ok(new{revoked=true});
        db.DriftDecisions.Add(new(){Id=request.Id,ObservationId=decision.ObservationId,PolicyId=decision.PolicyId,PolicyRevision=decision.PolicyRevision,TargetId=decision.TargetId,ObjectKey=decision.ObjectKey,FindingFingerprint=decision.FindingFingerprint,Kind="Revoke",Reason=request.Reason.Trim(),ActorUserId=db.ActorUserId!.Value,RevokesId=decision.Id,ExpiresAtUtc=decision.ExpiresAtUtc});await db.SaveChangesAsync();return Ok(new{revoked=true});
    }
    public sealed record RemediationRequest(string Fingerprint,string[] ObjectKeys,bool IncludeDrops=false,Guid? ProfileId=null,string? Version=null,string? Name=null);
    private async Task<DriftObservation?> Observation(Guid id) {
        var observation=await db.DriftObservations.AsNoTracking().SingleOrDefaultAsync(o=>o.Id==id);if(observation is null)return null;await DriftPolicies.ViewAsync(db,observation,DateTime.UtcNow);return observation;
    }
    private async Task<(DriftPolicy Policy,DriftObservation Observation,IReadOnlyDictionary<string,SchemaSnapshotObject> Baseline,IReadOnlyDictionary<string,SchemaSnapshotObject> Live)> Remediation(Guid id,RemediationRequest request,CancellationToken ct) {
        var observation=await Observation(id) ?? throw new InvalidOperationException("The drift observation is unavailable.");var policy=await db.DriftPolicies.AsNoTracking().SingleAsync(p=>p.Id==observation.PolicyId,ct);
        if(policy.Revision!=observation.PolicyRevision || observation.Status!="Drift" || observation.Fingerprint!=request.Fingerprint || request.ObjectKeys is not {Length:>0 and <=100} || request.ObjectKeys.Except((JsonSerializer.Deserialize<DriftFinding[]>(observation.FindingsJson) ?? []).Select(f=>f.ObjectKey)).Any())throw new InvalidOperationException("Select current observed findings before drafting remediation.");
        var target=await db.Targets.SingleOrDefaultAsync(t=>t.Id==observation.TargetId,ct) ?? throw new InvalidOperationException("The drift target is unavailable.");await db.RequireEnvironmentAsync(target,WorkspacePermission.Query|WorkspacePermission.Deploy,ct);
        if(target.Revision!=observation.TargetRevision || EnvironmentPolicies.EnvironmentKey(target.Environment)!=observation.Environment)throw new InvalidOperationException("The observed target changed. Check it again.");
        var definition=DriftPolicies.Read(policy);var captured=await capture.ReadAsync(target.Engine,await db.EngineConnectionAsync(target,crypto,profileId:request.ProfileId,ct:ct),definition.ObjectTypes,ct);if(SandboxAccess.Key(captured.Identity.Server,captured.Identity.Database)!=observation.DatabaseKey)throw new InvalidOperationException("The observed physical database changed. Capture and review again.");var live=DriftPolicies.Scope(captured.Objects.Values,definition);
        if(ReleaseService.Hash(DriftPolicies.Serialize(live))!=observation.LiveSha256)throw new InvalidOperationException("Live schema changed since observation. Check and review again.");
        var frozenJson=crypto.Decrypt(observation.EncryptedLiveJson);if(ReleaseService.Hash(frozenJson)!=observation.LiveSha256)throw new InvalidOperationException("The encrypted observation hash changed.");
        var baseline=await DriftPolicies.BaselineAsync(db,observation.BaselineSnapshotId,observation.BaselineSha256);
        return(policy,observation,DriftPolicies.Scope(JsonSerializer.Deserialize<SchemaSnapshotObject[]>(baseline.Content) ?? [],definition),DriftPolicies.Scope(JsonSerializer.Deserialize<SchemaSnapshotObject[]>(frozenJson) ?? [],definition));
    }
    [HttpPost("observations/{id:guid}/migration")]
    public async Task<IActionResult> Migration(Guid id,RemediationRequest request,CancellationToken ct) {
        try{var data=await Remediation(id,request,ct);var draft=SchemaMigrationDraftBuilder.Build(data.Baseline,data.Live,request.ObjectKeys,request.IncludeDrops,DriftPolicies.Read(data.Policy).Options,null,data.Policy.Name,"Observed target",User.Identity?.Name ?? "Unknown",DateTime.UtcNow,request.Version,request.Name);if(draft.ObjectCount==0)return BadRequest(new{message="Select actionable findings and explicitly allow drops when required."});return Ok(draft);}
        catch(Exception ex) when(ex is InvalidOperationException or ArgumentException){return Conflict(new{message=ex.Message});}
    }
    public sealed record FreezeRemediationRequest(RemediationRequest Review,string File,string Revision);
    [HttpPost("observations/{id:guid}/release")]
    public async Task<IActionResult> Freeze(Guid id,FreezeRemediationRequest request,CancellationToken ct) {
        try{
            var data=await Remediation(id,request.Review,ct);GitReleaseService.ValidatePath(request.File);if(request.File.Contains('/') || !request.File.EndsWith(".sql",StringComparison.OrdinalIgnoreCase))return BadRequest();var path=db.MigrationPath(environment.ContentRootPath);
            ReleaseBundle release;
            lock(MigrationParser.FileAccessLock){var full=Path.Combine(path,request.File);if(!System.IO.File.Exists(full))return NotFound();var content=System.IO.File.ReadAllText(full);var metadata=MigrationMetadataStore.Read(path).GetValueOrDefault(request.File) ?? MigrationMetadata.Empty;if(MigrationMetadataStore.Revision(content,metadata)!=request.Revision)return Conflict(new{message="The reviewed migration file changed."});
                release=ReleaseService.FreezeAsync(db,parser,path,new FreezeReleaseRequest("Remediation: "+data.Policy.Name,[MigrationParser.VersionOf(request.File)],SourceRevision:$"drift:{data.Policy.Id}:{data.Policy.Revision}:{data.Observation.Id}:{data.Observation.Fingerprint}",SchemaPreconditionKeys:request.Review.ObjectKeys.Distinct().ToArray(),ExpectedSchema:DeploymentPreflight.CompareScope(request.Review.ObjectKeys.Distinct().ToArray(),data.Live))).GetAwaiter().GetResult();}
            await db.SaveChangesAsync(ct);return Ok(new{release.Id,release.Sha256,sourceObservationId=data.Observation.Id,schemaPreconditionKeys=request.Review.ObjectKeys});
        }catch(Exception ex) when(ex is InvalidOperationException or ArgumentException){return Conflict(new{message=ex.Message});}
    }
    private static DateTime AsUtc(DateTime date)=>date.Kind==DateTimeKind.Unspecified?DateTime.SpecifyKind(date,DateTimeKind.Utc):date.ToUniversalTime();
}
