using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Serilog;
using SqlDeploy.Api.Hubs;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;

namespace SqlDeploy.Api.Services {
  public class DeploymentService {
    private readonly MigrationRunner _runner;
    private readonly MigrationParser _parser;
    private readonly IHubContext<LogsHub> _hub;
    private readonly CryptoService _crypto;
    private readonly DeploymentWorkStore _work;
    private readonly DeploymentWorkSignal _signal;
    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly string _migrationsPath;
    private readonly int _maxConcurrentTargets;
    private readonly int _maxSqlLogEntries;
    private readonly INotificationService? _notifications;
    private readonly ValidationGateService _validation;
    private readonly ConnectedLogUsers? _connected;
    public DeploymentService(MigrationRunner runner, MigrationParser parser, IHubContext<LogsHub> hub, CryptoService crypto, DeploymentWorkStore work, DeploymentWorkSignal signal, IDbContextFactory<AppDbContext> dbFactory, IWebHostEnvironment env, IConfiguration cfg, INotificationService? notifications = null,ConnectedLogUsers? connected=null) {
      _connected=connected;
      _runner = runner; _parser = parser; _hub = hub; _crypto = crypto; _work = work; _signal = signal; _dbFactory = dbFactory; _notifications = notifications;
      _validation = new ValidationGateService(work);
      _migrationsPath = Path.Combine(env.ContentRootPath, "Migrations");
      // Deployments fan out to every selected target concurrently with no
      // cap by default, which means a large fleet opens that many
      // simultaneous SQL connections/executions at once. Cap it so a big
      // target selection degrades to "runs in batches" instead of "hammers
      // every target's server and this process's connection pool at once."
      _maxConcurrentTargets = Math.Clamp(cfg.GetValue<int?>("Deployment:MaxConcurrentTargets") ?? 10, 1, 100);
      _maxSqlLogEntries = Math.Clamp(cfg.GetValue("Deployment:MaxSqlLogEntries", 5000), 100, 50000);
    }

    private async Task Publish(Guid deploymentId, Guid targetId, string targetName, string level, string message, Guid? attemptId = null) {
      await _work.WriteAsync(db => {
        return AppendLogAsync(db, deploymentId, targetId, level, message);
      }, attemptId);
      await using var db = await _dbFactory.CreateDbContextAsync();
      var deployment = await db.Deployments.AsNoTracking().SingleOrDefaultAsync(d => d.Id == deploymentId);
      if (deployment is null) return;
      var scope = deployment.WorkspaceId ?? "legacy";
      var recipients = await WorkspaceLogRecipients.ResolveAsync(db, scope,targetId,_connected?.UserIds);
      var permitted=new List<Guid>();
      foreach(var recipient in recipients){await using var grant=await _dbFactory.CreateDbContextAsync();try{await ExecutionAccess.ApplyAsync(grant,scope,recipient,WorkspacePermission.Query);var visibility=await LogVisibility.ResolveAsync(grant,deployment);if(targetId==Guid.Empty?visibility.All:visibility.Targets.Contains(targetId))permitted.Add(recipient);}catch(UnauthorizedAccessException){}}
      recipients=permitted.ToArray();
      try {
        if (recipients.Length > 0) await _hub.Clients.Groups(recipients.Select(id => "user:" + id).ToArray())
          .SendAsync("log", new { deploymentId, targetId, targetName, level, message, ts = DateTime.UtcNow });
      } catch (Exception exception) { Log.Warning(exception, "Live log delivery failed for {DeploymentId}; the log is persisted", deploymentId); }
    }

