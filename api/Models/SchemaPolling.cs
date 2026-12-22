namespace SqlDeploy.Api.Models;

public sealed class SchemaPollingTask : IWorkspaceResource
{
    public string? WorkspaceId { get; set; }
    public Guid? ActorUserId { get; set; }
    public string ProfileBindingsJson { get; set; } = "[]";
    public Guid? RepositoryCredentialId { get; set; }
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TargetId { get; set; }
    public int PollIntervalMinutes { get; set; }
    public string RepositoryUrl { get; set; } = string.Empty;
    public string Branch { get; set; } = string.Empty;
    public string EncryptedToken { get; set; } = string.Empty;
    public string CreatedBy { get; set; } = string.Empty;
    public string? Alias { get; set; }
    public string? OptionsJson { get; set; }
    public bool Enabled { get; set; }
    public DateTime NextDueAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class SchemaPollingRun
{
    public string? SourceEnvironment {get;set;}
    public string? TaskSnapshotJson { get; set; }
    public string? CaptureOptionsJson { get; set; }
    public int CaptureAttemptCount { get; set; }
    public string? BaselineRevision { get; set; }
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid TaskId { get; set; }
    public DateTime ScheduledAtUtc { get; set; }
    public DateTime StartedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? FinishedAtUtc { get; set; }
    public string Status { get; set; } = "Capturing";
    public int ObjectCount { get; set; }
    public int AddedCount { get; set; }
    public int ChangedCount { get; set; }
    public int RemovedCount { get; set; }
    public int AttemptCount { get; set; }
    public string? BaseManifestHash { get; set; }
    public DateTime? RetryAtUtc { get; set; }
    public string? CommitHash { get; set; }
    public string? CommitMessage { get; set; }
    public string? PushBaseCommitHash { get; set; }
    // True when this run published schema changes that no SQL Deploy Apply or
    // Rollback on the same target overlaps (someone changed the database by hand
    // or through another tool). Never set for a baseline or an unchanged poll.
    public bool OutOfBand { get; set; }
    public string? Error { get; set; }
    // The shared work claim that last took ownership of this run; null in a single process.
    public string? ClaimToken { get; set; }
    // Immutable serialized capture retained until a successful remote publish.
    public string? CaptureJson { get; set; }
}
