using System.Diagnostics;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;

namespace SqlDeploy.Api.Controllers;

[ApiController,Route("api/dashboard")]
public sealed class DashboardController(AppDbContext db,WorkspaceAccess access,IDbContextFactory<AppDbContext> factory,CryptoService crypto,IAuthorizationService authorization) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Get([FromQuery]bool allWorkspaces=false,CancellationToken ct=default) {
        var scopes=allWorkspaces?access.Workspaces:access.Workspaces.Where(w=>w.Id==access.WorkspaceId).ToArray();var result=new List<object>();
        var approver=(await authorization.AuthorizeAsync(User,"CanApprove")).Succeeded;
        foreach(var scope in scopes.OrderByDescending(w=>w.Id==access.WorkspaceId).Take(20)){
            await using var current=await factory.CreateDbContextAsync(ct);
            try{await ExecutionAccess.ApplyAsync(current,scope.Id,access.UserId,WorkspacePermission.View);result.Add(await WorkspaceDashboard.ReadAsync(current,scope.Name,approver,DateTime.UtcNow,ct));}
            catch(UnauthorizedAccessException){/* A membership changed after session discovery; omit that scope. */}
        }
        return Ok(new{workspaces=result,truncated=scopes.Length>20});
    }
    public sealed record ProbeRequest(Guid TargetId,Guid ProfileId);
    [HttpPost("probes")]
    public async Task<IActionResult> Probe(ProbeRequest request,CancellationToken ct) {
        if(!db.Permissions.HasFlag(WorkspacePermission.Query))return Forbid();
        var target=await db.Targets.SingleOrDefaultAsync(t=>t.Id==request.TargetId,ct);if(target is null)return NotFound();
        if(request.ProfileId==Guid.Empty)return BadRequest(new{message="Select an explicit authorized profile for this optional probe."});
        var profile=await db.ResolveProfileAsync(target,profileId:request.ProfileId);
        var status="Healthy";var stopwatch=Stopwatch.StartNew();
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);timeout.CancelAfter(TimeSpan.FromSeconds(15));
        try {
            var configured = await db.InteractiveConnectionAsync(target, crypto, "Read", profile.Id, timeout.Token);
            await using var connection = TargetConnections.Create(target.Engine, configured, 10);
            await connection.OpenAsync(timeout.Token);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT 1";
            command.CommandTimeout = 10;
            await command.ExecuteScalarAsync(timeout.Token);
        }catch(SqlException ex){status=WorkspaceDashboard.ProbeFailure(ex.Number);}
        catch(System.Data.Common.DbException){status="ProbeFailed";}
        catch(OperationCanceledException) when(!ct.IsCancellationRequested){status="TimedOut";}
        catch(SecretDecryptionException){status="CredentialUnavailable";}
        catch(ArgumentException){status="CredentialUnavailable";}
        catch(InvalidOperationException){status="ProbeFailed";}
        ct.ThrowIfCancellationRequested();
        var health=await db.ConnectionHealth.SingleOrDefaultAsync(h=>h.ProfileId==profile.Id,ct);
        if(health is null){health=new ConnectionHealth{ActorUserId=access.UserId,TargetId=target.Id,ProfileId=profile.Id};db.ConnectionHealth.Add(health);}
        var checkedAt=DateTime.UtcNow;var duration=stopwatch.ElapsedMilliseconds;
        void Update(ConnectionHealth row){row.ProfileRevision=profile.Revision;row.TargetRevision=target.Revision;row.Status=status;row.CheckedAtUtc=checkedAt;row.DurationMs=duration;}
        Update(health);
        try{await db.SaveChangesAsync(ct);}catch(DbUpdateException ex) when(ex.InnerException is Microsoft.Data.Sqlite.SqliteException{SqliteErrorCode:19}){db.ChangeTracker.Clear();health=await db.ConnectionHealth.SingleAsync(h=>h.ProfileId==profile.Id,ct);Update(health);await db.SaveChangesAsync(ct);}
        if(status=="Healthy")await db.ConnectionProfiles.Where(p=>p.Id==profile.Id && p.Revision==profile.Revision).ExecuteUpdateAsync(s=>s.SetProperty(p=>p.LastSuccessfulTestAtUtc,health.CheckedAtUtc),ct);
        return Ok(new{health.Status,health.CheckedAtUtc,health.DurationMs});
    }
}