    // SQL output is capped per connection so one chatty target cannot hide the
    // others; the first omission is recorded once for that connection.
    private async Task AppendLogAsync(AppDbContext db, Guid deploymentId, Guid targetId, string level, string message) {
      if (level == "sql" && await db.DeploymentLogs.CountAsync(l => l.DeploymentId == deploymentId && l.TargetId == targetId && l.Level == "sql") >= _maxSqlLogEntries) {
        if (!await db.DeploymentLogs.AnyAsync(l => l.DeploymentId == deploymentId && l.TargetId == targetId && l.Level == "output-limit"))
          db.DeploymentLogs.Add(new DeploymentLog {DeploymentId=deploymentId, TargetId=targetId, Level="output-limit", Message="SQL output limit reached. Further SQL output is omitted; execution and step outcomes continue to be recorded."});
        return;
      }
      db.DeploymentLogs.Add(new DeploymentLog {DeploymentId=deploymentId,TargetId=targetId,Level=level,Message=message.Length>8192?message[..8192]+" [truncated]":message});
    }

    private Task SetDeploymentStatus(Guid deploymentId, string status, Guid? attemptId = null) {
      return _work.WriteAsync(async db => {
        var d = await db.Deployments.FindAsync(deploymentId);
        if (d != null) d.Status = status;
      }, attemptId);
    }

    private Task SetTargetStatus(Guid deploymentId, Guid targetId, string status, DateTime? startedAt = null, DateTime? finishedAt = null, string? message = null, Guid? attemptId = null) {
      return _work.WriteAsync(async db => {
        var row = await db.DeploymentTargetStatuses.FirstOrDefaultAsync(x => x.DeploymentId == deploymentId && x.TargetId == targetId);
        if (row == null) return;
        row.Status = status;
        if (startedAt.HasValue) row.StartedAt = startedAt;
        if (finishedAt.HasValue) row.FinishedAt = finishedAt;
        if (message != null) row.Message = message;
      }, attemptId);
    }

    // The persisted deployment is the job. Waking the worker is optional:
    // a restart or missed signal still finds every Queued row on its next poll.
    public void StartExecution(Guid deploymentId, DeployMode mode, string[] versions, string? toVersion, string requestedBy, Guid[] targetIds) {
      _signal.Notify();
    }

    internal async Task ExecuteAttemptAsync(DeploymentAttempt attempt, CancellationToken ct) {
      ct.ThrowIfCancellationRequested();
      await using var db = await _dbFactory.CreateDbContextAsync(ct);
      var deployment = await db.Deployments.AsNoTracking().SingleAsync(d => d.Id == attempt.DeploymentId, ct);
      await ExecutionAccess.ApplyAsync(db, deployment.WorkspaceId, deployment.ActorUserId, WorkspacePermission.Deploy);
      var targets = await ExecutionAccess.TargetsAsync(db, deployment.TargetIds, deployment.ProfileBindingsJson, deployment.Mode != DeployMode.DryRunCompile,_crypto,allowNative:true);
      ct.ThrowIfCancellationRequested();
      IReadOnlyList<Migration> migrations;
      PlanDocument? plan=null;
      try {
        migrations = deployment.ReleaseId.HasValue || db.ActiveWorkspace is not null ? await ReleaseService.MigrationsAsync(db, deployment)
          : _parser.Load(db.MigrationPath(Path.GetDirectoryName(_migrationsPath)!));
        if(deployment.PlanId is {} planId) {
          plan=DeploymentPlanner.ValidateBinding(await DeploymentPlanner.GetAsync(db,planId),deployment);
          await EnvironmentPolicies.ValidateExecutionAsync(db,deployment,plan,DateTimeOffset.UtcNow,ct);
          migrations=DeploymentPlanner.RenderMigrations(migrations,targets,plan);
        } else if(db.ActiveWorkspace is not null)throw new InvalidOperationException("This request predates reviewed plans. Create a new plan and approval.");
      } catch (InvalidOperationException exception) {
        // Artifact validation happens before any target SQL or step starts.
        throw new UnauthorizedAccessException(exception.Message, exception);
      }
      await RunAsync(deployment.Id, deployment.Mode, deployment.Versions, deployment.ToVersion, deployment.RequestedBy, targets,
        migrations, attempt.Id, ct, plan);
    }

