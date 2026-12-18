namespace SqlDeploy.Api.Models {
  public enum DeployMode { Apply, DryRunCompile, DryRunTransaction, Rollback }

  public static class DeploymentStatuses {
    // Apply/Rollback requests start here and wait for an explicit approval;
    // DryRun* modes have no side effects and skip straight to Queued.
    public const string PendingApproval = "PendingApproval";
    public const string Rejected = "Rejected";
    // A pipeline stage after the first starts here and only moves to
    // PendingApproval/Queued once the previous stage's deployment succeeds.
    public const string Blocked = "Blocked";
    // A pipeline stage that will never run because an earlier stage failed.
    public const string Cancelled = "Cancelled";
    // An approved Apply/Rollback waiting for its ScheduledForUtc window.
    public const string Scheduled = "Scheduled";
    public const string Queued = "Queued";
    public const string Running = "Running";
    public const string Observing = "Observing";
    public const string AwaitingRelease = "AwaitingRelease";
    public const string NeedsReconciliation = "NeedsReconciliation";
    public const string PartiallyApplied = "PartiallyApplied";
    public const string RollbackFailed = "RollbackFailed";
    public const string Succeeded = "Succeeded";
    public const string Failed = "Failed";
    public const string RolledBack = "RolledBack";

    public static bool RequiresApproval(DeployMode mode) => mode is DeployMode.Apply or DeployMode.Rollback;
  }

  public class Deployment : IWorkspaceResource {
    public DateTime? QueuedAtUtc { get; set; }
    public DateTime? ApprovalRequestedAtUtc { get; set; }
    public Guid? ReleaseId { get; set; }
    public string? ReleaseSha256 { get; set; }
    public Guid? PlanId { get; set; }
    public DateTime? ObservationUntilUtc { get; set; }
    public string? PlanSha256 { get; set; }
    public string? WorkspaceId { get; set; }
    public Guid? ActorUserId { get; set; }
    public string ProfileBindingsJson { get; set; } = "[]";
    public DateTime? CancellationRequestedAtUtc { get; set; }
    public string? CancellationRequestedBy { get; set; }
    public DateTime? PauseRequestedAtUtc { get; set; }
    public string? PauseRequestedBy { get; set; }
    public DateTime? ReconciledAtUtc { get; set; }
    public string? ReconciledBy { get; set; }
    public string? ReconciliationNotes { get; set; }
    public Guid Id { get; set; } = Guid.NewGuid();
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public string RequestedBy { get; set; } = "system";
    public DeployMode Mode { get; set; }
    public string? ToVersion { get; set; }
    public string[] Versions { get; set; } = Array.Empty<string>();
    public Guid[] TargetIds { get; set; } = Array.Empty<Guid>();
    public string Status { get; set; } = DeploymentStatuses.Queued;
    public string? ApprovedBy { get; set; }
    public DateTime? ApprovedAt { get; set; }
    public string? RejectedBy { get; set; }
    public DateTime? RejectedAt { get; set; }
    public string? RejectionReason { get; set; }

    // Optional start time for an Apply/Rollback. Approval still comes first:
    // an approved request with a future time is held as Scheduled and started
    // by DeploymentSchedulerWorker once the time arrives.
    public DateTime? ScheduledForUtc { get; set; }
    // Set when a Scheduled/PendingApproval request is withdrawn before it ran,
    // or when its window was missed (the service was down past the grace period).
    public string? CancelledBy { get; set; }
    public DateTime? CancelledAt { get; set; }
    public string? CancelReason { get; set; }

    // Set only when this deployment is one stage of a DeploymentPipeline.
    public Guid? PipelineId { get; set; }
    public int? StageIndex { get; set; }
    public string? StageName { get; set; }
  }

  // A staged rollout: an ordered sequence of Deployments (stages), e.g.
  // Dev -> QA -> Prod, where stage N+1 only unblocks once stage N succeeds.
  public class DeploymentPipeline : IWorkspaceResource {
    public string? WorkspaceId { get; set; }
    public Guid Id { get; set; } = Guid.NewGuid();
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public string RequestedBy { get; set; } = "system";
    public string? Label { get; set; }
  }
  public class DeploymentLog {
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid DeploymentId { get; set; }
    public Guid TargetId { get; set; }
    public DateTime Timestamp { get; set; } = DateTime.UtcNow;
    public string Level { get; set; } = "info";
    public string Message { get; set; } = string.Empty;
  }

  // Capture the actual migration text handed to the runner, per target and
  // direction. Never reconstruct history from mutable migration files.
  public class DeploymentScript {
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? StepId { get; set; }
    public Guid DeploymentId { get; set; }
    public Guid TargetId { get; set; }
    public string TargetName { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string Direction { get; set; } = string.Empty;
    public string Sql { get; set; } = string.Empty;
    public DateTime CapturedAt { get; set; } = DateTime.UtcNow;
  }

  public static class DeploymentTargetStatuses {
    public const string Pending = "Pending";
    public const string Running = "Running";
    public const string Succeeded = "Succeeded";
    public const string Failed = "Failed";
    public const string RolledBack = "RolledBack";
  }

  public class DeploymentTargetStatus {
    public string? ConnectionContextJson { get; set; }
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid DeploymentId { get; set; }
    public Guid TargetId { get; set; }
    // Snapshot of the target's name at run time, so history still reads
    // correctly even if the target is later renamed or removed.
    public string TargetName { get; set; } = string.Empty;
    public string Status { get; set; } = DeploymentTargetStatuses.Pending;
    public DateTime? StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
    public string? Message { get; set; }
  }
}
