using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;

namespace SqlDeploy.Api.Controllers;

[ApiController,Route("api/clone-jobs")]
public sealed class CloneJobsController(AppDbContext db,CryptoService crypto) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List()=>Ok((await db.CloneJobs.AsNoTracking().OrderByDescending(j=>j.CreatedAtUtc).Take(100).ToArrayAsync()).Select(View));
    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id){var job=await db.CloneJobs.AsNoTracking().SingleOrDefaultAsync(j=>j.Id==id);return job is null?NotFound():Ok(View(job));}
    [HttpPost]
    public async Task<IActionResult> Create(CreateCloneJobRequest request,CancellationToken ct) {
        try {
            CloneCopyRules.Validate(request);
            var expires=request.ExpiresAtUtc.Kind==DateTimeKind.Unspecified?DateTime.SpecifyKind(request.ExpiresAtUtc,DateTimeKind.Utc):request.ExpiresAtUtc.ToUniversalTime();
            if(expires<DateTime.UtcNow.AddMinutes(10) || expires>DateTime.UtcNow.AddDays(30))return BadRequest(new{message="Sandbox expiry must be between 10 minutes and 30 days."});
            var submission=await ApiIdempotency.BeginAsync(db,HttpContext,"clone-jobs",request);
            if(submission.ReplayId is {} previous)return await Get(previous);
            var sourceBinding=await db.BindProfilesAsync([request.SourceTargetId],false,request.ProfileSelections,allowNative:true);
            var destinationBinding=await db.BindProfilesAsync([request.DestinationTargetId],true,request.ProfileSelections,allowNative:true);
            var source=await db.Targets.SingleAsync(t=>t.Id==request.SourceTargetId,ct);var destination=await db.Targets.SingleAsync(t=>t.Id==request.DestinationTargetId,ct);
            if (source.Engine != destination.Engine) return BadRequest(new { message = "Select the same database engine for both connections." });
            await db.RequireEnvironmentAsync(destination,WorkspacePermission.ManageConnections);
            var sourceConnection=await db.EngineConnectionAsync(source,crypto,profileId:sourceBinding.Single().ProfileId);
            var destinationConnection=await db.EngineConnectionAsync(destination,crypto,"Write",profileId:destinationBinding.Single().ProfileId);
            var sourceIdentity=await SandboxAccess.IdentityAsync(sourceConnection,ct,source.Engine);var destinationIdentity=await SandboxAccess.IdentityAsync(destinationConnection,ct,destination.Engine);
            if(SandboxAccess.Key(sourceIdentity.Server,sourceIdentity.Database)==SandboxAccess.Key(destinationIdentity.Server,destinationIdentity.Database))return BadRequest(new{message="Source and destination resolve to the same physical database."});
            if (destination.Engine != DatabaseEngines.SqlServer)
            {
                if (!await NativeClone.IsEmptyAsync(destination.Engine, destinationConnection, ct))
                    return BadRequest(new { message = "Select an empty disposable user database." });
            }
            else await using (var check = new SqlConnection(destinationConnection))
            {
                await check.OpenAsync(ct);
                if (!await DatabaseCloneService.IsEmptyDestinationAsync(check, ct)) return BadRequest(new { message = "Select an empty disposable user database." });
            }
            if (source.Engine == DatabaseEngines.SqlServer && request.DataTables.Length > 0 && !request.UseReadCommitted)
            {
                await using var check = new SqlConnection(sourceConnection);
                await check.OpenAsync(ct);
                await DatabaseCloneService.RequireSnapshotAsync(check, ct);
            }
            var spec=CloneCopyRules.CreateSpec(request);var json=JsonSerializer.Serialize(spec);
            var job=new CloneJob{ActorUserId=db.ActorUserId!.Value,SourceTargetId=source.Id,DestinationTargetId=destination.Id,EncryptedRequest=crypto.Encrypt(json),RequestSha256=ReleaseService.Hash(json),ProfileBindingsJson=JsonSerializer.Serialize(sourceBinding.Concat(destinationBinding)),ServerName=destinationIdentity.Server,DatabaseName=destinationIdentity.Database,ActiveDestinationKey=SandboxAccess.Key(destinationIdentity.Server,destinationIdentity.Database),ExpiresAtUtc=expires};
            db.CloneJobs.Add(job);var actual=await submission.CommitAsync(job.Id);return await Get(actual);
        }catch(System.Data.Common.DbException){return BadRequest(new { message="Cannot inspect sandbox databases. Check connection settings and permissions." });}
        catch(InvalidOperationException ex){return BadRequest(new{message=ex.Message});}
        catch(DbUpdateException ex) when(ex.InnerException is Microsoft.Data.Sqlite.SqliteException{SqliteErrorCode:19}){return Conflict(new{message="This database is already reserved by another sandbox job."});}
    }
    [HttpPost("{id:guid}/cancel")]
    public async Task<IActionResult> Cancel(Guid id) {
        var job=await db.CloneJobs.SingleOrDefaultAsync(j=>j.Id==id);if(job is null)return NotFound();
        if(job.ActorUserId!=db.ActorUserId && !db.Permissions.HasFlag(WorkspacePermission.ManageConnections))return Forbid();
        if(job.Status is not("Queued" or "Running"))return Conflict();
        job.CancellationRequestedAtUtc=DateTime.UtcNow;if(job.Status=="Queued"){job.Status="Quarantined";job.Phase="Cancelled before copy; verify cleanup";job.FinishedAtUtc=DateTime.UtcNow;}
        await db.SaveChangesAsync();return Ok(View(job));
    }
    public sealed record CleanupRequest(Guid? ProfileId=null);
    [HttpPost("{id:guid}/cleanup")]
    public async Task<IActionResult> Cleanup(Guid id,CleanupRequest request) {
        var job=await db.CloneJobs.SingleOrDefaultAsync(j=>j.Id==id);if(job is null)return NotFound();if(job.ActiveDestinationKey is null)return Conflict();
        if(job.Status is "Running" or "Cleaning")return Conflict(new{message="Wait for active copying or cleanup to finish before requesting cleanup."});
        var bindings=await db.BindProfilesAsync([job.DestinationTargetId],true,request.ProfileId is {} profile?new Dictionary<Guid,Guid>{{job.DestinationTargetId,profile}}:null,allowNative:true);
        var target=await db.Targets.SingleAsync(t=>t.Id==job.DestinationTargetId);await db.RequireEnvironmentAsync(target,WorkspacePermission.ManageConnections);
        job.CleanupBindingJson=JsonSerializer.Serialize(bindings);job.CleanupActorUserId=db.ActorUserId;job.CleanupRequestedAtUtc=DateTime.UtcNow;job.Status="CleanupQueued";await db.SaveChangesAsync();return Ok(View(job));
    }
    private static DateTime? Utc(DateTime? date)=>date is {} value?DateTime.SpecifyKind(value,DateTimeKind.Utc):null;
    private static object View(CloneJob j)=>new{j.Id,j.SourceTargetId,j.DestinationTargetId,j.ActorUserId,j.RequestSha256,j.Status,j.Phase,j.TablesCopied,j.RowsCopied,createdAtUtc=Utc(j.CreatedAtUtc),expiresAtUtc=Utc(j.ExpiresAtUtc),finishedAtUtc=Utc(j.FinishedAtUtc),cancellationRequestedAtUtc=Utc(j.CancellationRequestedAtUtc),cleanupRequestedAtUtc=Utc(j.CleanupRequestedAtUtc),quarantined=j.ActiveDestinationKey!=null && (j.Status!="Ready" || j.ExpiresAtUtc<=DateTime.UtcNow)};
}