    public async Task RunAsync(Guid deploymentId, DeployMode mode, string[] versions, string? toVersion, string requestedBy, IEnumerable<Target> targets, IReadOnlyList<Migration>? preparedMigrations = null, Guid? attemptId = null, CancellationToken ct = default, PlanDocument? plan = null) {
      await using var notificationDb = await _dbFactory.CreateDbContextAsync();
      var notificationResource = await notificationDb.Deployments.AsNoTracking().SingleOrDefaultAsync(d => d.Id == deploymentId);
      var externalNotifications = notificationResource is not null && notificationResource.WorkspaceId is null or "legacy";
      var targetList = targets.ToList();
      var all = preparedMigrations ?? _parser.Load(_migrationsPath);
      Log.Information("Deployment {DeploymentId} starting mode={Mode} targets={TargetCount}", deploymentId, mode, targetList.Count);

      await SetDeploymentStatus(deploymentId, DeploymentStatuses.Running, attemptId);
      foreach (var t in targetList) {
        var row = new DeploymentTargetStatus { DeploymentId = deploymentId, TargetId = t.Id, TargetName = t.Name,
          ConnectionContextJson = System.Text.Json.JsonSerializer.Serialize(t.ConnectionContext ?? new ConnectionContext(t.Id, null, t.Server, t.Database, t.HeaderColor, t.ServerAlias)) };
        await _work.WriteAsync(db => { db.DeploymentTargetStatuses.Add(row); return Task.CompletedTask; }, attemptId);
      }

      // ConcurrentBag/ConcurrentDictionary, not List/Dictionary: these are
      // written from every parallel per-target task below with no other
      // synchronization.
      var failures = new System.Collections.Concurrent.ConcurrentBag<Target>();
      var validationStopped=0;
      // What an Apply actually committed on each target, so a compensating
      // rollback undoes exactly that rather than inferring it from version order.
      var journal = new DeploymentStepJournal(_work);
      async Task BeforeStep(Target target) {
        await _work.WaitForStepAsync(deploymentId,target.Id,attemptId,ct);
        if(plan is null || notificationResource?.WorkspaceId is null)return;
        await using var accessDb=await _dbFactory.CreateDbContextAsync(ct);
        await ExecutionAccess.ApplyAsync(accessDb,notificationResource.WorkspaceId,notificationResource.ActorUserId,WorkspacePermission.Deploy);
        await ExecutionAccess.TargetsAsync(accessDb,notificationResource.TargetIds,notificationResource.ProfileBindingsJson,mode!=DeployMode.DryRunCompile,_crypto,allowNative:true);
        await EnvironmentPolicies.ValidateExecutionAsync(accessDb,notificationResource,plan,DateTimeOffset.UtcNow,ct);
      }
      using var throttle = new SemaphoreSlim(_maxConcurrentTargets);
      var tasks = targetList.Select(async t => {
        await throttle.WaitAsync(ct);
        try {
          if(plan?.Rollout is {} rollout && (Volatile.Read(ref validationStopped)!=0 || failures.Count>=rollout.Settings.StopAfterFailures)) {
            await SetTargetStatus(deploymentId,t.Id,DeploymentStatuses.Cancelled,finishedAt:DateTime.UtcNow,message:"Stopped before this connection started because the reviewed rollout failure threshold or a validation gate was reached.",attemptId:attemptId);
            return;
          }
          var conn = _crypto.Decrypt(t.EncryptedConnectionString);
          var startedAt = DateTime.UtcNow;
          await SetTargetStatus(deploymentId, t.Id, DeploymentTargetStatuses.Running, startedAt: startedAt, attemptId: attemptId);
          try {
            await Publish(deploymentId, t.Id, t.Name, "info", "Starting deployment.", attemptId);
            Func<string, Task> publishSqlOutput = message => Publish(deploymentId, t.Id, t.Name, "sql", message, attemptId);
            var observer = journal.Observe(deploymentId, attemptId, t) with {Plan=plan?.Targets.Single(target=>target.TargetId==t.Id),Parameters=plan?.Parameters,BeforeStep=()=>BeforeStep(t),
              BeforeExecution=plan is null?null:(connection,transaction,token)=>_validation.RunAsync(notificationResource!,attemptId,t,plan,"Pre",connection,transaction,token),
              AfterExecution=plan is null?null:(connection,transaction,token)=>_validation.RunAsync(notificationResource!,attemptId,t,plan,"Post",connection,transaction,token)};
            if (t.Engine != DatabaseEngines.SqlServer)
            {
              if (plan is null) throw new InvalidOperationException("Native deployments require a reviewed plan.");
              await _runner.RunNativeAsync(t.Engine,conn,all,mode,versions,requestedBy,observer,publishSqlOutput,
                (phase,connection,transaction,token) => _validation.RunNativeAsync(notificationResource!,attemptId,t,plan,phase,connection,transaction,token),ct);
            }
            else switch (mode) {
              case DeployMode.Apply: await _runner.RunUpAsync(conn, all, versions, DryRunMode.None, requestedBy, publishSqlOutput, null, ct, observer); break;
              case DeployMode.DryRunCompile: await _runner.RunUpAsync(conn, all, versions, DryRunMode.CompileOnly, requestedBy, publishSqlOutput, null, ct, observer); break;
              case DeployMode.DryRunTransaction: await _runner.RunUpAsync(conn, all, versions, DryRunMode.TransactionSimulated, requestedBy, publishSqlOutput, null, ct, observer); break;
              case DeployMode.Rollback:
                if (string.IsNullOrWhiteSpace(toVersion)) throw new("toVersion required for Rollback");
                await _runner.RunDownToAsync(conn, all, toVersion!, DryRunMode.None, requestedBy, publishSqlOutput, null, ct, observer); break;
            }
            await SetTargetStatus(deploymentId, t.Id, DeploymentTargetStatuses.Succeeded, finishedAt: DateTime.UtcNow, attemptId: attemptId);
            await Publish(deploymentId, t.Id, t.Name, "success", "Done.", attemptId);
          } catch (Exception ex) when (ex is not MigrationOutcomeUnknownException and not ExecutionLeaseLostException and not OperationCanceledException) {
            if(ex is ValidationGateException)Interlocked.Exchange(ref validationStopped,1);
            failures.Add(t); Log.Error(ex, "Target {Target} failed", t.Name);
            await SetTargetStatus(deploymentId, t.Id, DeploymentTargetStatuses.Failed, finishedAt: DateTime.UtcNow, message: ex.Message, attemptId: attemptId);
            await Publish(deploymentId, t.Id, t.Name, "error", ex.Message, attemptId);
          }
        } finally {
          throttle.Release();
        }
      });
      await Task.WhenAll(tasks);
      var finalFailure = mode == DeployMode.Rollback ? DeploymentStatuses.RollbackFailed : DeploymentStatuses.Failed;
      if (mode == DeployMode.Apply && failures.Any()) {
        await using var stateDb = await _dbFactory.CreateDbContextAsync();
        var committed = await stateDb.DeploymentSteps.AsNoTracking().Where(step => step.DeploymentId == deploymentId && step.Direction == "Up" && step.State == StepStates.Committed)
          .OrderBy(step => step.StartedAtUtc).ToListAsync();
        var changed = committed.GroupBy(step => step.TargetId).ToDictionary(group => group.Key, group => (IReadOnlyList<string>)group.Select(step => step.Version).ToArray());
        if (changed.Count > 0) {
          if(plan is not null) {
            finalFailure=DeploymentStatuses.PartiallyApplied;
            foreach(var target in targetList.Where(target=>changed.ContainsKey(target.Id))) {
              const string recovery="Committed SQL remains applied. Review the step journal and validation evidence, then submit a reviewed rollback or remediation release.";
              await SetTargetStatus(deploymentId,target.Id,finalFailure,message:recovery,attemptId:attemptId);
              await Publish(deploymentId,target.Id,target.Name,"warn",recovery,attemptId);
            }
          }
          // Validate recovery availability across the whole operation before
          // starting compensation, including partially completed failed targets.
          try { if(plan is null)foreach (var versionsOnTarget in changed.Values) MigrationRunner.PlanRollback(all, versionsOnTarget); }
          catch (Exception exception) {
            finalFailure = DeploymentStatuses.PartiallyApplied;
            foreach (var target in targetList.Where(target => changed.ContainsKey(target.Id)))
              await SetTargetStatus(deploymentId, target.Id, finalFailure, message: exception.Message, attemptId: attemptId);
          }
          if (finalFailure != DeploymentStatuses.PartiallyApplied) {
            var compensationFailed = false;
            foreach (var target in targetList.Where(target => changed.ContainsKey(target.Id))) {
              try {
                await Publish(deploymentId, target.Id, target.Name, "warn", $"Compensating committed migrations: {string.Join(", ", changed[target.Id])}.", attemptId);
                var undone = await _runner.RollbackAppliedAsync(_crypto.Decrypt(target.EncryptedConnectionString), all, changed[target.Id],
                  message => Publish(deploymentId, target.Id, target.Name, "sql", message, attemptId), null, ct, journal.Observe(deploymentId, attemptId, target) with {Parameters=plan?.Parameters,BeforeStep=()=>_work.WaitForStepAsync(deploymentId,target.Id,attemptId,ct)});
                await SetTargetStatus(deploymentId, target.Id, DeploymentTargetStatuses.RolledBack, finishedAt: DateTime.UtcNow, message: $"Rolled back {string.Join(", ", undone)}", attemptId: attemptId);
              } catch (Exception exception) when (exception is not MigrationOutcomeUnknownException and not ExecutionLeaseLostException and not OperationCanceledException) {
                compensationFailed = true;
                await SetTargetStatus(deploymentId, target.Id, DeploymentStatuses.RollbackFailed, finishedAt: DateTime.UtcNow, message: exception.Message, attemptId: attemptId);
                await Publish(deploymentId, target.Id, target.Name, "error", $"Compensating rollback failed: {exception.Message}", attemptId);
              }
            }
            finalFailure = compensationFailed ? DeploymentStatuses.RollbackFailed : DeploymentStatuses.RolledBack;
          }
        }
      }

      if (failures.Any()) {
        Log.Warning("Deployment {DeploymentId} finished with errors", deploymentId);
        var finalStatus = finalFailure;
        await FinishAsync(deploymentId, finalStatus, false, attemptId);
        if (externalNotifications) NotifyFinished(mode, finalStatus, requestedBy, targetList.Count, failures.Select(f => f.Name).Order().ToArray());
      } else {
        Log.Information("Deployment {DeploymentId} finished successfully", deploymentId);
        await FinishAsync(deploymentId, DeploymentStatuses.Succeeded, true, attemptId);
        if (externalNotifications) NotifyFinished(mode, DeploymentStatuses.Succeeded, requestedBy, targetList.Count, []);
      }
    }

