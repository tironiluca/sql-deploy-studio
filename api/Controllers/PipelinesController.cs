using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;

namespace SqlDeploy.Api.Controllers {
  [ApiController]
  [Route("api/[controller]")]
  public class PipelinesController : ControllerBase {
    private readonly AppDbContext _db;
    private readonly DeploymentService _svc;
    private readonly INotificationService? _notifications;
    public PipelinesController(AppDbContext db, DeploymentService svc, INotificationService? notifications = null, MigrationParser? parser = null, IWebHostEnvironment? environment = null, DeploymentPlanner? planner = null) { _planner=planner; _parser = parser; _environment = environment; _db = db; _svc = svc; _notifications = notifications; }

    private readonly MigrationParser? _parser;
    private readonly DeploymentPlanner? _planner;
    private readonly IWebHostEnvironment? _environment;
    private string CurrentUser => User?.Identity?.Name ?? "api";

    [HttpPost("progressive")]
    public Task<IActionResult> Progressive(ProgressivePipelineRequest request) {
      try {
        var settings=request.Settings ?? new RolloutSettings();var cohorts=ProgressiveRollouts.Cohorts(request.TargetIds,request.CanaryTargetIds,settings);
        return Create(new(request.Label,DeployMode.Apply,null,null,cohorts.Select((ids,index)=>new CreatePipelineStageDto(index==0?"Canary":$"Batch {index}",ids,Parameters:request.Parameters)).ToArray(),request.ProfileSelections,request.ReleaseId,settings));
      }catch(InvalidOperationException ex){return Task.FromResult<IActionResult>(BadRequest(new {message=ex.Message}));}
    }

    [HttpPost]
    public async Task<IActionResult> Create(CreatePipelineRequest req) {
      var submission=await ApiIdempotency.BeginAsync(_db,HttpContext,"pipelines",req);
      if(submission.ReplayId is {} existing)return await SubmissionResult(existing);
      return await CreateCore(req,submission);
    }

    internal async Task<IActionResult> SubmissionResult(Guid id)=>Ok(new{pipelineId=id,stageDeploymentIds=await _db.Deployments.Where(d=>d.PipelineId==id).OrderBy(d=>d.StageIndex).Select(d=>d.Id).ToArrayAsync()});

