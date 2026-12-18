namespace SqlDeploy.Api.Models;

public sealed class OwnershipReview : IWorkspaceResource
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string? WorkspaceId { get; set; }
    public Guid ActorUserId { get; set; }
    public string RequestJson { get; set; } = "{}";
    public string Fingerprint { get; set; } = "";
    public DateTime ExpiresAtUtc { get; set; } = DateTime.UtcNow.AddMinutes(15);
    public DateTime? AppliedAtUtc { get; set; }
}
public sealed record OwnershipRequest(string Action, string? DestinationWorkspace = null, Guid[]? TargetIds = null,
    Guid[]? QueryIds = null, Guid[]? SnapshotIds = null, Guid? UserId = null, Guid? SuccessorUserId = null);
public sealed record OwnershipImpact(Guid Id, string Fingerprint, DateTime ExpiresAtUtc, Dictionary<string,int> Counts,
    string[] Blockers, string[] Warnings);
