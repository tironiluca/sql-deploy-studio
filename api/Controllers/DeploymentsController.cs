using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;

namespace SqlDeploy.Api.Controllers {
  [ApiController]
  [Route("api/[controller]")]
  public class DeploymentsController : ControllerBase {
    private readonly AppDbContext _db;
    private readonly DeploymentService _svc;
    private readonly MigrationParser _migrationParser;
    private readonly string _migrationsPath;
    private readonly INotificationService? _notifications;
    private readonly IAuthorizationService? _authz;
    private readonly WorkspaceAccess? _access;
    private readonly DeploymentPlanner? _planner;
    private readonly TimeSpan _scheduleGrace;
    // The trailing services are optional only so tests can construct the
    // controller without them; DI always supplies them.
    public DeploymentsController(AppDbContext db, DeploymentService svc, MigrationParser migrationParser, IWebHostEnvironment env, INotificationService? notifications = null, IAuthorizationService? authz = null, IConfiguration? configuration = null, WorkspaceAccess? access = null, DeploymentPlanner? planner = null) { _planner=planner;
      _db = db; _svc = svc; _migrationParser = migrationParser; _notifications = notifications; _authz = authz; _access = access;
      _migrationsPath = db.MigrationPath(env.ContentRootPath);
      _scheduleGrace = DeploymentSchedulerWorker.GraceFrom(configuration);
    }

    // A scheduled start may be at most this far ahead, and at most this far in the past (clock skew).
    private static readonly TimeSpan MaxScheduleAhead = TimeSpan.FromDays(60);
    private static readonly TimeSpan ScheduleClockSkew = TimeSpan.FromMinutes(1);

    // Every endpoint requires an authenticated Windows identity (see the
    // FallbackPolicy in Program.cs), so User.Identity.Name is always
    // populated here; the fallback is just defensive.
    private string CurrentUser => User?.Identity?.Name ?? "api";

    // The app database hands back DateTimes of unspecified kind, which serialize without a
    // zone, and a browser reads such a value as *local* time. The instants below are UTC,
    // so say so: "2026-10-15T20:00:00Z" displays correctly wherever the viewer is.
    private static DateTime? Utc(DateTime? value) => value is { } v ? DateTime.SpecifyKind(v, DateTimeKind.Utc) : null;

