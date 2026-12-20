using System.Data.Common;
using Dapper;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;

namespace SqlDeploy.Api.Controllers;

[ApiController,Route("api/deployments")]
public sealed class DeploymentRecoveryController(AppDbContext db,CryptoService crypto,IDbContextFactory<AppDbContext> factory) : ControllerBase
{
    [HttpGet("{id:guid}/steps")]
    public async Task<IActionResult> Steps(Guid id)
    {
        if(!await db.Deployments.AnyAsync(d=>d.Id==id))return NotFound();
        var canRead=db.ActiveWorkspace is null || db.Permissions.HasFlag(WorkspacePermission.Query);
        var steps=await db.DeploymentSteps.AsNoTracking().Where(s=>s.DeploymentId==id).OrderBy(s=>s.StartedAtUtc).ToListAsync();
        var deployment=await db.Deployments.AsNoTracking().SingleAsync(d=>d.Id==id);
        var visible=await EnvironmentVisibility.TargetsAsync(db,steps.Select(s=>s.TargetId),WorkspacePermission.Query,await EnvironmentVisibility.DeploymentPlanAsync(db,deployment));
        return Ok(new {reconciledAtUtc=Utc(deployment.ReconciledAtUtc),deployment.ReconciledBy,
            reconciliationNotes=canRead && steps.All(s=>visible.Contains(s.TargetId)) && (steps.Count>0 || await EnvironmentVisibility.EnvironmentAsync(db,null,WorkspacePermission.Query))?deployment.ReconciliationNotes:null,
            steps=steps.Select(s=>new {s.Id,s.AttemptId,s.TargetId,s.TargetName,s.Version,s.Direction,s.State,s.TransactionMode,s.MigrationHash,s.ScriptHash,
                databaseServer=canRead && visible.Contains(s.TargetId)?s.DatabaseServer:null,databaseName=canRead && visible.Contains(s.TargetId)?s.DatabaseName:null,message=canRead && visible.Contains(s.TargetId)?s.Message:null,
                startedAtUtc=Utc(s.StartedAtUtc),finishedAtUtc=Utc(s.FinishedAtUtc),s.ReviewedBy,reviewNotes=canRead && visible.Contains(s.TargetId)?s.ReviewNotes:null}).ToArray()});
    }

    public sealed record ReconcileRequest(string Notes,bool AcknowledgeUnknown=false);
    [Authorize(Policy="CanApprove"),HttpPost("{id:guid}/reconcile")]
    public async Task<IActionResult> Reconcile(Guid id,ReconcileRequest request,CancellationToken ct)
    {
        try{return await ReconcileCore(id,request,ct);}
        catch(Exception exception) when(exception is DbException or ArgumentException){return BadRequest(new {message="Could not inspect the original database. Check connectivity, access to migration history and receipt tables, and database lock permissions. Manual acknowledgement also needs permission to update receipt metadata."});}
    }

