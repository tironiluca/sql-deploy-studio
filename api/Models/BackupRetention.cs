namespace SqlDeploy.Api.Models;

public sealed class ManagedBackup
{
    public Guid Id {get;init;}=Guid.NewGuid();
    public Guid ActorUserId {get;init;}
    public DateTime CreatedAtUtc {get;init;}=DateTime.UtcNow;
    public string Status {get;set;}="Preparing";
    public string Sha256 {get;set;}="";
    public long Bytes {get;set;}
}
public sealed class RecoveryHold
{
    public Guid Id {get;init;}=Guid.NewGuid();
    public DateTime RestoredAtUtc {get;init;}=DateTime.UtcNow;
    public DateTime? ReviewedAtUtc {get;set;}
    public string ReviewSha256 {get;set;}="";
}
public sealed class BackupRecoveryEvidence
{
    public Guid Id {get;init;}=Guid.NewGuid();
    public Guid BackupId {get;init;}
    public Guid ActorUserId {get;init;}
    public string Outcome {get;init;}="Verified";
    public int CredentialsDecrypted {get;init;}
    public int MigrationFiles {get;init;}
    public string BackupSha256 {get;init;}="";
    public DateTime CreatedAtUtc {get;init;}=DateTime.UtcNow;
}
public sealed class ExternalBackupEvidence : IWorkspaceResource
{
    public Guid Id {get;init;}=Guid.NewGuid();
    public string? WorkspaceId {get;set;}
    public Guid TargetId {get;init;}
    public string Environment {get;init;}="";
    public Guid ActorUserId {get;init;}
    public string Kind {get;init;}="Backup";
    public string Outcome {get;init;}="Succeeded";
    public string JobId {get;init;}="";
    public string ArtifactSha256 {get;init;}="";
    public DateTime CompletedAtUtc {get;init;}
    public DateTime RecordedAtUtc {get;init;}=DateTime.UtcNow;
}
public sealed record RetentionRules(int? SqlTextDays=null,int? LogDays=null,int? QueryHistoryDays=null,int? SnapshotDays=null,int? ReleaseArtifactDays=null);
public sealed class RetentionPolicy : IWorkspaceResource
{
    public Guid Id {get;init;}=Guid.NewGuid();
    public string? WorkspaceId {get;set;}
    public Guid ActorUserId {get;init;}
    public string RulesJson {get;set;}="{}";
    public string Revision {get;set;}="";
}
public sealed class RetentionReview : IWorkspaceResource
{
    public Guid Id {get;init;}=Guid.NewGuid();
    public string? WorkspaceId {get;set;}
    public Guid ActorUserId {get;init;}
    public Guid PolicyId {get;init;}
    public string PolicyRevision {get;init;}="";
    public string CandidateSha256 {get;init;}="";
    public string CandidatesJson {get;init;}="{}";
    public DateTime CreatedAtUtc {get;init;}=DateTime.UtcNow;
    public DateTime ExpiresAtUtc {get;init;}=DateTime.UtcNow.AddMinutes(15);
    public DateTime? AppliedAtUtc {get;set;}
}
