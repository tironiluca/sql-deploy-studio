using System.Text.Json;
using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;

namespace SqlDeploy.Api.Controllers;

[ApiController,Route("api/templates")]
public sealed class TemplatesController(AppDbContext db,MigrationParser parser,IWebHostEnvironment environment,DeploymentPlanner planner,DeploymentService deployments,CryptoService crypto,INotificationService? notifications=null) : ControllerBase
{
    private bool IsProject=>db.ActiveWorkspace?.StartsWith("project:")==true;
    [HttpGet]
    public async Task<IActionResult> List() {
        if((db.Permissions&(WorkspacePermission.Query|WorkspacePermission.Deploy|WorkspacePermission.Approve))==0)return Forbid();
        return Ok((await db.RolloutTemplates.AsNoTracking().OrderBy(t=>t.Name).Take(200).ToArrayAsync()).Select(t=>new{t.Id,t.Name,t.Revision,t.UpdatedAtUtc,definition=RolloutTemplates.Read(t)}));
    }

    [HttpPost]
    public Task<IActionResult> Create(SaveRolloutTemplate request)=>Save(null,request);
    [HttpPut("{id:guid}")]
    public Task<IActionResult> Update(Guid id,SaveRolloutTemplate request)=>Save(id,request);
    private async Task<IActionResult> Save(Guid? id,SaveRolloutTemplate request)
    {
        if(!IsProject)return Forbid();
        try{RolloutTemplates.Validate(request);}catch(InvalidOperationException ex){return BadRequest(new{message=ex.Message});}
        var ids=request.Definition.Stages.SelectMany(s=>s.TargetIds).Distinct().ToArray();
        var targets=await db.Targets.Where(t=>ids.Contains(t.Id)).ToArrayAsync();if(targets.Length!=ids.Length)return NotFound();
        foreach(var target in targets)await db.RequireEnvironmentAsync(target,WorkspacePermission.Deploy);
        RolloutTemplate template;
        if(id.HasValue){var existing=await db.RolloutTemplates.SingleOrDefaultAsync(t=>t.Id==id);if(existing is null)return NotFound();template=existing;if(template.Revision!=request.Revision)return Conflict(new{message="The template changed. Refresh it."});}
        else{template=new();db.RolloutTemplates.Add(template);}
        template.Name=request.Name.Trim();template.DefinitionJson=JsonSerializer.Serialize(request.Definition);template.Revision=RolloutTemplates.Hash(template);template.UpdatedByUserId=db.ActorUserId;template.UpdatedAtUtc=DateTime.UtcNow;
        await db.SaveChangesAsync();return Ok(new{template.Id,template.Name,template.Revision});
    }
    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id,[FromQuery]string revision) {
        var template=await db.RolloutTemplates.SingleOrDefaultAsync(t=>t.Id==id);if(template is null)return NotFound();if(template.Revision!=revision)return Conflict();db.Remove(template);await db.SaveChangesAsync();return NoContent();
    }
    [HttpPost("{id:guid}/runs")]
    public async Task<IActionResult> Start(Guid id,StartRolloutTemplate request)
    {
        if(!IsProject)return Forbid();
        var template=await db.RolloutTemplates.AsNoTracking().SingleOrDefaultAsync(t=>t.Id==id);if(template is null)return NotFound();
        var submission=await ApiIdempotency.BeginAsync(db,HttpContext,"template:"+id,request);
        var pipeline=new PipelinesController(db,deployments,notifications,parser,environment,planner){ControllerContext=ControllerContext};
        if(submission.ReplayId is {} previous)return await pipeline.SubmissionResult(previous);
        if(template.Revision!=request.Revision)return Conflict(new{message="The template changed. Review it before starting."});
        try{
            var definition=RolloutTemplates.Read(template);
            var release=request.ReleaseId.HasValue?await ReleaseService.GetAsync(db,request.ReleaseId.Value):await ReleaseService.FreezeAsync(db,parser,db.MigrationPath(environment.ContentRootPath),definition.Release);
            var document=ReleaseService.Read(release);
            if(!RolloutTemplates.Matches(definition,document))return Conflict(new{message="The pinned release definitions differ from this template."});
            TypedSqlParameters.Bind(document.Parameters,request.Parameters);
            return await pipeline.CreateCore(new(template.Name,definition.Mode,definition.Release.Versions,definition.ToVersion,definition.Stages.Select(s=>new CreatePipelineStageDto(s.Name,s.TargetIds,Parameters:request.Parameters)).ToArray(),request.ProfileSelections,release.Id,definition.Rollout),submission,release);
        }catch(InvalidOperationException ex){return BadRequest(new{message=ex.Message});}
    }
    [HttpPost("migration")]
    public IActionResult Migration(MigrationTemplateRequest request) {
        try{return Ok(MigrationTemplates.Build(request));}catch(InvalidOperationException ex){return BadRequest(new{message=ex.Message});}
    }
    [HttpGet("backfills/{targetId:guid}")]
    public async Task<IActionResult> Backfills(Guid targetId,CancellationToken ct) {
        if(!db.Permissions.HasFlag(WorkspacePermission.Query))return Forbid();
        var target=await db.Targets.SingleOrDefaultAsync(t=>t.Id==targetId,ct);if(target is null)return NotFound();
        var connectionString=await db.EngineConnectionAsync(target,crypto,ct:ct);
        if (target.Engine != DatabaseEngines.SqlServer)
        {
            try { return Ok(await NativeMigrationTemplates.CheckpointsAsync(target.Engine, connectionString, ct)); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { return BadRequest(new { message = "Could not read backfill checkpoints. Check the connection, database and permissions." }); }
        }
        await using var connection=new SqlConnection(connectionString);await connection.OpenAsync(ct);
        if(await connection.ExecuteScalarAsync<int>(new CommandDefinition("SELECT CASE WHEN OBJECT_ID(N'dbo.__sql_deploy_backfills',N'U') IS NULL THEN 0 ELSE 1 END",commandTimeout:30,cancellationToken:ct))==0)return Ok(Array.Empty<object>());
        return Ok(await connection.QueryAsync(new CommandDefinition("SELECT TOP(200) id,CONVERT(varchar(64),definition_hash,2) AS definitionHash,upper_key AS upperKey,last_key AS lastKey,rows_changed AS rowsChanged,status,updated_at AS updatedAtUtc FROM dbo.__sql_deploy_backfills ORDER BY updated_at DESC",commandTimeout:30,cancellationToken:ct)));
    }
}
