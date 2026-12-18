namespace SqlDeploy.Api.Models;

public sealed class DeploymentAttempt
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid DeploymentId { get; set; }
    public string CorrelationId { get; set; } = "";
    public double? QueueWaitMilliseconds { get; set; }
    public string WorkerId { get; set; } = "";
    public string State { get; set; } = DeploymentStatuses.Running;
    public DateTime StartedAtUtc { get; set; }
    public DateTime HeartbeatAtUtc { get; set; }
    public DateTime LeaseExpiresAtUtc { get; set; }
    public DateTime? FinishedAtUtc { get; set; }
}