    [HttpGet]
    public async Task<IActionResult> List() {
      var items = await _db.Deployments.OrderByDescending(d => d.CreatedAt).Take(200).ToListAsync();
      return Ok(items.Select(d => new DeploymentSummaryView(d.Id, d.Mode, d.Status, d.RequestedBy, d.CreatedAt, d.TargetIds.Length, d.ToVersion, d.ApprovedBy, Utc(d.ScheduledForUtc))));
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Get(Guid id) {
      var d = await _db.Deployments.FindAsync(id);
      if (d == null) return NotFound();
      var statuses = await _db.DeploymentTargetStatuses.Where(s => s.DeploymentId == id).OrderBy(s => s.TargetName).ToListAsync();
      var canReadOutput = _db.ActiveWorkspace is null || _db.Permissions.HasFlag(WorkspacePermission.Query);
      var scopeTargets=d.TargetIds.Concat(statuses.Select(s=>s.TargetId)).Distinct().ToArray();
      var visible=await EnvironmentVisibility.TargetsAsync(_db,scopeTargets,WorkspacePermission.Query,await EnvironmentVisibility.DeploymentPlanAsync(_db,d));
      // A deployment-wide message can describe any target; require visibility
      // of the full reviewed scope before returning those unassigned entries.
      var allVisible=visible.Count==scopeTargets.Length && (scopeTargets.Length>0 || await EnvironmentVisibility.EnvironmentAsync(_db,null,WorkspacePermission.Query));
      const int logLimit=5000;
      var logs = canReadOutput ? await _db.DeploymentLogs.Where(l => l.DeploymentId == id && (visible.Contains(l.TargetId) || l.TargetId==Guid.Empty && allVisible)).OrderByDescending(l => l.Timestamp).ThenByDescending(l=>l.Id).Take(logLimit+1).ToListAsync() : new List<DeploymentLog>();
      var logsTruncated=logs.Count>logLimit;
      logs=logs.Take(logLimit).Reverse().ToList();
      var targetNames = statuses.ToDictionary(s => s.TargetId, s => s.TargetName);
      return Ok(new DeploymentDetailView(
        d.Id, d.Mode, d.Status, d.RequestedBy, d.CreatedAt, d.ToVersion, d.Versions,
        d.ApprovedBy, d.ApprovedAt, d.RejectedBy, d.RejectedAt, d.RejectionReason,
        statuses.Select(s => new DeploymentTargetStatusView(s.TargetId, s.TargetName, s.Status, s.StartedAt, s.FinishedAt, canReadOutput && visible.Contains(s.TargetId) ? s.Message : null,
          s.ConnectionContextJson is null ? null : System.Text.Json.JsonSerializer.Deserialize<ConnectionContext>(s.ConnectionContextJson))).ToArray(),
        logs.Select(l => new DeploymentLogView(
          l.TargetId,
          targetNames.TryGetValue(l.TargetId, out var targetName) ? targetName : "Unknown server",
          l.Level, l.Message, l.Timestamp)).ToArray(),
        Utc(d.ScheduledForUtc), d.CancelledBy, Utc(d.CancelledAt), d.CancelReason,
        Utc(d.CancellationRequestedAtUtc), d.CancellationRequestedBy, Utc(d.PauseRequestedAtUtc), d.PauseRequestedBy, logsTruncated,
        d.Status is DeploymentStatuses.Queued or DeploymentStatuses.Running or DeploymentStatuses.Observing or DeploymentStatuses.AwaitingRelease && await CanControlAsync(d),Utc(d.ObservationUntilUtc)
      ));
    }

    [HttpGet("{id:guid}/scripts")]
    public async Task<IActionResult> Scripts(Guid id) {
      var deployment=await _db.Deployments.AsNoTracking().SingleOrDefaultAsync(d=>d.Id==id);if(deployment is null)return NotFound();
      var scripts = await _db.DeploymentScripts.AsNoTracking()
        .Where(s => s.DeploymentId == id).OrderBy(s => s.CapturedAt).ToListAsync();
      var visible=await EnvironmentVisibility.TargetsAsync(_db,scripts.Select(s=>s.TargetId),WorkspacePermission.Query|WorkspacePermission.Deploy|WorkspacePermission.Approve,await EnvironmentVisibility.DeploymentPlanAsync(_db,deployment));
      return Ok(scripts.Where(s=>visible.Contains(s.TargetId)).Select(s => new DeploymentScriptView(
        s.Id, s.TargetId, s.TargetName, s.Version, s.FileName, s.Direction, s.Sql, s.CapturedAt)).ToArray());
    }

    [HttpGet("{id:guid}/release")]
    public async Task<IActionResult> Release(Guid id) {
      var deployment = await _db.Deployments.AsNoTracking().SingleOrDefaultAsync(d => d.Id == id);
      if (deployment is null || deployment.ReleaseId is null) return NotFound();
      if ((_db.Permissions & (WorkspacePermission.Query | WorkspacePermission.Deploy | WorkspacePermission.Approve)) == 0) return Forbid();
      var release = await ReleaseService.GetAsync(_db, deployment.ReleaseId.Value);
      return Ok(new { release.Id, release.Name, release.Sha256, release.ContentJson, document = ReleaseService.Read(release, deployment.ReleaseSha256) });
    }

    [HttpGet("{id:guid}/plan")]
    public async Task<IActionResult> Plan(Guid id) {
      var deployment=await _db.Deployments.AsNoTracking().SingleOrDefaultAsync(d=>d.Id==id);
      if(deployment?.PlanId is not {} planId)return NotFound();
      if((_db.Permissions & (WorkspacePermission.Query|WorkspacePermission.Deploy|WorkspacePermission.Approve))==0)return Forbid();
      var plan=await DeploymentPlanner.GetAsync(_db,planId);
      if((await EnvironmentVisibility.TargetsAsync(_db,deployment.TargetIds,WorkspacePermission.Query|WorkspacePermission.Deploy|WorkspacePermission.Approve,DeploymentPlanner.Read(plan))).Count==0)return Forbid();
      return Ok(new {plan.Id,plan.ReleaseId,plan.Sha256,plan.ContentJson,document=DeploymentPlanner.ValidateBinding(plan,deployment)});
    }

    [HttpGet("{id:guid}/approvals")]
    public async Task<IActionResult> Approvals(Guid id) {
      var deployment=await _db.Deployments.AsNoTracking().SingleOrDefaultAsync(d=>d.Id==id);if(deployment is null)return NotFound();
      var rows=await _db.DeploymentApprovals.AsNoTracking().Where(a=>a.DeploymentId==id).OrderBy(a=>a.ApprovedAtUtc).ToListAsync();
      return Ok(rows.Select(a=>new {a.Id,a.UserName,a.PlanSha256,a.PolicyVersion,environments=System.Text.Json.JsonSerializer.Deserialize<string[]>(a.EnvironmentsJson),approvedAtUtc=Utc(a.ApprovedAtUtc),expiresAtUtc=Utc(a.ExpiresAtUtc)}));
    }

    [HttpGet("{id:guid}/validation")]
    public async Task<IActionResult> Validation(Guid id) {
      if(!await _db.Deployments.AnyAsync(d=>d.Id==id))return NotFound();
      if((_db.Permissions & (WorkspacePermission.Query|WorkspacePermission.Deploy|WorkspacePermission.Approve))==0)return Forbid();
      var rows=await _db.ValidationEvidence.AsNoTracking().Where(e=>e.DeploymentId==id).OrderBy(e=>e.CreatedAtUtc).ThenBy(e=>e.Id).Take(10000).ToListAsync();
      var deployment=await _db.Deployments.AsNoTracking().SingleAsync(d=>d.Id==id);
      var visible=await EnvironmentVisibility.TargetsAsync(_db,rows.Select(e=>e.TargetId),WorkspacePermission.Query|WorkspacePermission.Deploy|WorkspacePermission.Approve,await EnvironmentVisibility.DeploymentPlanAsync(_db,deployment));
      rows=rows.Where(e=>visible.Contains(e.TargetId)).ToList();
      var names=await _db.DeploymentTargetStatuses.Where(t=>t.DeploymentId==id).ToDictionaryAsync(t=>t.TargetId,t=>t.TargetName);
      return Ok(rows.Select(e=>new {e.Id,e.DeploymentId,e.ReleaseId,e.PlanId,e.AttemptId,e.TargetId,targetName=names.GetValueOrDefault(e.TargetId),e.AssertionId,e.Phase,e.Status,e.Evidence,e.Truncated,e.DurationMilliseconds,createdAtUtc=Utc(e.CreatedAtUtc)}));
    }

    [HttpGet("{id:guid}/attempts")]
    public async Task<IActionResult> Attempts(Guid id) {
      if (!await _db.Deployments.AnyAsync(d => d.Id == id)) return NotFound();
      var attempts = await _db.DeploymentAttempts.AsNoTracking().Where(a => a.DeploymentId == id).OrderBy(a => a.StartedAtUtc).ToListAsync();
      return Ok(attempts.Select(a => new { a.Id, a.State, startedAtUtc = Utc(a.StartedAtUtc), heartbeatAtUtc = Utc(a.HeartbeatAtUtc),
        a.CorrelationId,a.QueueWaitMilliseconds,leaseExpiresAtUtc = Utc(a.LeaseExpiresAtUtc), finishedAtUtc = Utc(a.FinishedAtUtc) }).ToArray());
    }

    // The preview is intentionally generated from the persisted request, not
    // browser input. An approver therefore sees the same target IDs, mode and
    // migration files that approval will hand to the executor.
    [Authorize(Policy = "CanApprove")]
    [HttpGet("{id:guid}/preview")]
    public async Task<IActionResult> Preview(Guid id) {
      var d = await _db.Deployments.FindAsync(id);
      if (d == null) return NotFound();
      if (d.Status != DeploymentStatuses.PendingApproval)
        return Conflict(new { message = $"Deployment is '{d.Status}', not pending approval." });

      var targets = await _db.Targets.Where(t => d.TargetIds.Contains(t.Id))
        .OrderBy(t => t.Name).ToListAsync();
      var plan = d.PlanId is {} planId ? DeploymentPlanner.ValidateBinding(await DeploymentPlanner.GetAsync(_db,planId),d) : null;
      if(_db.ActiveWorkspace is not null && (await EnvironmentVisibility.TargetsAsync(_db,d.TargetIds,WorkspacePermission.Approve,plan)).Count==0 && d.TargetIds.Length>0)return Forbid();
      var migrations = d.ReleaseId.HasValue ? await ReleaseService.MigrationsAsync(_db, d) : _migrationParser.Load(_migrationsPath);
      if(plan is not null)migrations=DeploymentPlanner.RenderMigrations(migrations,targets,plan);
      var engine = targets.Count > 0 ? DeploymentPlanner.TargetEngine(targets) : DatabaseEngines.SqlServer;
      var frozenFindings = d.ReleaseId.HasValue ? ReleaseService.Read(await ReleaseService.GetAsync(_db, d.ReleaseId.Value), d.ReleaseSha256).Migrations.ToDictionary(m => m.Migration.Version) : null;
      var selectedVersions = d.Versions.Length == 0
        ? migrations
        : migrations.Where(m => d.Versions.Contains(m.Version));
      // Static checks run on exactly the script being previewed: the Down
      // script for a rollback, the Up script (plus its missing-Down notice)
      // otherwise. They are advisory and never block an approval.
      var previewMigrations = d.Mode == DeployMode.Rollback
        ? selectedVersions.Where(m => !string.IsNullOrWhiteSpace(d.ToVersion) && string.Compare(m.Version, d.ToVersion, StringComparison.Ordinal) > 0)
          .Reverse().Select(m => new DeploymentPreviewMigrationView(m.Version, "Down", m.DownSql, engine != DatabaseEngines.SqlServer ? MigrationLinter.AnalyzeNativeDirection(m,engine,"Down").ToArray() : frozenFindings?.GetValueOrDefault(m.Version)?.DownFindings ?? MigrationLinter.AnalyzeScript(m.DownSql).ToArray(), m.TransactionMode.ToString())).ToArray()
        : selectedVersions.Select(m => new DeploymentPreviewMigrationView(m.Version, "Up", m.UpSql,
            engine != DatabaseEngines.SqlServer ? MigrationLinter.AnalyzeNativeDirection(m,engine,"Up").ToArray() : frozenFindings?.GetValueOrDefault(m.Version)?.Findings ?? MigrationLinter.AnalyzeScript(m.UpSql).Concat(string.IsNullOrWhiteSpace(m.DownSql) ? MigrationLinter.Analyze(m).Where(f => f.Code == "NO_DOWN") : []).ToArray(), m.TransactionMode.ToString())).ToArray();

      return Ok(new DeploymentApprovalPreviewView(
        d.Id, d.Mode, d.RequestedBy, d.CreatedAt, d.ToVersion,
        targets.Select(t => new DeploymentPreviewTargetView(t.Id, t.Name, t.Tags,
          (System.Text.Json.JsonSerializer.Deserialize<ProfileBinding[]>(d.ProfileBindingsJson) ?? []).FirstOrDefault(b => b.TargetId == t.Id)?.Context)).ToArray(),
        previewMigrations, Utc(d.ScheduledForUtc), d.ReleaseId, d.ReleaseSha256, d.PlanId, d.PlanSha256, plan));
    }

    [HttpPost]
    public async Task<IActionResult> Create(DeploymentRequest req) {
      var submission=await ApiIdempotency.BeginAsync(_db,HttpContext,"deployments",req);
      if(submission.ReplayId is {} existingId) {
        var existing=await _db.Deployments.AsNoTracking().SingleOrDefaultAsync(d=>d.Id==existingId);if(existing is null)return NotFound();
        return Ok(new{deploymentId=existing.Id,status=existing.Status,existing.ReleaseId,existing.ReleaseSha256,existing.PlanId,existing.PlanSha256});
      }
      if(!Enum.IsDefined(req.Mode))return BadRequest(new {message="Choose a supported deployment mode."});
      var targetIds = req.TargetIds;
      if (targetIds is null || targetIds.Length == 0) return BadRequest(new { message = "Select at least one connection." });
      if (_db.ActiveWorkspace?.StartsWith("user:") == true && DeploymentStatuses.RequiresApproval(req.Mode))
        return BadRequest(new { message = "Use a shared project workspace for changes that need independent approval." });
      ProfileBinding[] bindings = [];
      if (_db.ActiveWorkspace is not null) {
        try { bindings = await _db.BindProfilesAsync(targetIds, req.Mode != DeployMode.DryRunCompile, req.ProfileSelections, allowNative:true); }
        catch (UnauthorizedAccessException) { return NotFound(new { message = "One or more connections are unavailable." }); }
        catch (InvalidOperationException ex) { return BadRequest(new { message = ex.Message }); }
      }
      var requestedBy = CurrentUser;
      var needsApproval = DeploymentStatuses.RequiresApproval(req.Mode);
      var scheduledFor = req.ScheduledForUtc is { } requested
        ? (requested.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(requested, DateTimeKind.Utc) : requested.ToUniversalTime())
        : (DateTime?)null;
      if (scheduledFor is { } when) {
        if (!needsApproval) return BadRequest(new { message = "Only Apply and Rollback can be scheduled; dry runs start immediately." });
        if (when < DateTime.UtcNow - ScheduleClockSkew) return BadRequest(new { message = "The scheduled start time is in the past." });
        if (when > DateTime.UtcNow + MaxScheduleAhead) return BadRequest(new { message = $"Schedule at most {(int)MaxScheduleAhead.TotalDays} days ahead." });
      }
      var deployment = new Deployment {
        ActorUserId = _db.ActorUserId, ProfileBindingsJson = System.Text.Json.JsonSerializer.Serialize(bindings),
        Mode = req.Mode, TargetIds = targetIds, Versions = req.Versions ?? Array.Empty<string>(),
        ToVersion = req.ToVersion, RequestedBy = requestedBy, ScheduledForUtc = scheduledFor,
        Status = needsApproval ? DeploymentStatuses.PendingApproval : DeploymentStatuses.Queued
      };
      if (_db.ActiveWorkspace is not null || req.ReleaseId.HasValue || req.PlanId.HasValue) {
        try {
          var savedPlan = req.PlanId.HasValue ? await DeploymentPlanner.GetAsync(_db,req.PlanId.Value) : null;
          var plannedReleaseId = savedPlan is null ? req.ReleaseId : DeploymentPlanner.Read(savedPlan).ReleaseId;
          if (req.ReleaseId.HasValue && plannedReleaseId!=req.ReleaseId)throw new InvalidOperationException("The release differs from the saved plan.");
          var release = plannedReleaseId.HasValue ? await ReleaseService.GetAsync(_db, plannedReleaseId.Value)
            : await ReleaseService.FreezeAsync(_db, _migrationParser, _migrationsPath,
                new FreezeReleaseRequest($"Deployment {deployment.Id}", req.Mode == DeployMode.Rollback ? null : req.Versions));
          var document = ReleaseService.Read(release);
          deployment.ReleaseId = release.Id; deployment.ReleaseSha256 = release.Sha256;
          deployment.Versions = document.SelectedVersions ?? document.Migrations.Select(m => m.Migration.Version).ToArray();
          if (req.Versions is {Length:>0} && !req.Versions.Distinct().Order().SequenceEqual(deployment.Versions.Order()))
            throw new InvalidOperationException("The selection differs from the release. Freeze a new revision.");
          var plan = savedPlan;
          if(plan is not null && req.Parameters is {Count:>0})throw new InvalidOperationException("A saved plan already freezes parameter values. Omit replacement parameters.");
          if(plan is null && _planner is not null)plan=await _planner.FreezeAsync(_db,release,
            new CreatePlanRequest(release.Id,req.Mode,targetIds,req.ToVersion,req.ProfileSelections,req.Parameters),bindings,HttpContext?.RequestAborted ?? default);
          if(plan is not null) {
            deployment.PlanId=plan.Id;deployment.PlanSha256=plan.Sha256;DeploymentPlanner.ValidateBinding(plan,deployment);
          } else if(document.Parameters.Length>0)throw new InvalidOperationException("Parameterized releases require a reviewed plan.");
        } catch (InvalidOperationException ex) { return BadRequest(new { message = ex.Message }); }
      }
      _db.Deployments.Add(deployment);var actualId=await submission.CommitAsync(deployment.Id);
      if(actualId!=deployment.Id) {
        var existing=await _db.Deployments.AsNoTracking().SingleAsync(d=>d.Id==actualId);
        return Ok(new{deploymentId=existing.Id,status=existing.Status,existing.ReleaseId,existing.ReleaseSha256,existing.PlanId,existing.PlanSha256});
      }
      if (needsApproval && _notifications is not null && _db.ActiveWorkspace is null or "legacy") _notifications.Notify(DeploymentService.ApprovalNotification(deployment, _notifications));

      // Apply/Rollback wait for POST .../approve; DryRun* have no side effects
      // (DryRunTransaction executes inside a transaction it always rolls back)
      // and start immediately.
      if (!needsApproval) _svc.StartExecution(deployment.Id, req.Mode, req.Versions ?? Array.Empty<string>(), req.ToVersion, requestedBy, targetIds);

      return Ok(new { deploymentId = deployment.Id, status = deployment.Status, deployment.ReleaseId, deployment.ReleaseSha256, deployment.PlanId, deployment.PlanSha256 });
    }

    // Overrides the FallbackPolicy (any RequiredGroup member) with the
    // narrower "CanApprove" policy - see Program.cs.
    [Authorize(Policy = "CanApprove")]
    [HttpPost("{id:guid}/approve")]
    public async Task<IActionResult> Approve(Guid id) {
      await using var approvalTransaction=await _db.Database.BeginTransactionAsync();
      var d = await _db.Deployments.FindAsync(id);
      if (d == null) return NotFound();
      if (d.Status != DeploymentStatuses.PendingApproval)
        return Conflict(new { message = $"Deployment is '{d.Status}', not pending approval." });

      if (_db.ActiveWorkspace is not null && d.ActorUserId is null)
        return Conflict(new { message = "This request predates connection ownership. Cancel it and create a new request with an authorized execution profile." });
      if (_db.ActiveWorkspace is not null && _access?.CanApproveOwnRequests != true
          && (d.ActorUserId == _db.ActorUserId || string.Equals(d.RequestedBy, CurrentUser, StringComparison.OrdinalIgnoreCase)))
        return StatusCode(403, new { message = "Only project administrators can approve their own deployment requests." });

      // A window that has long passed is not run late by approval any more than by the
      // scheduler: approving next morning a change meant for 22:00 would start it in
      // business hours. The requester has to ask again for a time that suits.
      if (d.ScheduledForUtc is { } due && due + _scheduleGrace < DateTime.UtcNow)
        return Conflict(new { message = $"Its scheduled start ({due:yyyy-MM-dd HH:mm} UTC) has passed by more than {(int)_scheduleGrace.TotalMinutes} minutes. Reject or cancel it and ask for a new request with a new time." });

      if(d.PlanId is {} planId) {
        PlanDocument plan;
        string[] eligible;
        try {
          plan=DeploymentPlanner.ValidateBinding(await DeploymentPlanner.GetAsync(_db,planId),d);
          await EnvironmentPolicies.ValidateCurrentAsync(_db,plan,DateTimeOffset.UtcNow,false);
          EnvironmentPolicies.CheckTime(plan.Policies ?? [],d.ScheduledForUtc is {} scheduledAt?new DateTimeOffset(DateTime.SpecifyKind(scheduledAt,DateTimeKind.Utc)):DateTimeOffset.UtcNow);
          eligible=EnvironmentPolicies.CheckApprover(plan.Policies ?? [],User,_db.ActorUserId,d.ActorUserId ?? Guid.Empty);
          var targets=await _db.Targets.AsNoTracking().Where(t=>d.TargetIds.Contains(t.Id)).ToArrayAsync();
          var allowed=new HashSet<string>();foreach(var target in targets)if(await _db.EnvironmentAllowedAsync(target,WorkspacePermission.Approve))allowed.Add(EnvironmentPolicies.EnvironmentKey(target.Environment));
          eligible=eligible.Where(allowed.Contains).ToArray();
          if(plan.Policies is {Length:>0} && eligible.Length==0)throw new UnauthorizedAccessException("Environment approval permission is not granted for this request.");
        }catch(UnauthorizedAccessException ex){return StatusCode(403,new {message=ex.Message});}
        catch(InvalidOperationException ex){return Conflict(new {message=ex.Message});}
        if(plan.Policies is {Length:>0} policies && _db.ActorUserId is {} approver) {
          if(await _db.DeploymentApprovals.AnyAsync(a=>a.DeploymentId==id && a.UserId==approver))return Conflict(new {message="Your approval is already recorded. Expired approvals require a new request."});
          var now=DateTime.UtcNow;
          var expiry=now.AddMinutes(policies.Min(p=>p.Rules.ApprovalExpiryMinutes));
          if(d.ScheduledForUtc>=expiry)return Conflict(new {message="The scheduled start falls after this approval would expire. Approve closer to its start time."});
          _db.DeploymentApprovals.Add(new DeploymentApproval {DeploymentId=id,UserId=approver,UserName=CurrentUser,PlanSha256=d.PlanSha256!,PolicyVersion=plan.PolicyVersion,EnvironmentsJson=System.Text.Json.JsonSerializer.Serialize(eligible),ApprovedAtUtc=now,ExpiresAtUtc=expiry});
          await _db.SaveChangesAsync();
          var counts=await EnvironmentPolicies.ApprovalCountsAsync(_db,d,plan,new DateTimeOffset(now,TimeSpan.Zero));
          if(policies.Any(p=>counts.GetValueOrDefault(p.Environment)<p.Rules.ApprovalsRequired)){await approvalTransaction.CommitAsync();return Ok(new {deploymentId=id,status=d.Status,policyApprovals=policies.Select(p=>new {p.Environment,approved=counts.GetValueOrDefault(p.Environment),required=p.Rules.ApprovalsRequired})});}
        }
      }

      d.ApprovedBy = CurrentUser;
      d.ApprovedAt = DateTime.UtcNow;
      // A future start time holds the approved request until DeploymentSchedulerWorker
      // releases it; a time that has already arrived (or no time) runs right away.
      var scheduled = d.ScheduledForUtc is { } at && at > DateTime.UtcNow;
      d.Status = scheduled ? DeploymentStatuses.Scheduled : DeploymentStatuses.Queued;
      await _db.SaveChangesAsync();
      await approvalTransaction.CommitAsync();
      OperationsTelemetry.RecordApproval(d.ApprovalRequestedAtUtc,d.ApprovedAt);

      if (scheduled) {
        if (_db.ActiveWorkspace is null or "legacy") _notifications?.Notify(new NotificationEvent(NotificationKinds.DeploymentScheduled, $"Deployment scheduled for {d.ScheduledForUtc:yyyy-MM-dd HH:mm} UTC",
          $"Approved by {CurrentUser}. It will start automatically at the scheduled time.", "info", _notifications.LinkTo("history"),
          [new("Requested by", d.RequestedBy), new("Approved by", CurrentUser), new("Connections", d.TargetIds.Length.ToString())]));
        return Ok(new { deploymentId = d.Id, status = d.Status, scheduledForUtc = Utc(d.ScheduledForUtc) });
      }
      _svc.StartExecution(d.Id, d.Mode, d.Versions, d.ToVersion, d.RequestedBy, d.TargetIds);
      return Ok(new { deploymentId = d.Id, status = d.Status });
    }

    [Authorize(Policy = "CanApprove")]
    [HttpPost("{id:guid}/reject")]
    public async Task<IActionResult> Reject(Guid id, [FromBody] RejectDeploymentDto? body) {
      var d = await _db.Deployments.FindAsync(id);
      if (d == null) return NotFound();
      if (d.Status != DeploymentStatuses.PendingApproval)
        return Conflict(new { message = $"Deployment is '{d.Status}', not pending approval." });

      d.RejectedBy = CurrentUser;
      d.RejectedAt = DateTime.UtcNow;
      d.RejectionReason = body?.Reason;
      d.Status = DeploymentStatuses.Rejected;

      // A rejected stage halts its pipeline the same way a failed one does -
      // RunAsync (and its AdvancePipelineOnFailure) never runs for a rejected
      // deployment, so later Blocked stages are cancelled here instead.
      if (d.PipelineId != null) {
        var laterStages = await _db.Deployments.Where(x =>
          x.PipelineId == d.PipelineId && x.StageIndex > d.StageIndex && x.Status == DeploymentStatuses.Blocked).ToListAsync();
        foreach (var s in laterStages) s.Status = DeploymentStatuses.Cancelled;
      }

      await _db.SaveChangesAsync();
      if (_db.ActiveWorkspace is null or "legacy") _notifications?.Notify(new NotificationEvent(NotificationKinds.DeploymentRejected, "Deployment rejected",
        string.IsNullOrWhiteSpace(d.RejectionReason) ? $"Rejected by {CurrentUser}." : $"Rejected by {CurrentUser}: {d.RejectionReason}", "warning", _notifications.LinkTo("history"),
        [new("Requested by", d.RequestedBy), new("Connections", d.TargetIds.Length.ToString())]));
      return Ok(new { deploymentId = d.Id, status = d.Status });
    }

    private async Task<bool> CanControlAsync(Deployment deployment) =>
      (_db.ActorUserId.HasValue && deployment.ActorUserId==_db.ActorUserId)
      || string.Equals(deployment.RequestedBy,CurrentUser,StringComparison.OrdinalIgnoreCase)
      || ((_db.ActiveWorkspace is null || _db.Permissions.HasFlag(WorkspacePermission.Approve))
          && _authz is not null && (await _authz.AuthorizeAsync(User,"CanApprove")).Succeeded);

    [HttpPost("{id:guid}/pause")]
    public Task<IActionResult> Pause(Guid id)=>SetPauseAsync(id,true);
    [HttpPost("{id:guid}/resume")]
    public Task<IActionResult> Resume(Guid id)=>SetPauseAsync(id,false);
    private async Task<IActionResult> SetPauseAsync(Guid id,bool pause) {
      await using var transaction=await _db.Database.BeginTransactionAsync();
      var deployment=await _db.Deployments.SingleOrDefaultAsync(d=>d.Id==id);
      if(deployment is null)return NotFound();
      if(!await CanControlAsync(deployment))return Forbid();
      if(deployment.Status is not (DeploymentStatuses.Running or DeploymentStatuses.Queued or DeploymentStatuses.Observing) || deployment.CancellationRequestedAtUtc.HasValue)
        return Conflict(new {message="Only a queued, running or observing deployment without a cancellation request can be paused or resumed."});
      deployment.PauseRequestedAtUtc=pause?DateTime.UtcNow:null;deployment.PauseRequestedBy=pause?CurrentUser:null;
      _db.AuditEvents.Add(new AuditEvent {WorkspaceId=deployment.WorkspaceId,ActorUserId=_db.ActorUserId,Action=pause?"PauseDeployment":"ResumeDeployment",ResourceType="Deployment",ResourceId=id.ToString()});
      await _db.SaveChangesAsync();await transaction.CommitAsync();
      return Ok(new {deploymentId=id,status=deployment.Status,pauseRequestedAtUtc=Utc(deployment.PauseRequestedAtUtc),message=pause?"Pause requested. Active SQL may continue; targets pause before their next migration.":"Resume requested."});
    }

    [HttpPost("{id:guid}/cancel")]
    public async Task<IActionResult> Cancel(Guid id, [FromBody] CancelDeploymentDto? body) {
      await using var transaction=await _db.Database.BeginTransactionAsync();
      var d = await _db.Deployments.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
      if (d == null) return NotFound();
      if (!await CanControlAsync(d)) return Forbid();
      if (d.Status is not (DeploymentStatuses.PendingApproval or DeploymentStatuses.Scheduled or DeploymentStatuses.Queued or DeploymentStatuses.Running or DeploymentStatuses.Observing or DeploymentStatuses.AwaitingRelease))
        return Conflict(new { message = $"Deployment is '{d.Status}'; it cannot be cancelled." });
      var reason = string.IsNullOrWhiteSpace(body?.Reason) ? null : body!.Reason!.Trim();
      if(reason?.Length>4000)return BadRequest(new {message="Use a cancellation reason of at most 4000 characters."});
      var now=DateTime.UtcNow;var who=CurrentUser;
      if(d.Status==DeploymentStatuses.Running){
        var requested=await _db.Deployments.Where(x=>x.Id==id && x.Status==DeploymentStatuses.Running && x.CancellationRequestedAtUtc==null)
          .ExecuteUpdateAsync(s=>s.SetProperty(x=>x.CancellationRequestedAtUtc,now).SetProperty(x=>x.CancellationRequestedBy,who).SetProperty(x=>x.CancelReason,reason));
        // A repeated request is accepted as-is; only a run that is no longer Running is a conflict.
        if(requested==0 && !await _db.Deployments.AnyAsync(x=>x.Id==id && x.Status==DeploymentStatuses.Running))
          return Conflict(new {message="The deployment changed. Refresh its status."});
      }else{
        var changed=await _db.Deployments.Where(x=>x.Id==id && (x.Status==DeploymentStatuses.PendingApproval || x.Status==DeploymentStatuses.Scheduled || x.Status==DeploymentStatuses.Queued || x.Status==DeploymentStatuses.Observing || x.Status==DeploymentStatuses.AwaitingRelease))
          .ExecuteUpdateAsync(s=>s.SetProperty(x=>x.Status,DeploymentStatuses.Cancelled).SetProperty(x=>x.CancelledBy,who).SetProperty(x=>x.CancelledAt,now).SetProperty(x=>x.CancelReason,reason));
        if(changed==0)return Conflict(new {message="The deployment changed. Refresh its status."});
        await DeploymentSchedulerWorker.CancelLaterStagesAsync(_db,d,CancellationToken.None);
      }
      _db.AuditEvents.Add(new AuditEvent {WorkspaceId=d.WorkspaceId,ActorUserId=_db.ActorUserId,Action=d.Status==DeploymentStatuses.Running?"RequestCancellation":"CancelDeployment",ResourceType="Deployment",ResourceId=id.ToString()});
      await _db.SaveChangesAsync();await transaction.CommitAsync();
      if(d.Status==DeploymentStatuses.Running)return Accepted(new {deploymentId=id,status=d.Status,message="Cancellation requested. Active SQL may still be running; inspect the final status and step journal."});
      if (_db.ActiveWorkspace is null or "legacy") _notifications?.Notify(new NotificationEvent(NotificationKinds.DeploymentCancelled, "Deployment cancelled",
        reason is null ? $"Cancelled by {who}." : $"Cancelled by {who}: {reason}", "info", _notifications.LinkTo("history"),
        [new("Requested by", d.RequestedBy), new("Connections", d.TargetIds.Length.ToString())]));
      return Ok(new { deploymentId = d.Id, status = DeploymentStatuses.Cancelled });
    }
  }
}
