namespace SqlDeploy.Api.Models;

public interface IWorkspaceResource { string? WorkspaceId { get; set; } }

[Flags]
public enum WorkspacePermission
{
    View = 1, Query = 2, Deploy = 4, Approve = 8, ManageConnections = 16, ManageMembers = 32,
    All = View | Query | Deploy | Approve | ManageConnections | ManageMembers
}

public sealed class AppUser
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string IdentityKey { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public bool Disabled { get; set; }
    public bool LegacyAdministrator { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class Project
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class ProjectMembership
{
    public Guid ProjectId { get; set; }
    public Guid UserId { get; set; }
    public WorkspacePermission Permissions { get; set; } = WorkspacePermission.View;
}

public sealed class ConnectionProfile : IWorkspaceResource
{
    public string? Server { get; set; }
    public string? Database { get; set; }
    public string? HeaderColor { get; set; }
    public string? ServerAlias { get; set; }
    public DateTime? LastSuccessfulTestAtUtc { get; set; }
    public DateTime? RotatedAtUtc { get; set; }
    public DateTime? ExpiresAtUtc { get; set; }
    public Guid Id { get; set; } = Guid.NewGuid();
    public string? WorkspaceId { get; set; }
    public Guid TargetId { get; set; }
    public Guid? OwnerUserId { get; set; }
    public string Name { get; set; } = "Default";
    public string Purpose { get; set; } = "ReadWrite";
    public string EncryptedSecret { get; set; } = "";
    public bool IsService { get; set; }
    public bool AllowBackgroundUse { get; set; }
    public bool Disabled { get; set; }
    public string Revision { get; set; } = Guid.NewGuid().ToString("N");
}

public sealed class UserPreference
{
    public Guid UserId { get; set; }
    public string Key { get; set; } = "";
    public string Json { get; set; } = "{}";
    public string Revision { get; set; } = Guid.NewGuid().ToString("N");
}

public sealed class SavedQuery : IWorkspaceResource
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string? WorkspaceId { get; set; }
    public string Name { get; set; } = "";
    public string Sql { get; set; } = "";
    public string Kind { get; set; } = "Query";
    [System.Text.Json.Serialization.JsonIgnore]
    public string ParametersJson { get; set; } = "[]";
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public ReleaseParameter[] Parameters {
        get => System.Text.Json.JsonSerializer.Deserialize<ReleaseParameter[]>(ParametersJson) ?? [];
        set => ParametersJson = System.Text.Json.JsonSerializer.Serialize(value);
    }
    public string Revision { get; set; } = Guid.NewGuid().ToString("N");
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class QueryHistoryEntry : IWorkspaceResource
{
    [System.Text.Json.Serialization.JsonIgnore]
    public string ParametersJson { get; set; } = "[]";
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public ReleaseParameter[] Parameters {
        get => System.Text.Json.JsonSerializer.Deserialize<ReleaseParameter[]>(ParametersJson) ?? [];
        set => ParametersJson = System.Text.Json.JsonSerializer.Serialize(value);
    }
    public string ProfileBindingsJson { get; set; } = "[]";
    public Guid Id { get; set; } = Guid.NewGuid();
    public string? WorkspaceId { get; set; }
    public Guid OwnerUserId { get; set; }
    public string Sql { get; set; } = "";
    public string TargetIdsJson { get; set; } = "[]";
    public int FailedTargets { get; set; }
    public DateTime ExecutedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class AuditEvent : IWorkspaceResource
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string? WorkspaceId { get; set; }
    public Guid? ActorUserId { get; set; }
    public string Action { get; set; } = "";
    public string ResourceType { get; set; } = "";
    public string ResourceId { get; set; } = "";
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed record ProfileBinding(Guid TargetId, Guid ProfileId, string Revision, string TargetRevision, Services.ConnectionContext? Context = null);
public sealed class RepositoryCredential : IWorkspaceResource
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string? WorkspaceId { get; set; }
    public Guid? OwnerUserId { get; set; }
    public string RepositoryUrl { get; set; } = "";
    public string EncryptedSecret { get; set; } = "";
    public bool IsService { get; set; }
    public bool AllowBackgroundUse { get; set; }
    public bool Disabled { get; set; }
    public string Revision { get; set; } = Guid.NewGuid().ToString("N");
}
public sealed record WorkspaceView(string Id, string Name, WorkspacePermission Permissions);
public sealed record WorkspaceSession(Guid UserId, string Name, string WorkspaceId, bool IsAdministrator, WorkspaceView[] Workspaces,
    bool CanMigrateLegacy = false, bool LegacyImported = false, bool LegacyDestroyed = false, bool DirectorySharingAvailable = true, bool BrowserSession = false);

public sealed class LegacyWorkspaceState
{
    public string Id { get; set; } = "legacy";
    public Guid ImportedByUserId { get; set; }
    public DateTime ImportedAtUtc { get; set; }
    public DateTime? DestroyedAtUtc { get; set; }
}
