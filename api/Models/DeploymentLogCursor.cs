namespace SqlDeploy.Api.Models;

public sealed class DeploymentLogCursor
{
    public long Id { get; init; }
    public Guid DeploymentLogId { get; init; }
    public Guid DeploymentId { get; init; }
}
