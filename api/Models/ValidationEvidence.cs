namespace SqlDeploy.Api.Models;

public sealed class ValidationEvidence
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid DeploymentId { get; init; }
    public Guid ReleaseId { get; init; }
    public Guid PlanId { get; init; }
    public Guid? AttemptId { get; init; }
    public Guid TargetId { get; init; }
    public string AssertionId { get; init; } = "";
    public string Phase { get; init; } = "";
    public string Status { get; init; } = "";
    public double? DurationMilliseconds { get; init; }
    public string Evidence { get; init; } = "";
    public bool Truncated { get; init; }
    public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;
}