    // Dry runs have no lasting effect and would only add noise, so only a
    // real Apply or Rollback raises an alert. The message carries names and
    // counts, never SQL text or connection strings.
    private void NotifyFinished(DeployMode mode, string status, string requestedBy, int targetCount, string[] failedTargets) {
      if (_notifications is null || !DeploymentStatuses.RequiresApproval(mode)) return;
      var ok = status == DeploymentStatuses.Succeeded;
      var what = mode == DeployMode.Rollback ? "Rollback" : "Apply";
      var title = ok ? $"{what} succeeded on {targetCount} connection(s)"
        : status == DeploymentStatuses.RolledBack ? $"{what} failed and was rolled back"
        : $"{what} failed";
      var message = ok ? "Every selected connection finished without errors."
        : $"Failed on: {string.Join(", ", failedTargets.Take(10))}{(failedTargets.Length > 10 ? $" and {failedTargets.Length - 10} more" : "")}.";
      var facts = new List<KeyValuePair<string, string>> { new("Requested by", requestedBy), new("Status", status), new("Connections", targetCount.ToString()) };
      _notifications.Notify(new NotificationEvent(NotificationKinds.DeploymentFinished, title, message, ok ? "success" : "error", _notifications.LinkTo("history"), facts));
    }

    // Shared by every place a deployment becomes PendingApproval.
    public static NotificationEvent ApprovalNotification(Deployment d, INotificationService notifications) {
      var what = d.Mode == DeployMode.Rollback ? "Rollback" : "Apply";
      var title = d.StageName is { Length: > 0 } ? $"Approval needed: {what} - stage {d.StageName}" : $"Approval needed: {what} on {d.TargetIds.Length} connection(s)";
      var facts = new List<KeyValuePair<string, string>> { new("Requested by", d.RequestedBy), new("Connections", d.TargetIds.Length.ToString()) };
      if (d.Versions.Length > 0) facts.Add(new("Migrations", string.Join(", ", d.Versions.Order(StringComparer.Ordinal).Take(10))));
      if (d.ToVersion is { Length: > 0 }) facts.Add(new("Keep up to version", d.ToVersion));
      if (d.ScheduledForUtc is { } at) facts.Add(new("Scheduled for (UTC)", at.ToString("yyyy-MM-dd HH:mm")));
      return new NotificationEvent(NotificationKinds.ApprovalRequested, title, "A deployment is waiting for an approver in SQL Deploy.", "warning", notifications.LinkTo("approvals"), facts);
    }