    private async Task<IActionResult> ReconcileCore(Guid id,ReconcileRequest request,CancellationToken ct)
    {
        var deployment=await db.Deployments.SingleOrDefaultAsync(d=>d.Id==id,ct);
        if(deployment is null)return NotFound();
        if(deployment.ReconciledAtUtc.HasValue)return Conflict(new {message="This run was already reconciled."});
        if(deployment.Status is not (DeploymentStatuses.NeedsReconciliation or DeploymentStatuses.PartiallyApplied or DeploymentStatuses.RollbackFailed))
            return Conflict(new {message="Only interrupted or partially completed runs can be reconciled."});
        var now=DateTime.UtcNow;
        if(await db.DeploymentAttempts.AnyAsync(a=>a.DeploymentId==id && a.State==DeploymentStatuses.Running && a.LeaseExpiresAtUtc>now,ct))
            return Conflict(new {message="The worker still owns an active execution lease."});
        if(string.IsNullOrWhiteSpace(request.Notes)||request.Notes.Length>4000)return BadRequest(new {message="Record review notes of 1 to 4000 characters."});
        var steps=await db.DeploymentSteps.Where(s=>s.DeploymentId==id).OrderBy(s=>s.StartedAtUtc).ToListAsync(ct);
        var unknown=new List<Guid>();
        var manualReviews=new List<DeploymentStep>();
        var connections=new Dictionary<Guid,(string Engine,string Value)>();
        static Task<IAsyncDisposable> Lock(DbConnection db,CancellationToken token) => db is SqlConnection sql
            ? DatabaseWriteLock.AcquireAsync(sql,30,token) : NativeMigrations.LockAsync(db,30,token);
        static Task<DatabaseIdentity> Identity(DbConnection db,CancellationToken token) => db is SqlConnection sql
            ? TargetMigrationJournal.IdentityAsync(sql,token) : NativeMigrations.IdentityAsync(db,token);
        static Task<MigrationReceipt?> Receipt(DbConnection db,Guid step,CancellationToken token) => db is SqlConnection sql
            ? TargetMigrationJournal.ReadAsync(sql,step,token) : NativeMigrations.ReadReceiptAsync(db,step,token);
        static Task<bool> MatchesHistory(DbConnection db,DeploymentStep step,CancellationToken token) => db is SqlConnection sql
            ? TargetMigrationJournal.CurrentHistoryMatchesAsync(sql,step,token) : NativeMigrations.HistoryMatchesAsync(db,step,token);
        foreach(var group in steps.GroupBy(s=>s.TargetId))
        {
            var target=await db.Targets.SingleOrDefaultAsync(t=>t.Id==group.Key,ct);
            if(target is null)return Conflict(new {message="An original connection is unavailable. Restore its endpoint and authorized credentials before reconciliation."});
            var value = await db.EngineConnectionAsync(target,crypto,request.AcknowledgeUnknown?"Write":"Read",ct:ct);
            connections[target.Id]=(target.Engine,value);
            await using var connection=TargetConnections.Create(target.Engine,value);await connection.OpenAsync(ct);
            await using var writeLock=await Lock(connection,ct);
            var identity=await Identity(connection,ct);
            foreach(var step in group)
            {
                if(step.State is StepStates.CompileChecked or StepStates.Simulated or StepStates.Failed or StepStates.Reviewed)continue;
                var comparison = connection is SqlConnection ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if(!string.Equals(identity.Server,step.DatabaseServer,comparison)||!string.Equals(identity.Database,step.DatabaseName,comparison))
                    return Conflict(new {message="The credential points to a different server or database than the execution journal. Configure access to the original endpoint."});
                var receipt=await Receipt(connection,step.Id,ct);
                if(receipt is not null && !TargetMigrationJournal.Matches(receipt,step))return Conflict(new {message="A SQL receipt does not match the captured operation and script hashes."});
                if(receipt?.State==StepStates.Committed){
                    if(!await MatchesHistory(connection,step,ct)){
                        if(!request.AcknowledgeUnknown){unknown.Add(step.Id);continue;}
                        manualReviews.Add(step);
                        step.Message="Historical commit confirmed; current migration history was reviewed manually because it differs from that receipt.";
                    }else step.Message="Commit and current migration history confirmed by the database receipt.";
                    step.State=StepStates.Committed;
                }
                else if(receipt?.State==StepStates.Failed){step.State=StepStates.Failed;step.Message="Failure with rollback confirmed by the database journal.";}
                else if(!request.AcknowledgeUnknown){unknown.Add(step.Id);continue;}
                else {
                    manualReviews.Add(step);
                    step.State=StepStates.Reviewed;step.Message="Database effects and migration history were reviewed manually; this is not an automatic proof of application or rollback.";
                }
                step.ReviewedBy=User.Identity?.Name??"api";step.ReviewNotes=request.Notes.Trim();step.FinishedAtUtc=receipt?.FinishedAtUtc??DateTime.UtcNow;
            }
        }
        if(unknown.Count>0)return Conflict(new {message="Some steps have no conclusive commit receipt. Inspect SQL effects and repair migration history, then explicitly acknowledge the manual review.",unresolvedStepIds=unknown});
        // A pre-journal interrupted run has no evidence of the commands it may
        // have executed; it always needs an explicit manual review.
        if(steps.Count==0 && !request.AcknowledgeUnknown)return Conflict(new {message="This older run has no step journal. Inspect its effects and acknowledge a manual review."});
        // All identities and receipt hashes have been checked before clearing
        // any SQL-side hold. Record the review attempt independently so an
        // interrupted multi-database acknowledgement remains auditable.
        if(manualReviews.Count>0){
            await using(var audit=await factory.CreateDbContextAsync(ct)){
                audit.AuditEvents.Add(new AuditEvent {WorkspaceId=deployment.WorkspaceId,ActorUserId=db.ActorUserId,Action="BeginManualExecutionReview",ResourceType="Deployment",ResourceId=id.ToString()});
                await audit.SaveChangesAsync(ct);
            }
            foreach(var group in manualReviews.GroupBy(s=>s.TargetId)){
                var (engine,value) = connections[group.Key];
                await using var connection=TargetConnections.Create(engine,value);await connection.OpenAsync(ct);
                await using var writeLock=await Lock(connection,ct);
                var identity=await Identity(connection,ct);
                var comparison = connection is SqlConnection ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (group.Any(step=>!string.Equals(identity.Server,step.DatabaseServer,comparison) || !string.Equals(identity.Database,step.DatabaseName,comparison)))
                    return Conflict(new {message="Database identity changed during review."});
                foreach(var step in group){
                    var receipt=await Receipt(connection,step.Id,ct);
                    if(receipt is not null && !TargetMigrationJournal.Matches(receipt,step))return Conflict(new {message="A database receipt changed during review. Inspect it before retrying."});
                    if(receipt?.State==StepStates.Committed){step.State=StepStates.Committed;continue;}
                    if(receipt?.State==StepStates.Failed){step.State=StepStates.Failed;continue;}
                    if (receipt is not null && connection is not SqlConnection) await NativeMigrations.ReviewAsync(connection,step.Id,id,ct);
                    else if(receipt is not null)await connection.ExecuteAsync(new CommandDefinition("UPDATE dbo.__schema_migration_steps SET state='Reviewed',finished_at=SYSUTCDATETIME() WHERE step_id=@stepId AND operation_id=@operationId AND state IN('Running','Reviewed')",new {stepId=step.Id,operationId=id},commandTimeout:30,cancellationToken:ct));
                }
            }
        }
        var remaining=steps.Where(s=>s.Direction=="Up" && s.State==StepStates.Committed)
            .Any(up=>!steps.Any(down=>down.TargetId==up.TargetId && down.Version==up.Version && down.Direction=="Down" && down.State==StepStates.Committed && down.StartedAtUtc>up.StartedAtUtc));
        deployment.Status=remaining?DeploymentStatuses.PartiallyApplied:DeploymentStatuses.Failed;
        deployment.ReconciledAtUtc=DateTime.UtcNow;deployment.ReconciledBy=User.Identity?.Name??"api";deployment.ReconciliationNotes=request.Notes.Trim();
        var statuses=await db.DeploymentTargetStatuses.Where(t=>t.DeploymentId==id && (t.Status==DeploymentStatuses.NeedsReconciliation || t.Status==DeploymentStatuses.PartiallyApplied || t.Status==DeploymentStatuses.RollbackFailed)).ToListAsync(ct);
        foreach(var status in statuses){
            var changed=steps.Any(up=>up.TargetId==status.TargetId&&up.Direction=="Up"&&up.State==StepStates.Committed&&!steps.Any(down=>down.TargetId==up.TargetId&&down.Version==up.Version&&down.Direction=="Down"&&down.State==StepStates.Committed&&down.StartedAtUtc>up.StartedAtUtc));
            status.Status=changed?DeploymentStatuses.PartiallyApplied:"Reviewed";status.Message="Execution review recorded. See the migration step journal and review notes.";status.FinishedAt=DateTime.UtcNow;
        }
        if(deployment.PipelineId.HasValue){
            var later=await db.Deployments.Where(d=>d.PipelineId==deployment.PipelineId && d.StageIndex>deployment.StageIndex && d.Status==DeploymentStatuses.Blocked).ToListAsync(ct);
            foreach(var stage in later)stage.Status=DeploymentStatuses.Cancelled;
        }
        db.AuditEvents.Add(new AuditEvent {WorkspaceId=deployment.WorkspaceId,ActorUserId=db.ActorUserId,Action="ReconcileExecution",ResourceType="Deployment",ResourceId=id.ToString()});
        await db.SaveChangesAsync(ct);
        return Ok(new {deployment.Status,reconciledAtUtc=Utc(deployment.ReconciledAtUtc),message="Review recorded. This request will not retry or promote its pipeline; create a new reviewed request from reconciled database history."});
    }

    private static DateTime? Utc(DateTime? value)=>value.HasValue?DateTime.SpecifyKind(value.Value,DateTimeKind.Utc):null;
}
