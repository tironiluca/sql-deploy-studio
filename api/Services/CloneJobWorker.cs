using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;

namespace SqlDeploy.Api.Services;

public sealed class CloneJobWorker(IDbContextFactory<AppDbContext> factory,CryptoService crypto,DatabaseCloneService clone,ILogger<CloneJobWorker> logger) : BackgroundService
{
    internal static async Task<CloneJob?> ClaimAsync(AppDbContext db,DateTime now,CancellationToken ct=default) {
        await db.CloneJobs.Where(j=>j.Status=="Running" && j.LeaseExpiresAtUtc<now).ExecuteUpdateAsync(s=>s.SetProperty(j=>j.Status,"Quarantined").SetProperty(j=>j.Phase,"Worker interrupted; inspect database before cleanup").SetProperty(j=>j.ClaimNonce,(string?)null),ct);
        await db.CloneJobs.Where(j=>j.Status=="Cleaning" && j.LeaseExpiresAtUtc<now).ExecuteUpdateAsync(s=>s.SetProperty(j=>j.Status,"CleanupBlocked").SetProperty(j=>j.Phase,"Cleanup interrupted; inspect database and retry").SetProperty(j=>j.ClaimNonce,(string?)null),ct);
        await db.CloneJobs.Where(j=>(j.Status=="Ready" || j.Status=="Queued" || j.Status=="Quarantined") && j.ExpiresAtUtc<=now).ExecuteUpdateAsync(s=>s.SetProperty(j=>j.Status,"CleanupQueued").SetProperty(j=>j.CleanupRequestedAtUtc,now),ct);
        var candidate=await db.CloneJobs.AsNoTracking().Where(j=>j.Status=="Queued" || j.Status=="CleanupQueued").OrderBy(j=>j.CreatedAtUtc).FirstOrDefaultAsync(ct);if(candidate is null)return null;
        var nonce=Guid.NewGuid().ToString("N");var state=candidate.Status=="CleanupQueued"?"Cleaning":"Running";
        if(await db.CloneJobs.Where(j=>j.Id==candidate.Id && j.Status==candidate.Status).ExecuteUpdateAsync(s=>s.SetProperty(j=>j.Status,state).SetProperty(j=>j.ClaimNonce,nonce).SetProperty(j=>j.LeaseExpiresAtUtc,now.AddMinutes(2)),ct)!=1)return null;
        candidate.Status=state;candidate.ClaimNonce=nonce;return candidate;
    }
    protected override async Task ExecuteAsync(CancellationToken stoppingToken) {
        while(!stoppingToken.IsCancellationRequested){
            try{await using var db=await factory.CreateDbContextAsync(stoppingToken);var job=await ClaimAsync(db,DateTime.UtcNow,stoppingToken);if(job is not null)await ExecuteJobAsync(job,stoppingToken);}
            catch(OperationCanceledException) when(stoppingToken.IsCancellationRequested){break;}
            catch(Exception){logger.LogError("Sandbox worker could not process its queue. No payloads were logged.");}
            try{await Task.Delay(TimeSpan.FromSeconds(2),stoppingToken);}catch(OperationCanceledException){break;}
        }
    }
    private async Task<(string Source,string Destination,string Engine)> ConnectionsAsync(CloneJob job,bool cleanup,CancellationToken ct) {
        await using var db=await factory.CreateDbContextAsync(ct);await ExecutionAccess.ApplyAsync(db,job.WorkspaceId,cleanup?job.CleanupActorUserId ?? job.ActorUserId:job.ActorUserId,WorkspacePermission.Query|WorkspacePermission.Deploy|WorkspacePermission.ManageConnections);
        var bindings=cleanup?job.CleanupBindingJson ?? job.ProfileBindingsJson:job.ProfileBindingsJson;
        var destination=(await ExecutionAccess.TargetsAsync(db,[job.DestinationTargetId],bindings,true,crypto,job.Id,allowNative:true)).Single();await db.RequireEnvironmentAsync(destination,WorkspacePermission.ManageConnections,ct);
        var destinationConnection=crypto.Decrypt(destination.EncryptedConnectionString);var identity=await SandboxAccess.IdentityAsync(destinationConnection,ct,destination.Engine);
        if(SandboxAccess.Key(identity.Server,identity.Database)!=job.ActiveDestinationKey)throw new UnauthorizedAccessException("Sandbox database identity changed.");
        if(cleanup)return("",destinationConnection,destination.Engine);
        if(job.ExpiresAtUtc<=DateTime.UtcNow)throw new OperationCanceledException("Sandbox expired before clone completion.");
        var source=(await ExecutionAccess.TargetsAsync(db,[job.SourceTargetId],bindings,false,crypto,allowNative:true)).Single();
        if (source.Engine != destination.Engine) throw new InvalidOperationException("The selected database engines differ.");
        return(crypto.Decrypt(source.EncryptedConnectionString),destinationConnection,destination.Engine);
    }
    internal async Task ExecuteJobAsync(CloneJob job,CancellationToken stoppingToken) {
        var cleanup=job.Status=="Cleaning";
        using var cancellation=CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);cancellation.CancelAfter(TimeSpan.FromHours(2));
        using var heartbeatCancellation=new CancellationTokenSource();var heartbeat=HeartbeatAsync(job,cleanup,cancellation,heartbeatCancellation.Token);
        try{
            var connections=await ConnectionsAsync(job,cleanup,cancellation.Token);
            if(cleanup){
                if(connections.Engine == DatabaseEngines.SqlServer) await CleanupAsync(job,connections.Destination,cancellation.Token);
                else await NativeClone.CleanupAsync(connections.Engine, connections.Destination, job, cancellation.Token);
                await FinishAsync(job,"Cleaned",connections.Engine == DatabaseEngines.SqlServer ? "Disposable database removed" : "Cloned tables removed",true);
            }
            else {
                var json=crypto.Decrypt(job.EncryptedRequest);if(ReleaseService.Hash(json)!=job.RequestSha256)throw new InvalidOperationException("Clone request hash changed.");var spec=JsonSerializer.Deserialize<CloneJobSpec>(json) ?? throw new InvalidOperationException("Invalid clone request.");CloneCopyRules.Validate(spec.Request);
                var options=new CloneCopyOptions(job.Id,spec,async(phase,tables,rows)=>{
                    await ConnectionsAsync(job,false,cancellation.Token);await using var progress=await factory.CreateDbContextAsync(cancellation.Token);
                    if(await progress.CloneJobs.Where(j=>j.Id==job.Id && j.ClaimNonce==job.ClaimNonce && j.Status=="Running" && j.CancellationRequestedAtUtc==null).ExecuteUpdateAsync(s=>s.SetProperty(j=>j.Phase,phase).SetProperty(j=>j.TablesCopied,tables).SetProperty(j=>j.RowsCopied,rows),cancellation.Token)!=1)throw new OperationCanceledException("Sandbox claim or cancellation changed.");
                });
                var result = connections.Engine == DatabaseEngines.SqlServer
                    ? await clone.CloneAsync(connections.Source,connections.Destination,spec.Request.DataTables.Select(t=>(t.Schema,t.Name)).ToArray(),cancellation.Token,options)
                    : await NativeClone.CopyAsync(connections.Engine,connections.Source,connections.Destination,job.ActiveDestinationKey!,options,cancellation.Token);
                await ConnectionsAsync(job,false,cancellation.Token);cancellation.Token.ThrowIfCancellationRequested();
                await FinishAsync(job,"Ready","Masking and constraints passed",false,result.TableCount,result.RowCount);
            }
        }catch(Exception){await FinishAsync(job,cleanup?"CleanupBlocked":"Quarantined",cleanup?"Cleanup blocked; verify ownership, credentials and database state before retrying":"Copy stopped; database remains quarantined. Inspect and clean up before reuse.",false);}
        finally{heartbeatCancellation.Cancel();try{await heartbeat;}catch(OperationCanceledException){}}
    }
    private async Task HeartbeatAsync(CloneJob job,bool cleanup,CancellationTokenSource cancellation,CancellationToken ct) {
        try{while(!ct.IsCancellationRequested){await Task.Delay(TimeSpan.FromSeconds(5),ct);await using var db=await factory.CreateDbContextAsync(ct);
            if(await db.CloneJobs.Where(j=>j.Id==job.Id && j.ClaimNonce==job.ClaimNonce && (cleanup || j.CancellationRequestedAtUtc==null)).ExecuteUpdateAsync(s=>s.SetProperty(j=>j.LeaseExpiresAtUtc,DateTime.UtcNow.AddMinutes(2)),ct)!=1){cancellation.Cancel();return;}
            await ConnectionsAsync(job,cleanup,ct);
        }}catch(OperationCanceledException) when(ct.IsCancellationRequested){}catch(Exception){cancellation.Cancel();}
    }
    private async Task FinishAsync(CloneJob job,string status,string phase,bool release,int? tables=null,long? rows=null) {
        await using var db=await factory.CreateDbContextAsync();var current=await db.CloneJobs.SingleOrDefaultAsync(j=>j.Id==job.Id && j.ClaimNonce==job.ClaimNonce);if(current is null)return;
        if(status=="Ready" && current.CancellationRequestedAtUtc.HasValue){status="Quarantined";phase="Copy completed around cancellation; inspect and clean up before reuse.";}
        current.Status=status;current.Phase=phase;current.FinishedAtUtc=DateTime.UtcNow;current.ClaimNonce=null;current.LeaseExpiresAtUtc=null;if(release)current.ActiveDestinationKey=null;if(tables.HasValue)current.TablesCopied=tables.Value;if(rows.HasValue)current.RowsCopied=rows.Value;
        db.AuditEvents.Add(new AuditEvent{WorkspaceId=job.WorkspaceId,ActorUserId=job.ActorUserId,Action="CloneJob:"+status,ResourceType="CloneJob",ResourceId=job.Id.ToString()});await db.SaveChangesAsync();
    }
    private static async Task CleanupAsync(CloneJob job,string connectionString,CancellationToken ct) {
        await using var connection=new Microsoft.Data.SqlClient.SqlConnection(connectionString);await connection.OpenAsync(ct);
        if (await DatabaseCloneService.IsEmptyDestinationAsync(connection, ct)) return;
        await connection.CloseAsync();await SandboxAccess.CleanupAsync(connectionString,job.Id,new(job.ServerName,job.DatabaseName),ct);
    }
}
