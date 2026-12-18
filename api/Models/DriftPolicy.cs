namespace SqlDeploy.Api.Models;

public sealed class DriftPolicy : IWorkspaceResource
{
    public Guid Id {get;init;}=Guid.NewGuid();
    public string? WorkspaceId {get;set;}
    public string Name {get;set;}="";
    public string Environment {get;set;}="";
    public Guid BaselineSnapshotId {get;set;}
    public string BaselineSha256 {get;set;}="";
    public string DefinitionJson {get;set;}="{}";
    public string Revision {get;set;}="";
    public bool Enabled {get;set;}=true;
}
public sealed record DriftDefinition(Guid[] TargetIds,string[] ObjectTypes,string[]? ObjectKeys=null,SchemaCompareOptions? Options=null);
public sealed record SaveDriftPolicy(string Name,string Environment,Guid BaselineSnapshotId,DriftDefinition Definition,bool Enabled=true,string? Revision=null);
public sealed class DriftObservation : IWorkspaceResource
{
    public Guid Id {get;init;}=Guid.NewGuid();
    public string? WorkspaceId {get;set;}
    public Guid PolicyId {get;init;}
    public string PolicyRevision {get;init;}="";
    public Guid BaselineSnapshotId {get;init;}
    public string BaselineSha256 {get;init;}="";
    public Guid TargetId {get;init;}
    public string TargetRevision {get;init;}="";
    public string Environment {get;init;}="";
    public string DatabaseKey {get;init;}="";
    public Guid ActorUserId {get;init;}
    public string Status {get;init;}="CaptureFailed";
    public string Fingerprint {get;init;}="";
    public string LiveSha256 {get;init;}="";
    public string EncryptedLiveJson {get;init;}="";
    public string FindingsJson {get;init;}="[]";
    public DateTime CreatedAtUtc {get;init;}=DateTime.UtcNow;
}
public sealed record DriftFinding(string ObjectKey,string Type,string Status,string Fingerprint);
public sealed class DriftDecision : IWorkspaceResource
{
    public Guid Id {get;init;}=Guid.NewGuid();
    public string? WorkspaceId {get;set;}
    public Guid ObservationId {get;init;}
    public Guid PolicyId {get;init;}
    public string PolicyRevision {get;init;}="";
    public Guid TargetId {get;init;}
    public string ObjectKey {get;init;}="";
    public string FindingFingerprint {get;init;}="";
    public string Kind {get;init;}="Acknowledge";
    public string Reason {get;init;}="";
    public Guid ActorUserId {get;init;}
    public Guid? RevokesId {get;init;}
    public DateTime CreatedAtUtc {get;init;}=DateTime.UtcNow;
    public DateTime ExpiresAtUtc {get;init;}
}
