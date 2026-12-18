namespace SqlDeploy.Api.Models;

public sealed class AutomationIdentity : IWorkspaceResource
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string? WorkspaceId { get; set; }
    public Guid OwnerUserId { get; set; }
    public Guid ServiceUserId { get; set; }
    public string Name { get; set; } = "";
    [System.Text.Json.Serialization.JsonIgnore]
    public string TokenHash { get; set; } = "";
    public WorkspacePermission Permissions { get; set; }
    public string TargetIdsJson { get; set; } = "[]";
    public DateTime ExpiresAtUtc { get; set; }
    public bool Disabled { get; set; }
    public string Revision { get; set; } = Guid.NewGuid().ToString("N");
}
public sealed class ApiSubmission : IWorkspaceResource
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string? WorkspaceId { get; set; }
    public Guid ActorUserId { get; set; }
    public string Operation { get; set; } = "";
    public string Key { get; set; } = "";
    public string RequestSha256 { get; set; } = "";
    public Guid ResourceId { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}
