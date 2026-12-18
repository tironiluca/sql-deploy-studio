namespace SqlDeploy.Api.Models;

public sealed class GitDelivery : IWorkspaceResource
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string? WorkspaceId { get; set; }
    public Guid ActorUserId { get; set; }
    public Guid CredentialId { get; set; }
    public string CredentialRevision { get; set; } = "";
    public string RepositoryUrl { get; set; } = "";
    public string BaseCommit { get; set; } = "";
    public string TargetBranch { get; set; } = "main";
    public string ReviewBranch { get; set; } = "";
    public string Title { get; set; } = "";
    public string EncryptedFilesJson { get; set; } = "";
    public string Fingerprint { get; set; } = "";
    public string Status { get; set; } = "Prepared";
    public string? CommitSha { get; set; }
    public string? PullRequestUrl { get; set; }
    public Guid? ClaimId { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}
public sealed record GitFileReference(string Path,string Sha256);
public sealed record GitReleaseManifest(int FormatVersion,GitFileReference[] Files,FreezeReleaseRequest Release);
public sealed record GitMigrationFile(string Path,string Content);
