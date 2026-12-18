using SqlDeploy.Api.Services;

namespace SqlDeploy.Api.Models;

public sealed class ReleaseBundle : IWorkspaceResource
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public string? WorkspaceId { get; set; }
    public Guid? CreatedByUserId { get; init; }
    public DateTime CreatedAtUtc { get; init; } = DateTime.UtcNow;
    public Guid? ParentReleaseId { get; init; }
    public string Name { get; init; } = "";
    public string ContentJson { get; init; } = "{}";
    public string Sha256 { get; init; } = "";
}

public sealed record ReleaseParameter(string Name, string Type, bool Required = true, bool Identifier = false);
public sealed record ReleaseDependency(string Version, string[] Requires);
public sealed record ReleaseAssertion(string Id, string Phase, string Sql, string Kind, string Type = "NVarChar", string Operator = "Equal", string? Expected = null, int TimeoutSeconds = 30);
public sealed record ReleaseMigration(Migration Migration, string UpSha256, string DownSha256, MigrationFinding[] Findings, MigrationFinding[]? DownFindings = null);
public sealed record ReleaseDocument(int FormatVersion, ReleaseMigration[] Migrations, ReleaseParameter[] Parameters, ReleaseDependency[] Dependencies, ReleaseAssertion[] Assertions, string? SourceRevision, string[]? SelectedVersions = null, ReleasePrerequisite[]? Prerequisites = null, string[]? SchemaPreconditionKeys = null,
    [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] SchemaPrecondition[]? ExpectedSchema = null);
public sealed record FreezeReleaseRequest(string Name, string[]? Versions = null, string? SourceRevision = null,
    ReleaseParameter[]? Parameters = null, ReleaseDependency[]? Dependencies = null, ReleaseAssertion[]? Assertions = null, Guid? ParentReleaseId = null, ReleasePrerequisite[]? Prerequisites = null, string[]? SchemaPreconditionKeys = null,
    [property:System.Text.Json.Serialization.JsonIgnore(Condition=System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] SchemaPrecondition[]? ExpectedSchema = null);
