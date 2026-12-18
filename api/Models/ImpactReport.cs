namespace SqlDeploy.Api.Models;

public sealed class ImpactReport : IWorkspaceResource
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string? WorkspaceId { get; set; }
    public Guid ActorUserId { get; init; }
    public Guid TargetId { get; init; }
    public string TargetRevision { get; init; } = "";
    public string Environment { get; init; } = "";
    public string DatabaseKey { get; init; } = "";
    public string EncryptedContent { get; init; } = "";
    public string Sha256 { get; init; } = "";
    public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;
}

public sealed record ImpactNode(string Key, string Schema, string Name, string Type, bool Unresolved = false, bool External = false, long? ApproximateRows = null, long? AllocatedBytes = null);
public sealed record ImpactEdge(string From, string To, string Kind);
public sealed record BlockingSample(int SessionId, int BlockingSessionId, string WaitType, long WaitMilliseconds);
public sealed record ImpactCatalog(ImpactNode[] Nodes, ImpactEdge[] Edges, string SizeStatus, string BlockingStatus, BlockingSample[] Blocking, bool Truncated = false);
public sealed record ImpactGraph(ImpactNode[] Nodes, ImpactEdge[] Edges, string[] MissingRoots, bool Truncated);
public sealed record ImpactDuration(Guid DeploymentId, Guid? AttemptId, string Version, string Direction, string State, DateTime StartedAtUtc, DateTime? FinishedAtUtc, double? DurationMilliseconds);
public sealed record ImpactDocument(ImpactGraph Graph, string SizeStatus, string BlockingStatus, BlockingSample[] Blocking, ImpactDuration[] Durations, bool DurationsTruncated, string Coverage);
