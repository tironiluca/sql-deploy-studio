using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Authorization;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;

namespace SqlDeploy.Api.Controllers;

[ApiController, Route("api/workspace")]
public sealed class WorkspaceController(AppDbContext db, WorkspaceAccess access, CryptoService crypto,
    IDbContextFactory<AppDbContext> factory) : ControllerBase
{
    [HttpGet("session")]
    public IActionResult Session() => Ok(new WorkspaceSession(access.UserId, User.Identity?.Name ?? "", access.WorkspaceId,
        access.IsAdministrator, access.Workspaces, access.CanMigrateLegacy, access.LegacyImported, access.LegacyDestroyed, !StandaloneSession.IsOwner(User) && !BrowserSignIn.IsBrowser(User), BrowserSignIn.IsBrowser(User)));

    [HttpPost("legacy/import")]
    public IActionResult ImportLegacy([FromServices] LegacyWorkspaceService legacy)
    {
        if (!access.CanMigrateLegacy || access.WorkspaceId != "user:" + access.UserId) return Forbid();
        try { legacy.Import(access.UserId); return NoContent(); }
        catch (InvalidOperationException ex) { return Conflict(new { message = ex.Message }); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return Conflict(new { message = "Legacy migration files could not be copied. Check file access and retry." }); }
    }

    [HttpDelete("legacy")]
    public IActionResult DestroyLegacy([FromServices] LegacyWorkspaceService legacy)
    {
        if (!access.CanMigrateLegacy || access.WorkspaceId != "user:" + access.UserId) return Forbid();
        try { legacy.Destroy(access.UserId); return NoContent(); }
        catch (InvalidOperationException ex) { return Conflict(new { message = ex.Message }); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { return Conflict(new { message = "Legacy migration files could not be removed. Check file access and retry." }); }
    }

    public sealed record InitialProjectAccess(string Kind, string Principal, string Role);
    public sealed record NewProject(string Name, InitialProjectAccess? InitialAccess = null);
    [HttpPost("projects")]
    public async Task<IActionResult> CreateProject(NewProject request, [FromServices] IWindowsGroupDirectory directory, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Length > 100)
            return BadRequest(new { message = "Use a project name of 1 to 100 characters." });
        if (User.Identity?.AuthenticationType == AutomationAccess.Scheme) return Forbid();

        var project = new Project { Name = request.Name.Trim() };
        var workspaceId = "project:" + project.Id;
        // The entire new workspace and its first grants are saved together. No writes
        // are made to the selected workspace or to users' personal resources.
        await using var system = await factory.CreateDbContextAsync(ct);
        ProjectMembership? colleague = null;
        ProjectGroupGrant? group = null;
        if (request.InitialAccess is { } grant)
        {
            if (StandaloneSession.IsOwner(User) || BrowserSignIn.IsBrowser(User))
                return BadRequest(new { message = "Active Directory sharing requires shared Windows hosting." });
            if (string.IsNullOrWhiteSpace(grant.Principal) || grant.Principal.Length > 256 ||
                string.IsNullOrWhiteSpace(grant.Role) || !ProjectAuthorization.Roles.TryGetValue(grant.Role, out var permissions))
                return BadRequest(new { message = "Choose a Windows account or security group and a supported project role." });
            var principal = grant.Principal.Trim();
            if (grant.Kind == "account")
            {
                var parts = principal.Split('\\');
                if (parts.Length != 2 || parts.Any(string.IsNullOrWhiteSpace))
                    return BadRequest(new { message = "Enter the colleague's Windows sign-in as DOMAIN\\username." });
                var name = principal.ToUpperInvariant();
                var users = await system.Users.AsNoTracking().Where(u => !u.Disabled && !u.IdentityKey.StartsWith("oidc:") && u.DisplayName.ToUpper() == name)
                    .Take(2).ToListAsync(ct);
                if (users.Count != 1 || AutomationAccess.IsService(users[0]) || users[0].Id == access.UserId)
                    return BadRequest(new { message = "Choose a different, enabled Windows account that has signed in to SQL Deploy Studio once." });
                colleague = new ProjectMembership { ProjectId = project.Id, UserId = users[0].Id, Permissions = permissions };
            }
            else if (grant.Kind == "group")
            {
                string sid;
                try { sid = await directory.ResolveGroupSidAsync(principal, ct); }
                catch (InvalidOperationException ex) { return BadRequest(new { message = ex.Message }); }
                if (!WindowsGroupDirectory.IsSid(sid))
                    return BadRequest(new { message = "The directory did not return a security-group SID." });
                group = new ProjectGroupGrant { ProjectId = project.Id, GroupSid = sid, GroupName = principal, Permissions = permissions };
            }
            else return BadRequest(new { message = "Choose whether to share with a Windows account or an AD security group." });
        }

        system.Projects.Add(project);
        system.ProjectMemberships.Add(new ProjectMembership { ProjectId = project.Id, UserId = access.UserId, Permissions = WorkspacePermission.All });
        system.AuditEvents.Add(new AuditEvent { WorkspaceId = workspaceId, Action = "CreateProject", ResourceType = "Project", ResourceId = project.Id.ToString(), ActorUserId = access.UserId });
        if (colleague is not null)
        {
            system.ProjectMemberships.Add(colleague);
            system.AuditEvents.Add(new AuditEvent { WorkspaceId = workspaceId, Action = "SetMembership", ResourceType = "User", ResourceId = colleague.UserId.ToString(), ActorUserId = access.UserId });
        }
        if (group is not null)
        {
            system.ProjectGroupGrants.Add(group);
            system.AuditEvents.Add(new AuditEvent { WorkspaceId = workspaceId, Action = "MapProjectWindowsGroup", ResourceType = "ProjectGroup", ResourceId = project.Id + ":" + group.GroupSid, ActorUserId = access.UserId });
        }
        await system.SaveChangesAsync(ct);
        return Ok(new { project.Id, project.Name, workspaceId });
    }

    private Guid? ProjectId => access.WorkspaceId.StartsWith("project:") && Guid.TryParse(access.WorkspaceId[8..], out var id) ? id : null;
    [HttpGet("projects")]
    public async Task<IActionResult> Projects() => !access.IsAdministrator ? Forbid()
        : Ok(await db.Projects.AsNoTracking().Select(p => new { p.Id, p.Name }).OrderBy(p => p.Name).ToListAsync());
    private bool CanManageMembers => ProjectId.HasValue && access.Permissions.HasFlag(WorkspacePermission.ManageMembers);
    [HttpGet("members")]
    public async Task<IActionResult> Members()
    {
        if (!CanManageMembers) return Forbid();
        return Ok(await (from membership in db.ProjectMemberships join user in db.Users on membership.UserId equals user.Id
            where membership.ProjectId == ProjectId!.Value
            select new { user.Id, name = user.DisplayName, membership.Permissions, user.Disabled }).ToArrayAsync());
    }

    public sealed record MemberRequest(string UserName, string Role);
    [HttpPut("members")]
    public async Task<IActionResult> SetMember(MemberRequest request)
    {
        if (!CanManageMembers) return Forbid();
        var roles = ProjectAuthorization.Roles;
        if (!roles.TryGetValue(request.Role, out var permissions)) return BadRequest(new { message = "Choose a supported project role." });
        var name = request.UserName.Trim().ToUpperInvariant();
        AppUser? user;
        if (BrowserSignIn.IsBrowser(User))
        {
            if (!Guid.TryParse(name, out var id)) return BadRequest(new { message = "Enter the member's SQL Deploy user ID." });
            user = await db.Users.SingleOrDefaultAsync(u => u.Id == id && u.IdentityKey.StartsWith("oidc:") && !u.Disabled);
        }
        else user = await db.Users.SingleOrDefaultAsync(u => u.DisplayName.ToUpper() == name && !u.Disabled && !u.IdentityKey.StartsWith("oidc:"));
        if (user is null) return BadRequest(new { message = "The user must sign in once before being added to a project." });
        if(AutomationAccess.IsService(user))return BadRequest(new{message="Manage this account through CI service identities; its scope cannot be promoted through project roles."});
        await using var transaction = await db.Database.BeginTransactionAsync();
        var membership = await db.ProjectMemberships.FindAsync(ProjectId!.Value, user.Id);
        if (membership?.Permissions.HasFlag(WorkspacePermission.ManageMembers) == true && !permissions.HasFlag(WorkspacePermission.ManageMembers)
            && await db.ProjectMemberships.CountAsync(m => m.ProjectId == ProjectId.Value && (m.Permissions & WorkspacePermission.ManageMembers) != 0) <= 1)
            return Conflict(new { message = "Keep at least one project administrator." });
        if (membership is null) { membership = new ProjectMembership { ProjectId = ProjectId.Value, UserId = user.Id }; db.ProjectMemberships.Add(membership); }
        membership.Permissions = permissions;
        db.AuditEvents.Add(new AuditEvent { Action = "SetMembership", ResourceType = "User", ResourceId = user.Id.ToString(), ActorUserId = access.UserId });
        await db.SaveChangesAsync(); await transaction.CommitAsync();
        return NoContent();
    }

    [HttpDelete("members/{userId:guid}")]
    public async Task<IActionResult> RemoveMember(Guid userId, [FromQuery] Guid? reviewId=null, [FromQuery] string? fingerprint=null)
    {
        if (!CanManageMembers) return Forbid();
        if(reviewId is null || string.IsNullOrWhiteSpace(fingerprint))return Conflict(new{message="Review affected resources and jobs at /api/ownership/preview before removing membership."});
        try {await new OwnershipService(factory).ApplyAsync(access,reviewId.Value,fingerprint,"RemoveMember",userId);return NoContent();}
        catch(InvalidOperationException ex){return Conflict(new{message=ex.Message});}
    }

    [HttpGet("profiles/{targetId:guid}")]
    public async Task<IActionResult> Profiles(Guid targetId)
    {
        if (!await db.Targets.AnyAsync(t => t.Id == targetId)) return NotFound();
        return Ok(await db.ConnectionProfiles.Where(p => p.TargetId == targetId).Select(p => new {
            p.Id, p.Name, p.Purpose, p.IsService, p.AllowBackgroundUse, p.Disabled, p.Revision, p.OwnerUserId,
            p.Server, p.Database, p.HeaderColor, p.ServerAlias, p.LastSuccessfulTestAtUtc, p.RotatedAtUtc, p.ExpiresAtUtc }).ToListAsync());
    }

    public sealed record ProfileRequest(string Name, string Purpose, string? ConnectionString, bool IsService,
        bool AllowBackgroundUse, bool Disabled, string? Revision = null, Guid? Id = null, string? HeaderColor = null, DateTime? ExpiresAtUtc = null, string? ServerAlias = null);
    [HttpPut("profiles/{targetId:guid}")]
    public async Task<IActionResult> SaveProfile(Guid targetId, ProfileRequest request)
    {
        if (!ConnectionMetadata.ValidColor(request.HeaderColor)) return BadRequest(new { message = "Use a six-digit hex header color." });
        if (!ConnectionMetadata.ValidServerAlias(request.ServerAlias)) return BadRequest(new { message = "Use a server name of 100 characters or fewer, without control characters." });
        var target = await db.Targets.SingleOrDefaultAsync(t => t.Id == targetId);
        if (target is null) return NotFound();
        if (!access.Permissions.HasFlag(WorkspacePermission.Query)) return Forbid();
        if (target.Engine != DatabaseEngines.SqlServer && request.AllowBackgroundUse)
            return BadRequest(new { message = "Background use requires SQL Server." });
        if (!TargetConnections.Valid(target.Engine, request.ConnectionString)) return BadRequest(new { message = TargetConnections.InvalidSettings });
        if (request.IsService && (!ProjectId.HasValue && access.WorkspaceId != "legacy" || !access.Permissions.HasFlag(WorkspacePermission.ManageConnections))) return Forbid();
        if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Length > 100 || request.Purpose is not ("ReadOnly" or "ReadWrite"))
            return BadRequest(new { message = "Choose a name and a supported credential purpose." });
        var profile = request.Id.HasValue ? await db.ConnectionProfiles.SingleOrDefaultAsync(p => p.Id == request.Id && p.TargetId == targetId) : null;
        if (request.Id.HasValue && profile is null) return NotFound();
        if (profile is not null && (profile.Revision != request.Revision || profile.IsService != request.IsService)) return Conflict(new { message = "The credential profile changed. Refresh it." });
        if (profile is not null && !profile.IsService && profile.OwnerUserId != access.UserId) return NotFound();
        if (profile is null)
        {
            if (string.IsNullOrWhiteSpace(request.ConnectionString)) return BadRequest(new { message = "A connection string is required for a new credential profile." });
            profile = new ConnectionProfile { TargetId = targetId, OwnerUserId = request.IsService ? null : access.UserId, IsService = request.IsService };
            db.ConnectionProfiles.Add(profile);
        }
        if (!string.IsNullOrWhiteSpace(request.ConnectionString)) {
            profile.EncryptedSecret = crypto.Encrypt(request.ConnectionString);
            profile.RotatedAtUtc = DateTime.UtcNow; profile.LastSuccessfulTestAtUtc = null;
        }
        profile.ExpiresAtUtc = request.ExpiresAtUtc?.ToUniversalTime();
        var endpoint = TargetConnections.Endpoint(target.Engine, crypto.Decrypt(profile.EncryptedSecret));
        profile.Server = endpoint.Server; profile.Database = endpoint.Database;
        if (request.HeaderColor is not null) profile.HeaderColor = ConnectionMetadata.Color(request.HeaderColor);
        if (request.ServerAlias is not null) profile.ServerAlias = ConnectionMetadata.ServerAlias(request.ServerAlias);
        profile.Name = request.Name.Trim(); profile.Purpose = request.Purpose; profile.AllowBackgroundUse = request.AllowBackgroundUse;
        profile.Disabled = request.Disabled; profile.Revision = Guid.NewGuid().ToString("N");
        await db.SaveChangesAsync();
        return Ok(new { profile.Id, profile.Revision });
    }

    public sealed record ShareRequest(Guid ProjectId, string Revision);
    [HttpPost("connections/{targetId:guid}/share")]
    public async Task<IActionResult> Share(Guid targetId, ShareRequest request)
    {
        if (access.WorkspaceId != "user:" + access.UserId) return Forbid();
        var outcome = await ShareConnection(targetId, request.ProjectId, request.Revision);
        return outcome.Status switch
        {
            ShareStatus.Shared => Ok(new { workspaceId = "project:" + request.ProjectId }),
            ShareStatus.Forbidden => Forbid(),
            ShareStatus.NotFound => NotFound(),
            _ => Conflict(new { message = outcome.Message })
        };
    }

    public const int MaxBulkShare = 100;
    public sealed record ShareItem(Guid TargetId, string Revision);
    public sealed record BulkShareRequest(Guid ProjectId, List<ShareItem> Connections);
    public sealed record ShareItemResult(Guid TargetId, bool Shared, string? Message);
    // Each connection moves in its own transaction, so one that cannot move (changed, or still in use) does not hold back the rest.
    [HttpPost("connections/share")]
    public async Task<IActionResult> ShareMany(BulkShareRequest request)
    {
        if (access.WorkspaceId != "user:" + access.UserId) return Forbid();
        var items = (request.Connections ?? []).DistinctBy(c => c.TargetId).ToList();
        if (items.Count is 0 or > MaxBulkShare) return BadRequest(new { message = $"Choose between 1 and {MaxBulkShare} connections to share." });
        if (!await CanManageConnectionsIn(request.ProjectId)) return Forbid();
        var results = new List<ShareItemResult>(items.Count);
        foreach (var item in items)
        {
            var outcome = await ShareConnection(item.TargetId, request.ProjectId, item.Revision);
            results.Add(new ShareItemResult(item.TargetId, outcome.Status == ShareStatus.Shared, outcome.Status switch
            {
                ShareStatus.Shared => null,
                ShareStatus.NotFound => "The connection no longer exists. Refresh the list.",
                ShareStatus.Forbidden => "You cannot manage connections in that project.",
                _ => outcome.Message
            }));
        }
        return Ok(new { workspaceId = "project:" + request.ProjectId, results });
    }

    private enum ShareStatus { Shared, Forbidden, NotFound, Conflict }

    public sealed record DuplicateItemResult(Guid TargetId, Guid? CopyId, string? Message);
    [HttpPost("connections/{targetId:guid}/duplicate")]
    public async Task<IActionResult> Duplicate(Guid targetId, ShareRequest request)
    {
        if (access.WorkspaceId != "user:" + access.UserId || !await CanManageConnectionsIn(request.ProjectId)) return Forbid();
        var result = await DuplicateConnection(targetId, request.ProjectId, request.Revision);
        return result.CopyId.HasValue ? Ok(result) : Conflict(new { message = result.Message });
    }

    [HttpPost("connections/duplicate")]
    public async Task<IActionResult> DuplicateMany(BulkShareRequest request)
    {
        if (access.WorkspaceId != "user:" + access.UserId) return Forbid();
        if (request.Connections is null || request.Connections.Count is 0 or > MaxBulkShare || request.Connections.Any(c => c is null || string.IsNullOrWhiteSpace(c.Revision)))
            return BadRequest(new { message = $"Choose between 1 and {MaxBulkShare} connections with their revisions." });
        if (!await CanManageConnectionsIn(request.ProjectId)) return Forbid();
        var results = new List<DuplicateItemResult>();
        foreach (var item in request.Connections.DistinctBy(c => c.TargetId))
            results.Add(await DuplicateConnection(item.TargetId, request.ProjectId, item.Revision));
        return Ok(new { workspaceId = "project:" + request.ProjectId, results });
    }

    private async Task<DuplicateItemResult> DuplicateConnection(Guid targetId, Guid projectId, string revision)
    {
        // This is an explicit cross-workspace copy. Query both ownership and
        // membership here rather than accepting arbitrary source workspace IDs.
        await using var system = await factory.CreateDbContextAsync();
        await using var transaction = await system.Database.BeginTransactionAsync();
        var user=await system.Users.SingleOrDefaultAsync(u=>u.Id==access.UserId && !u.Disabled);
        if (user is null || !(await ProjectAuthorization.PermissionsAsync(system,projectId,user)).HasFlag(WorkspacePermission.ManageConnections))
            return new(targetId, null, "You cannot manage connections in that project.");
        var original = await system.Targets.AsNoTracking().SingleOrDefaultAsync(t => t.Id == targetId && t.WorkspaceId == "user:" + access.UserId);
        if (original is null) return new(targetId, null, "The personal connection no longer exists. Refresh the list.");
        if (original.Revision != revision) return new(targetId, null, "The connection changed. Refresh it before duplicating.");
        var destination = "project:" + projectId;
        if(!await ProjectAuthorization.EnvironmentAllowedAsync(system,destination,user,original.Environment,WorkspacePermission.ManageConnections))return new(targetId,null,"Connection management is not granted in the destination environment.");
        var copy = new Target { WorkspaceId = destination, Engine = original.Engine, Name = original.Name, Folder = original.Folder,
            Environment = original.Environment, Description = original.Description, Tags = original.Tags.ToArray() };
        system.Targets.Add(copy);
        var profiles = await system.ConnectionProfiles.AsNoTracking().Where(p => p.TargetId == targetId && p.WorkspaceId == original.WorkspaceId
            && p.OwnerUserId == access.UserId && !p.IsService).ToListAsync();
        foreach (var profile in profiles)
            system.ConnectionProfiles.Add(new ConnectionProfile { WorkspaceId = destination, TargetId = copy.Id, OwnerUserId = access.UserId,
                Name = profile.Name, Purpose = profile.Purpose, EncryptedSecret = profile.EncryptedSecret, Disabled = profile.Disabled,
                Server = profile.Server, Database = profile.Database, HeaderColor = profile.HeaderColor, ServerAlias = profile.ServerAlias, RotatedAtUtc = profile.RotatedAtUtc, ExpiresAtUtc = profile.ExpiresAtUtc,
                IsService = false, AllowBackgroundUse = false });
        system.AuditEvents.AddRange(new AuditEvent { WorkspaceId = original.WorkspaceId, ActorUserId = access.UserId,
                Action = "DuplicateConnection", ResourceType = "Target", ResourceId = targetId.ToString() },
            new AuditEvent { WorkspaceId = destination, ActorUserId = access.UserId,
                Action = "ReceiveConnectionCopy", ResourceType = "Target", ResourceId = copy.Id.ToString() });
        await system.SaveChangesAsync(); await transaction.CommitAsync();
        return new(targetId, copy.Id, null);
    }

    private readonly record struct ShareOutcome(ShareStatus Status, string? Message = null);

    private async Task<bool> CanManageConnectionsIn(Guid projectId)
    {
        await using var system = await factory.CreateDbContextAsync();
        var user=await system.Users.AsNoTracking().SingleOrDefaultAsync(u=>u.Id==access.UserId && !u.Disabled);
        return user is not null && (await ProjectAuthorization.PermissionsAsync(system,projectId,user)).HasFlag(WorkspacePermission.ManageConnections);
    }

    private async Task<ShareOutcome> ShareConnection(Guid targetId, Guid projectId, string revision)
    {
        var target = await db.Targets.AsNoTracking().SingleOrDefaultAsync(t => t.Id == targetId);
        if (target is null) return new(ShareStatus.NotFound);
        if (target.Revision != revision) return new(ShareStatus.Conflict, "The connection changed. Refresh it.");
        if(await db.CloneJobs.AnyAsync(j=>j.ActiveDestinationKey!=null && (j.DestinationTargetId==targetId || (j.Status=="Queued" || j.Status=="Running") && j.SourceTargetId==targetId)))return new(ShareStatus.Conflict,"Finish sandbox copying and cleanup before sharing this connection.");
        if((await db.DriftPolicies.AsNoTracking().Where(p=>p.Enabled).ToArrayAsync()).Any(p=>DriftPolicies.Read(p).TargetIds.Contains(targetId)))return new(ShareStatus.Conflict,"Update or disable drift policies before sharing their connection.");
        if (await db.Deployments.AnyAsync(d => d.TargetIds.Contains(targetId) && (d.Status == "PendingApproval" || d.Status == "Blocked" || d.Status == "Observing" || d.Status == "AwaitingRelease" || d.Status == "Scheduled" || d.Status == "Queued" || d.Status == "Running" || d.Status == "NeedsReconciliation" || d.ReconciledAtUtc == null && (d.Status == "PartiallyApplied" || d.Status == "RollbackFailed")))
            || await db.SchemaPollingTasks.AnyAsync(t => t.TargetId == targetId))
            return new(ShareStatus.Conflict, "Finish outstanding deployments and remove Git Sync tasks before sharing this connection.");
        if (!await CanManageConnectionsIn(projectId)) return new(ShareStatus.Forbidden);
        await using var system = await factory.CreateDbContextAsync();
        await using var transaction = await system.Database.BeginTransactionAsync();
        var destination = "project:" + projectId;
        var actor=await system.Users.AsNoTracking().SingleAsync(u=>u.Id==access.UserId);
        if(!await ProjectAuthorization.EnvironmentAllowedAsync(system,destination,actor,target.Environment,WorkspacePermission.ManageConnections))return new(ShareStatus.Forbidden);
        var nextRevision = Guid.NewGuid().ToString("N");
        var changed = await system.Targets.Where(t => t.Id == targetId && t.WorkspaceId == access.WorkspaceId && t.Revision == revision)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.WorkspaceId, destination).SetProperty(t => t.Revision, nextRevision));
        if (changed != 1) return new(ShareStatus.Conflict, "The connection changed. Refresh it.");
        await system.ConnectionProfiles.Where(p => p.TargetId == targetId && p.WorkspaceId == access.WorkspaceId)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.WorkspaceId, destination));
        system.AuditEvents.AddRange(new AuditEvent { WorkspaceId = access.WorkspaceId, ActorUserId = access.UserId, Action = "ShareConnection", ResourceType = "Target", ResourceId = targetId.ToString() },
            new AuditEvent { WorkspaceId = destination, ActorUserId = access.UserId, Action = "ReceiveConnection", ResourceType = "Target", ResourceId = targetId.ToString() });
        await system.SaveChangesAsync(); await transaction.CommitAsync();
        return new(ShareStatus.Shared);
    }

    [HttpGet("audit")]
    public async Task<IActionResult> Audit() => !access.Permissions.HasFlag(WorkspacePermission.ManageMembers) && !access.WorkspaceId.StartsWith("user:")
        ? Forbid() : Ok(await db.AuditEvents.AsNoTracking().OrderByDescending(e => e.CreatedAtUtc).Take(200).ToListAsync());

    [HttpGet("repository-credentials")]
    public async Task<IActionResult> RepositoryCredentials() => Ok(await db.RepositoryCredentials.AsNoTracking()
        .Select(p => new { p.Id, p.RepositoryUrl, p.OwnerUserId, p.IsService, p.AllowBackgroundUse, p.Disabled, p.Revision }).ToListAsync());

    public sealed record RepositoryCredentialRequest(string RepositoryUrl, string? PersonalAccessToken, bool IsService,
        bool AllowBackgroundUse, bool Disabled, Guid? Id = null, string? Revision = null);
    [HttpPut("repository-credentials")]
    public async Task<IActionResult> SaveRepositoryCredential(RepositoryCredentialRequest request)
    {
        if (!access.Permissions.HasFlag(WorkspacePermission.Query)) return Forbid();
        if (request.IsService && (!access.Permissions.HasFlag(WorkspacePermission.ManageConnections) || access.WorkspaceId.StartsWith("user:"))) return Forbid();
        string url;
        try { url = GitRepositoryValidation.NormalizeHttpsUrl(request.RepositoryUrl.Trim()); }
        catch (InvalidOperationException ex) { return BadRequest(new { message = ex.Message }); }
        var profile = request.Id.HasValue ? await db.RepositoryCredentials.SingleOrDefaultAsync(p => p.Id == request.Id) : null;
        if (request.Id.HasValue && profile is null) return NotFound();
        if (profile is not null && (profile.Revision != request.Revision || profile.IsService != request.IsService)) return Conflict();
        if (profile is null) {
            if (string.IsNullOrWhiteSpace(request.PersonalAccessToken)) return BadRequest(new { message = "Enter a token for a new credential." });
            profile = new RepositoryCredential { OwnerUserId = request.IsService ? null : access.UserId, IsService = request.IsService };
            db.RepositoryCredentials.Add(profile);
        } else if (new Uri(profile.RepositoryUrl).AbsoluteUri != new Uri(url).AbsoluteUri && string.IsNullOrWhiteSpace(request.PersonalAccessToken))
            return BadRequest(new { message = "Enter a new token when changing its repository URL." });
        if (!string.IsNullOrWhiteSpace(request.PersonalAccessToken)) profile.EncryptedSecret = crypto.Encrypt(request.PersonalAccessToken);
        profile.RepositoryUrl = url; profile.AllowBackgroundUse = request.AllowBackgroundUse; profile.Disabled = request.Disabled;
        profile.Revision = Guid.NewGuid().ToString("N");
        await db.SaveChangesAsync(); return Ok(new { profile.Id, profile.Revision });
    }

    [HttpGet("users")]
    public async Task<IActionResult> Users() => !access.IsAdministrator ? Forbid()
        : Ok(await db.Users.AsNoTracking().Select(u => new { u.Id, u.DisplayName, u.Disabled }).OrderBy(u => u.DisplayName).ToListAsync());

    public sealed record UserStateRequest(bool Disabled, Guid? ReviewId=null, string? Fingerprint=null);
    [HttpPut("users/{id:guid}/state")]
    public async Task<IActionResult> UserState(Guid id, UserStateRequest request)
    {
        if (!access.IsAdministrator || id == access.UserId) return Forbid();
        if(request.Disabled) {
            if(request.ReviewId is null || string.IsNullOrWhiteSpace(request.Fingerprint))return Conflict(new{message="Review affected resources and jobs at /api/ownership/preview before disabling this account."});
            try {await new OwnershipService(factory).ApplyAsync(access,request.ReviewId.Value,request.Fingerprint,"OffboardUser",id);return NoContent();}
            catch(InvalidOperationException ex){return Conflict(new{message=ex.Message});}
        }
        await using var system = await factory.CreateDbContextAsync();
        await using var transaction = await system.Database.BeginTransactionAsync();
        var user = await system.Users.SingleOrDefaultAsync(u => u.Id == id);
        if (user is null) return NotFound();
        user.Disabled = request.Disabled;
        system.AuditEvents.Add(new AuditEvent { WorkspaceId = access.LegacyImported ? "user:" + access.UserId : "legacy", ActorUserId = access.UserId, Action = request.Disabled ? "DisableUser" : "EnableUser", ResourceType = "User", ResourceId = id.ToString() });
        await system.SaveChangesAsync(); await transaction.CommitAsync(); return NoContent();
    }

    public sealed record AssignLegacyRequest(string WorkspaceId, string Revision);
    [HttpPost("legacy/connections/{targetId:guid}/assign")]
    public async Task<IActionResult> AssignLegacy(Guid targetId, AssignLegacyRequest request)
    {
        if (!access.IsAdministrator || access.WorkspaceId != "legacy") return Forbid();
        var target = await db.Targets.AsNoTracking().SingleOrDefaultAsync(t => t.Id == targetId);
        if (target is null) return NotFound();
        if (target.Revision != request.Revision) return Conflict();
        await using var system = await factory.CreateDbContextAsync();
        Guid? owner = null;
        if (request.WorkspaceId.StartsWith("user:") && Guid.TryParse(request.WorkspaceId[5..], out var userId)
            && await system.Users.AnyAsync(u => u.Id == userId && !u.Disabled)) owner = userId;
        else if (!(request.WorkspaceId.StartsWith("project:") && Guid.TryParse(request.WorkspaceId[8..], out var projectId)
            && await system.Projects.AnyAsync(p => p.Id == projectId))) return BadRequest(new { message = "Choose an existing user or project workspace." });
        if (await db.SchemaPollingTasks.AnyAsync(t => t.TargetId == targetId)
            || await db.Deployments.AnyAsync(d => d.TargetIds.Contains(targetId) && (d.Status == "PendingApproval" || d.Status == "Blocked" || d.Status == "Observing" || d.Status == "AwaitingRelease" || d.Status == "Scheduled" || d.Status == "Queued" || d.Status == "Running" || d.Status == "NeedsReconciliation" || d.ReconciledAtUtc == null && (d.Status == "PartiallyApplied" || d.Status == "RollbackFailed"))))
            return Conflict(new { message = "Resolve outstanding deployments and Git Sync tasks before assigning this connection." });
        await using var transaction = await system.Database.BeginTransactionAsync();
        var nextRevision = Guid.NewGuid().ToString("N");
        var changed = await system.Targets.Where(t => t.Id == targetId && t.WorkspaceId == "legacy" && t.Revision == request.Revision)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.WorkspaceId, request.WorkspaceId).SetProperty(t => t.Revision, nextRevision));
        if (changed != 1) return Conflict();
        await system.ConnectionProfiles.Where(p => p.TargetId == targetId).ExecuteUpdateAsync(s => s
            .SetProperty(p => p.WorkspaceId, request.WorkspaceId).SetProperty(p => p.OwnerUserId, owner)
            .SetProperty(p => p.IsService, owner == null).SetProperty(p => p.AllowBackgroundUse, false));
        system.AuditEvents.Add(new AuditEvent { WorkspaceId = "legacy", ActorUserId = access.UserId, Action = "AssignLegacyConnection", ResourceType = "Target", ResourceId = targetId.ToString() });
        await system.SaveChangesAsync(); await transaction.CommitAsync(); return NoContent();
    }
}