    // Terminal state and pipeline progression commit together. A crash cannot
    // publish success while leaving its next stage permanently blocked.
    private async Task FinishAsync(Guid deploymentId, string status, bool succeeded, Guid? attemptId) {
      Deployment? released = null;
      await _work.WriteAsync(async db => {
        var current = await db.Deployments.SingleAsync(d => d.Id == deploymentId);
        if(current.CancellationRequestedAtUtc.HasValue)throw new DeploymentCancellationRequestedException();
        current.Status = status;
        if (current.PipelineId is null) return;
        if (succeeded) {
          var next = await db.Deployments.FirstOrDefaultAsync(d => d.PipelineId == current.PipelineId && d.StageIndex == current.StageIndex + 1);
          if (next is null || next.Status != DeploymentStatuses.Blocked) return;
          try {await ProgressiveRollouts.PrepareNextAsync(db,current,next,DateTime.UtcNow);}
          catch(InvalidOperationException ex) {
            next.Status=DeploymentStatuses.Failed;next.CancelReason=ex.Message;
            var later=await db.Deployments.Where(d=>d.PipelineId==current.PipelineId && d.StageIndex>next.StageIndex && d.Status==DeploymentStatuses.Blocked).ToListAsync();
            foreach(var stage in later)stage.Status=DeploymentStatuses.Cancelled;
          }
          if(next.Status is DeploymentStatuses.PendingApproval or DeploymentStatuses.Queued)released = next;
        } else {
          var remaining = await db.Deployments.Where(d => d.PipelineId == current.PipelineId && d.StageIndex > current.StageIndex && d.Status == DeploymentStatuses.Blocked).ToListAsync();
          foreach (var stage in remaining) stage.Status = DeploymentStatuses.Cancelled;
        }
      }, attemptId);
      if (released?.Status == DeploymentStatuses.Queued) _signal.Notify();
      else if (released?.Status == DeploymentStatuses.PendingApproval && released.WorkspaceId is null or "legacy")
        _notifications?.Notify(ApprovalNotification(released, _notifications));
    }
  }
}
