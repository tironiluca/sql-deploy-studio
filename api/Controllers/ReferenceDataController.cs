using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;

namespace SqlDeploy.Api.Controllers;

[ApiController,Route("api/reference-data")]
public sealed class ReferenceDataController(AppDbContext db,CryptoService crypto) : ControllerBase
{
    [HttpGet("targets/{targetId:guid}/tables")]
    public async Task<IActionResult> Tables(Guid targetId)
    {
        var target=await db.Targets.FindAsync(targetId);if(target is null)return NotFound();
        try {return Ok(await ReferenceDataService.CatalogAsync(await db.EngineConnectionAsync(target,crypto),HttpContext.RequestAborted,target.Engine));}
        catch(InvalidOperationException ex){return BadRequest(new{message=ex.Message});}
        catch(System.Data.Common.DbException){return BadRequest(new{message="Reference-data metadata could not be loaded. Check database permissions and connectivity."});}
    }

    [HttpPost("compare-tables")]
    public async Task<IActionResult> CompareTables(ReferenceBatchRequest request)
    {
        try {
            if(request.SourceTargetId==request.DestinationTargetId)return BadRequest(new{message="Choose different source and destination connections."});
            if(request.Tables is not {Length:>0 and <=20})return BadRequest(new{message="Select 1–20 reference tables."});
            var ids=new[]{request.SourceTargetId,request.DestinationTargetId};
            var targets=await db.Targets.Where(t=>ids.Contains(t.Id)).ToDictionaryAsync(t=>t.Id);
            if(targets.Count!=2)return NotFound();
            var engine=targets[ids[0]].Engine;
            if(engine!=targets[ids[1]].Engine)return BadRequest(new{message="Choose connections with the same database engine."});
            var source=await db.EngineConnectionAsync(targets[ids[0]],crypto);var destination=await db.EngineConnectionAsync(targets[ids[1]],crypto);
            var capture=await ReferenceDataService.ReadBatchAsync(source,destination,request,HttpContext.RequestAborted,engine);
            var comparisons=capture.Select(t=>{var changes=ReferenceDataService.BatchChanges(t);return new ReferenceTableComparison(t.Specification,t.Capture.Source.Columns,changes.Count(c=>c.Kind=="Insert"),changes.Count(c=>c.Kind=="Update"),changes);}).ToArray();
            var bindings=new List<ProfileBinding>();
            foreach(var target in targets.Values){var profile=await db.ResolveProfileAsync(target);bindings.Add(new(target.Id,profile.Id,profile.Revision,target.Revision,target.ConnectionContext));}
            var preview=new ReferenceDataPreview{ActorUserId=db.ActorUserId!.Value,SourceTargetId=ids[0],DestinationTargetId=ids[1],SpecificationJson=JsonSerializer.Serialize(capture.Select(t=>t.Specification).ToArray()),
                ProfileBindingsJson=JsonSerializer.Serialize(bindings),EncryptedCapture=crypto.Encrypt(JsonSerializer.Serialize(capture)),Fingerprint=ReferenceDataService.Fingerprint(capture)};
            db.ReferenceDataPreviews.Add(preview);await db.SaveChangesAsync();
            return Ok(new ReferenceBatchView(preview.Id,preview.Fingerprint,preview.ExpiresAtUtc,comparisons.Sum(t=>t.Inserts),comparisons.Sum(t=>t.Updates),comparisons));
        }catch(InvalidOperationException ex){return BadRequest(new{message=ex.Message});}
        catch(System.Data.Common.DbException){return BadRequest(new{message="Reference-data capture failed. Check table metadata, supported types and database permissions."});}
    }