    internal async Task<IActionResult> CreateCore(CreatePipelineRequest req,ApiIdempotency? submission=null,ReleaseBundle? preparedRelease=null) {
      if (req.Stages is not {Length:>0 and <=100}) return BadRequest("Select 1–100 stages.");
      if (req.Stages.Any(s => s is null || s.TargetIds == null || s.TargetIds.Length == 0)) return BadRequest("Every stage needs at least one target.");
      if (_db.ActiveWorkspace?.StartsWith("user:") == true && DeploymentStatuses.RequiresApproval(req.Mode))
        return BadRequest(new { message = "Use a shared project workspace for changes that need independent approval." });
      ProfileBinding[] bindings = [];
      if (_db.ActiveWorkspace is not null) {
        try { bindings = await _db.BindProfilesAsync(req.Stages.SelectMany(s => s.TargetIds).Distinct().ToArray(), req.Mode != DeployMode.DryRunCompile, req.ProfileSelections, allowNative:true); }
        catch (UnauthorizedAccessException) { return NotFound(new { message = "One or more connections are unavailable." }); }
        catch (InvalidOperationException ex) { return BadRequest(new { message = ex.Message }); }
      }

      var allIds = req.Stages.SelectMany(stage => stage.TargetIds).Distinct().ToArray();
      var allTargets = await _db.Targets.Where(t => allIds.Contains(t.Id)).ToListAsync();
      if (allTargets.Count != allIds.Length) return NotFound(new { message = "One or more connections are unavailable." });
      try {
        var engine = DeploymentPlanner.TargetEngine(allTargets);
        if (engine != DatabaseEngines.SqlServer && _planner is null)
          return BadRequest(new { message = "Native pipelines require reviewed plans." });
        if (engine == DatabaseEngines.MySql && req.Mode == DeployMode.DryRunTransaction)
          return BadRequest(new { message = "MySQL does not support transaction simulation. Use compile checks or a disposable database." });
      } catch(InvalidOperationException ex) { return BadRequest(new { message = ex.Message }); }

      var requestedBy = CurrentUser;
      var pipeline = new DeploymentPipeline { Label = req.Label, RequestedBy = requestedBy };
      _db.DeploymentPipelines.Add(pipeline);

      var versions = req.Versions ?? Array.Empty<string>();
      ReleaseBundle? release = null;
      if (_db.ActiveWorkspace is not null || req.ReleaseId.HasValue) {
        try {
          release = preparedRelease ?? (req.ReleaseId.HasValue ? await ReleaseService.GetAsync(_db, req.ReleaseId.Value)
            : await ReleaseService.FreezeAsync(_db, _parser ?? new MigrationParser(), _db.MigrationPath((_environment ?? throw new InvalidOperationException("The migration environment is unavailable.")).ContentRootPath),
                new FreezeReleaseRequest(req.Label ?? $"Pipeline {pipeline.Id}", req.Mode == DeployMode.Rollback ? null : req.Versions)));
          var document = ReleaseService.Read(release);
          if (document.Parameters.Length > 0 && _planner is null) return BadRequest(new { message = "Plan parameter bindings before executing this release." });
          versions = document.SelectedVersions ?? document.Migrations.Select(m => m.Migration.Version).ToArray();
        } catch (InvalidOperationException ex) { return BadRequest(new { message = ex.Message }); }
      }
      if(_planner is not null && req.Stages.SelectMany(stage=>stage.TargetIds).Distinct().Count()!=req.Stages.Sum(stage=>stage.TargetIds.Length))
        return BadRequest(new {message="A reviewed pipeline must use each connection in one stage. Use a separate reviewed pipeline for subsequent changes."});
      if(req.Rollout is {} settings) {
        if(_planner is null || release is null || req.Stages.Any(s=>s.PlanId.HasValue))return BadRequest(new {message="Progressive stages require newly frozen plans for one immutable release."});
        try {ProgressiveRollouts.Validate(new(pipeline.Id,0,req.Stages.Select(s=>s.TargetIds).ToArray(),settings),req.Stages[0].TargetIds,req.Mode,ReleaseService.Read(release).Assertions);}
        catch(InvalidOperationException ex){return BadRequest(new {message=ex.Message});}
      }
      var needsApproval = DeploymentStatuses.RequiresApproval(req.Mode);
      var stageDeployments = new List<Deployment>();
      for (var i = 0; i < req.Stages.Length; i++) {
        var stage = req.Stages[i];
        var isFirst = i == 0;
        var deployment = new Deployment {
          ActorUserId = _db.ActorUserId, ProfileBindingsJson = System.Text.Json.JsonSerializer.Serialize(bindings.Where(b => stage.TargetIds.Contains(b.TargetId))),
          ReleaseId = release?.Id, ReleaseSha256 = release?.Sha256,
          Mode = req.Mode, TargetIds = stage.TargetIds, Versions = versions, ToVersion = req.ToVersion,
          RequestedBy = requestedBy, PipelineId = pipeline.Id, StageIndex = i, StageName = stage.Name,
          Status = isFirst ? (needsApproval ? DeploymentStatuses.PendingApproval : DeploymentStatuses.Queued) : DeploymentStatuses.Blocked
        };
        if(release is not null && _planner is not null) {
          try {
            var plan=stage.PlanId.HasValue ? await DeploymentPlanner.GetAsync(_db,stage.PlanId.Value)
              : await _planner.FreezeAsync(_db,release,new CreatePlanRequest(release.Id,req.Mode,stage.TargetIds,req.ToVersion,req.ProfileSelections,stage.Parameters,req.Rollout is null?null:new ReviewedRollout(pipeline.Id,i,req.Stages.Select(s=>s.TargetIds).ToArray(),req.Rollout)),bindings.Where(b=>stage.TargetIds.Contains(b.TargetId)).ToArray(),HttpContext?.RequestAborted ?? default);
            deployment.PlanId=plan.Id;deployment.PlanSha256=plan.Sha256;DeploymentPlanner.ValidateBinding(plan,deployment);
          }catch(InvalidOperationException ex){return BadRequest(new {message=ex.Message});}
        }
        stageDeployments.Add(deployment);
        _db.Deployments.Add(deployment);
      }
      var actual=submission is null?pipeline.Id:await submission.CommitAsync(pipeline.Id);
      if(submission is null)await _db.SaveChangesAsync();
      if(actual!=pipeline.Id)return await SubmissionResult(actual);

      var first = stageDeployments[0];
      if (first.Status == DeploymentStatuses.Queued)
        _svc.StartExecution(first.Id, first.Mode, first.Versions, first.ToVersion, first.RequestedBy, first.TargetIds);
      else if (first.Status == DeploymentStatuses.PendingApproval && _notifications is not null && _db.ActiveWorkspace is null or "legacy")
        _notifications.Notify(DeploymentService.ApprovalNotification(first, _notifications));

      return Ok(new { pipelineId = pipeline.Id, stageDeploymentIds = stageDeployments.Select(d => d.Id) });
    }

