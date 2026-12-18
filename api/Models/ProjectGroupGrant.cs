namespace SqlDeploy.Api.Models;

public sealed class ProjectGroupGrant
{
    public Guid ProjectId {get;init;}
    public string GroupSid {get;init;}="";
    public string GroupName {get;set;}="";
    public WorkspacePermission Permissions {get;set;}=WorkspacePermission.View;
    public string Revision {get;set;}=Guid.NewGuid().ToString("N");
}
public sealed record EnvironmentActionGrant(Guid? UserId,string? GroupSid,WorkspacePermission Permissions);