    [HttpPost("compare")]
    public async Task<IActionResult> Compare(ReferenceCompareRequest request)
    {
        try {
            ReferenceDataService.Validate(request.Table);
            if(request.SourceTargetId==request.DestinationTargetId)return BadRequest(new{message="Choose different source and destination connections."});
            var ids=new[]{request.SourceTargetId,request.DestinationTargetId};
            var targets=await db.Targets.Where(t=>ids.Contains(t.Id)).ToDictionaryAsync(t=>t.Id);
            if(targets.Count!=2)return NotFound();
            var engine=targets[ids[0]].Engine;
            if(engine!=targets[ids[1]].Engine)return BadRequest(new{message="Choose connections with the same database engine."});
            var source=await db.EngineConnectionAsync(targets[ids[0]],crypto);var destination=await db.EngineConnectionAsync(targets[ids[1]],crypto);
            var capture=new ReferenceCapture(await ReferenceDataService.ReadAsync(source,request.Table,HttpContext.RequestAborted,engine),await ReferenceDataService.ReadAsync(destination,request.Table,HttpContext.RequestAborted,engine));
            var changes=ReferenceDataService.Compare(request.Table,capture);
            var bindings=new List<ProfileBinding>();
            foreach(var target in targets.Values){var profile=await db.ResolveProfileAsync(target);bindings.Add(new(target.Id,profile.Id,profile.Revision,target.Revision,target.ConnectionContext));}
            var preview=new ReferenceDataPreview{ActorUserId=db.ActorUserId!.Value,SourceTargetId=ids[0],DestinationTargetId=ids[1],SpecificationJson=JsonSerializer.Serialize(request.Table),
                ProfileBindingsJson=JsonSerializer.Serialize(bindings),EncryptedCapture=crypto.Encrypt(JsonSerializer.Serialize(capture)),Fingerprint=ReferenceDataService.Fingerprint(capture)};
            db.ReferenceDataPreviews.Add(preview);await db.SaveChangesAsync();
            return Ok(new ReferenceCompareView(preview.Id,preview.Fingerprint,preview.ExpiresAtUtc,capture.Source.Columns,changes.Count(c=>c.Kind=="Insert"),changes.Count(c=>c.Kind=="Update"),changes.Count(c=>c.Kind=="Delete"),changes));
        } catch(InvalidOperationException ex){return BadRequest(new{message=ex.Message});}
        catch(System.Data.Common.DbException){return BadRequest(new{message="Reference-data capture failed. Check table metadata, supported types and database permissions."});}
    }
    public sealed record GenerateRequest(string Fingerprint,string[] ChangeIds,bool IncludeDeletes=false);
    [HttpPost("{id:guid}/migration")]
    public async Task<IActionResult> Migration(Guid id,GenerateRequest request)
    {
        var preview=await db.ReferenceDataPreviews.SingleOrDefaultAsync(p=>p.Id==id);if(preview is null)return NotFound();
        if(preview.ExpiresAtUtc<=DateTime.UtcNow || preview.Fingerprint!=request.Fingerprint)return Conflict(new{message="The preview expired or changed. Compare again."});
        try {
            var targets=await db.Targets.Where(t=>t.Id==preview.SourceTargetId || t.Id==preview.DestinationTargetId).ToDictionaryAsync(t=>t.Id);
            if(targets.Count!=2)return NotFound();
            var engine=targets[preview.SourceTargetId].Engine;
            if(engine!=targets[preview.DestinationTargetId].Engine)return Conflict(new{message="Connection engines changed. Compare again."});
            var original=JsonSerializer.Deserialize<ProfileBinding[]>(preview.ProfileBindingsJson)!;
            var connections=new Dictionary<Guid,string>();
            foreach(var entry in original) {
                var target=targets[entry.TargetId];var profile=await db.ResolveProfileAsync(target,profileId:entry.ProfileId);
                if(target.Revision!=entry.TargetRevision || profile.Revision!=entry.Revision || db.SelectedProfiles.TryGetValue(target.Id,out var selected) && selected!=entry.ProfileId)return Conflict(new{message="Connection or credential selection changed. Compare again."});
                connections[target.Id]=await db.EngineConnectionAsync(target,crypto,profileId:entry.ProfileId);
            }
            await db.RequireEnvironmentAsync(targets[preview.DestinationTargetId],WorkspacePermission.Deploy);
            SchemaMigrationDraftView draft;
            if(preview.SpecificationJson.StartsWith('[')) {
                if(request.IncludeDeletes)return BadRequest(new{message="Multiple-table scripts support inserts and updates only."});
                var specs=JsonSerializer.Deserialize<ReferenceTableSpec[]>(preview.SpecificationJson)!;
                var captures=await ReferenceDataService.ReadBatchAsync(connections[preview.SourceTargetId],connections[preview.DestinationTargetId],specs,HttpContext.RequestAborted,engine);
                if(ReferenceDataService.Fingerprint(captures)!=preview.Fingerprint)return Conflict(new{message="Compared data, primary keys or relationships changed. Compare again before generating a script."});
                draft=ReferenceDataService.BuildBatch(captures,request.ChangeIds ?? [],DateTime.UtcNow,engine);
            } else {
                var spec=JsonSerializer.Deserialize<ReferenceTableSpec>(preview.SpecificationJson)!;
                var current=new ReferenceCapture(await ReferenceDataService.ReadAsync(connections[preview.SourceTargetId],spec,HttpContext.RequestAborted,engine),await ReferenceDataService.ReadAsync(connections[preview.DestinationTargetId],spec,HttpContext.RequestAborted,engine));
                if(ReferenceDataService.Fingerprint(current)!=preview.Fingerprint)return Conflict(new{message="Compared data changed. Compare again before generating a migration."});
                draft=ReferenceDataService.Build(spec,current,request.ChangeIds ?? [],request.IncludeDeletes,DateTime.UtcNow,engine);
            }
            return Ok(new{draft.FileName,draft.Version,draft.Content,draft.ObjectCount,draft.Warnings,QuerySql=ReferenceDataService.QueryScript(draft.Content,engine)});
        }catch(InvalidOperationException ex){return BadRequest(new{message=ex.Message});}
        catch(System.Data.Common.DbException){return BadRequest(new{message="Reference-data capture failed. Check table metadata, supported types and database permissions."});}
    }
}
