namespace SqlDeploy.Api.Models;

public sealed class EnvironmentPolicy : IWorkspaceResource
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string? WorkspaceId { get; set; }
    public string Environment { get; init; } = "";
    public string Revision { get; set; } = "";
    public string ContentJson { get; set; } = "{}";
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}
public sealed record PolicyInterval(DateTimeOffset StartUtc,DateTimeOffset EndUtc);
public sealed record PolicyException(string Id,Guid ReleaseId,DateTimeOffset ExpiresAtUtc,string Reason,string[] Waive);
public sealed record PolicyRules(int ApprovalsRequired=1,int ApprovalExpiryMinutes=1440,string[]? ApproverGroups=null,
    bool IndependentApprover=false,bool RequirePrechecks=false,bool RequirePostchecks=false,string MaximumRisk="Any",
    PolicyInterval[]? MaintenanceWindows=null,PolicyInterval[]? Freezes=null,PolicyException[]? Exceptions=null,string[]? RequiredAssertions=null,
    [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] EnvironmentActionGrant[]? ActionGrants=null);
public sealed record PlanPolicy(string Environment,string Revision,PolicyRules Rules,PolicyException? Exception=null);

public sealed class DeploymentApproval
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid DeploymentId { get; init; }
    public Guid UserId { get; init; }
    public string UserName { get; init; } = "";
    public string PlanSha256 { get; init; } = "";
    public string PolicyVersion { get; init; } = "";
    public string EnvironmentsJson { get; init; } = "[]";
    public DateTime ApprovedAtUtc { get; init; } = DateTime.UtcNow;
    public DateTime ExpiresAtUtc { get; init; }
}