    [HttpGet]
    public async Task<IActionResult> List() {
      var pipelines = await _db.DeploymentPipelines.OrderByDescending(p => p.CreatedAt).Take(200).ToListAsync();
      var pipelineIds = pipelines.Select(p => p.Id).ToArray();
      var stages = await _db.Deployments.Where(d => d.PipelineId != null && pipelineIds.Contains(d.PipelineId!.Value)).ToListAsync();
      var byPipeline = stages.GroupBy(d => d.PipelineId!.Value).ToDictionary(g => g.Key, g => g.OrderBy(d => d.StageIndex).ToList());

      return Ok(pipelines.Select(p => {
        var stageList = byPipeline.GetValueOrDefault(p.Id, new List<Deployment>());
        var mode = stageList.FirstOrDefault()?.Mode ?? default;
        var overallStatus = OverallStatus(stageList);
        return new PipelineSummaryView(p.Id, p.Label, mode, p.CreatedAt, p.RequestedBy, stageList.Count, overallStatus);
      }));
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id) {
      var p = await _db.DeploymentPipelines.FindAsync(id);
      if (p == null) return NotFound();
      var stages = await _db.Deployments.Where(d => d.PipelineId == id).OrderBy(d => d.StageIndex).ToListAsync();
      var mode = stages.FirstOrDefault()?.Mode ?? default;
      return Ok(new PipelineDetailView(p.Id, p.Label, mode, p.CreatedAt, p.RequestedBy,
        stages.Select(d => new PipelineStageView(d.StageIndex ?? 0, d.StageName ?? "", d.Id, d.Status, d.TargetIds.Length,d.ObservationUntilUtc is {} until?DateTime.SpecifyKind(until,DateTimeKind.Utc):null)).ToArray()));
    }

    [HttpPost("{id:guid}/stages/{deploymentId:guid}/release")]
    public async Task<IActionResult> ReleaseStage(Guid id,Guid deploymentId) {
      await using var transaction=await _db.Database.BeginTransactionAsync();
      var next=await _db.Deployments.SingleOrDefaultAsync(d=>d.Id==deploymentId && d.PipelineId==id);
      if(next is null)return NotFound();if(next.Status!=DeploymentStatuses.AwaitingRelease)return Conflict(new {message="This cohort is not awaiting manual release."});
      if(next.ObservationUntilUtc>DateTime.UtcNow)return Conflict(new {message="The reviewed observation interval has not finished."});
      var previous=await _db.Deployments.SingleOrDefaultAsync(d=>d.PipelineId==id && d.StageIndex==next.StageIndex-1);
      try {if(previous is null || await ProgressiveRollouts.ValidateLinkAsync(_db,previous,next) is null)throw new InvalidOperationException("The previous cohort has not passed its reviewed rollout.");}
      catch(InvalidOperationException ex){return Conflict(new {message=ex.Message});}
      next.Status=DeploymentStatuses.PendingApproval;
      next.PauseRequestedAtUtc=null;next.PauseRequestedBy=null;
      _db.AuditEvents.Add(new AuditEvent {ActorUserId=_db.ActorUserId,Action="ReleaseRolloutCohort",ResourceType="Deployment",ResourceId=next.Id.ToString()});
      await _db.SaveChangesAsync();await transaction.CommitAsync();return Ok(new {next.Id,next.Status});
    }

    // A quick, human-readable roll-up: the first stage that isn't a plain
    // success/cancellation tells you what the pipeline as a whole is doing.
    private static string OverallStatus(List<Deployment> stages) {
      if (stages.Count == 0) return DeploymentStatuses.Queued;
      if (stages.Any(s => s.Status == DeploymentStatuses.NeedsReconciliation)) return DeploymentStatuses.NeedsReconciliation;
      if (stages.Any(s => s.Status is DeploymentStatuses.Failed or DeploymentStatuses.RolledBack or DeploymentStatuses.Rejected or DeploymentStatuses.PartiallyApplied or DeploymentStatuses.RollbackFailed)) return DeploymentStatuses.Failed;
      if (stages.All(s => s.Status == DeploymentStatuses.Succeeded)) return DeploymentStatuses.Succeeded;
      var active = stages.FirstOrDefault(s => s.Status is not (DeploymentStatuses.Succeeded or DeploymentStatuses.Cancelled));
      return active?.Status ?? DeploymentStatuses.Succeeded;
    }
  }
}
