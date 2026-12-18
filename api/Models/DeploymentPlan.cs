using SqlDeploy.Api.Services;

namespace SqlDeploy.Api.Models;

public sealed class DeploymentPlan : IWorkspaceResource
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string? WorkspaceId { get; set; }
    public Guid? CreatedByUserId { get; init; }
    public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;
    public Guid ReleaseId { get; init; }
    public string ContentJson { get; init; } = "{}";
    public string Sha256 { get; init; } = "";
}
public sealed record PlanHistory(string Version, string Hash);
public sealed record PlanStep(string Version, string Direction, string SqlSha256, MigrationFinding[] Findings);
public sealed record PlanTarget(Guid TargetId, DatabaseIdentity Identity, PlanHistory[] History, string HistorySha256, PlanStep[] Steps,
    PreflightFinding[]? Preflight = null, SchemaPrecondition[]? SchemaPreconditions = null, ReleasePrerequisite[]? Prerequisites = null, DeployMode Mode = DeployMode.DryRunCompile,
    [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Environment = null);
public sealed record PlanDocument(int FormatVersion, Guid ReleaseId, string ReleaseSha256, DeployMode Mode, string? ToVersion,
    string[] Versions, ProfileBinding[] Profiles, PlanTarget[] Targets, BoundSqlParameter[] Parameters, Dictionary<string, string> Identifiers, string PolicyVersion = "default-v1", ReleaseAssertion[]? Assertions = null, PlanPolicy[]? Policies = null, ReviewedRollout? Rollout = null);
public sealed record CreatePlanRequest(Guid ReleaseId, DeployMode Mode, Guid[] TargetIds, string? ToVersion = null,
    Dictionary<Guid, Guid>? ProfileSelections = null, Dictionary<string, System.Text.Json.JsonElement>? Parameters = null, ReviewedRollout? Rollout = null);
