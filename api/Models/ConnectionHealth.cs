namespace SqlDeploy.Api.Models;

public sealed class ConnectionHealth : IWorkspaceResource
{
    public Guid Id {get;init;}=Guid.NewGuid();
    public string? WorkspaceId {get;set;}
    public Guid ActorUserId {get;init;}
    public Guid TargetId {get;init;}
    public Guid ProfileId {get;init;}
    public string ProfileRevision {get;set;}="";
    public string TargetRevision {get;set;}="";
    public string Status {get;set;}="NeverProbed";
    public long DurationMs {get;set;}
    public DateTime CheckedAtUtc {get;set;}
}
