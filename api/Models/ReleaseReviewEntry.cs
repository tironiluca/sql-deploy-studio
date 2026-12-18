namespace SqlDeploy.Api.Models;

public sealed class ReleaseReviewEntry : IWorkspaceResource
{
    public long Id {get;init;}
    public string? WorkspaceId {get;set;}
    public Guid DeploymentId {get;init;}
    public Guid? ReleaseId {get;init;}
    public string? ReleaseSha256 {get;init;}
    public Guid? PlanId {get;init;}
    public string? PlanSha256 {get;init;}
    public Guid AuthorUserId {get;init;}
    public string AuthorName {get;init;}="";
    public Guid ClientMutationId {get;init;}
    public string RequestSha256 {get;init;}="";
    public string Kind {get;init;}="Comment";
    public string Body {get;init;}="";
    public string? Decision {get;init;}
    public string? TicketUrl {get;init;}
    public DateTime CreatedAtUtc {get;init;}=DateTime.UtcNow;
}
public sealed record AddReleaseReview(Guid ClientMutationId,string Kind,string Body,string? ReleaseSha256,string? PlanSha256,string? Decision=null,string? TicketUrl=null);
