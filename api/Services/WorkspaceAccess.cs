using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;

namespace SqlDeploy.Api.Services;

public sealed class WorkspaceAccess(IConfiguration configuration)
{
    public Guid UserId { get; private set; }
    public string WorkspaceId { get; private set; } = "";
    public WorkspacePermission Permissions { get; private set; }
    public bool IsAdministrator { get; private set; }
    public bool CanApproveOwnRequests => WorkspaceId.StartsWith("project:", StringComparison.Ordinal)
        && Permissions.HasFlag(WorkspacePermission.All);
    public bool CanMigrateLegacy { get; private set; }
    public bool LegacyImported { get; private set; }
    public bool LegacyDestroyed { get; private set; }
    public WorkspaceView[] Workspaces { get; private set; } = [];
    public Guid[] AutomationTargetIds {get;private set;}=[];

    public static string IdentityKey(ClaimsPrincipal principal)
    {
        var sid = principal.FindFirst(ClaimTypes.PrimarySid) ?? principal.FindFirst(ClaimTypes.Sid);
        if (sid is not null) return "sid:" + sid.Value;
        var subject = principal.FindFirst(ClaimTypes.NameIdentifier);
        if (subject is not null) return subject.Issuer + ":" + subject.Value;
        var name = principal.Identity?.Name;
        if (principal.Identity?.IsAuthenticated != true || string.IsNullOrWhiteSpace(name))
            throw new UnauthorizedAccessException("An authenticated identity is required.");
        return "windows:" + name.ToUpperInvariant();
    }

    public async Task InitializeAsync(HttpContext http, IDbContextFactory<AppDbContext> factory, IAuthorizationService authorization)
    {
        await using var db = await factory.CreateDbContextAsync(http.RequestAborted);
        var key = IdentityKey(http.User);
        var user = await db.Users.SingleOrDefaultAsync(u => u.IdentityKey == key, http.RequestAborted);
        if (user is null)
        {
            user = new AppUser { IdentityKey = key, DisplayName = http.User.Identity!.Name ?? key };
            db.Users.Add(user);
            try { await db.SaveChangesAsync(http.RequestAborted); }
            catch (DbUpdateException)
            {
                db.ChangeTracker.Clear();
                user = await db.Users.SingleAsync(u => u.IdentityKey == key, http.RequestAborted);
            }
        }
        if (user.Disabled) throw new UnauthorizedAccessException("This account is disabled.");
        UserId = user.Id;
        if(AutomationAccess.IsService(user)) {
            if(http.User.Identity?.AuthenticationType!=AutomationAccess.Scheme)throw new UnauthorizedAccessException("Use the service identity's automation credential.");
            var grant=await AutomationAccess.GrantAsync(db,user,ct:http.RequestAborted) ?? throw new UnauthorizedAccessException("The automation grant is unavailable.");
            var requestedScope=http.Request.Headers["X-SqlDeploy-Workspace"].FirstOrDefault();
            if(!string.IsNullOrEmpty(requestedScope) && requestedScope!=grant.WorkspaceId)throw new UnauthorizedAccessException("The automation identity is scoped to another workspace.");
            WorkspaceId=grant.WorkspaceId!;Permissions=grant.Permissions&AutomationAccess.AllowedPermissions;AutomationTargetIds=AutomationAccess.Targets(grant);
            if(AutomationTargetIds.Length==0)throw new UnauthorizedAccessException("The automation identity has no target grant.");
            var projectId=Guid.Parse(WorkspaceId[8..]);var project=await db.Projects.AsNoTracking().SingleAsync(p=>p.Id==projectId,http.RequestAborted);
            Workspaces=[new(WorkspaceId,project.Name,Permissions)];return;
        }
        IsAdministrator = (await authorization.AuthorizeAsync(http.User, "CanAdminister")).Succeeded;
        CanMigrateLegacy = !Authorization.BrowserSignIn.IsBrowser(http.User) && LegacyWorkspaceService.IsMigrationUser(http.User, configuration["Authorization:LegacyMigrationAccount"]);
        var legacyState = await db.LegacyWorkspaceStates.AsNoTracking().SingleOrDefaultAsync(http.RequestAborted);
        LegacyImported = legacyState is not null;
        LegacyDestroyed = legacyState?.DestroyedAtUtc is not null;
        if (user.LegacyAdministrator != IsAdministrator) { user.LegacyAdministrator = IsAdministrator; await db.SaveChangesAsync(http.RequestAborted); }
        var direct=await db.ProjectMemberships.Where(m=>m.UserId==UserId).AsNoTracking().ToArrayAsync(http.RequestAborted);
        var permissions=direct.ToDictionary(m=>m.ProjectId,m=>m.Permissions);
        var mappings=(await db.ProjectGroupGrants.AsNoTracking().ToArrayAsync(http.RequestAborted)).Where(m=>(permissions.GetValueOrDefault(m.ProjectId)&m.Permissions)!=m.Permissions).ToArray();
        if(mappings.Length>0) {
            IReadOnlySet<string> groups;
            try {groups=await db.DirectoryGroupsAsync(user,http.RequestAborted);}catch(UnauthorizedAccessException){groups=new HashSet<string>();}
            foreach(var mapping in mappings.Where(m=>groups.Contains(m.GroupSid)))permissions[mapping.ProjectId]=permissions.GetValueOrDefault(mapping.ProjectId)|mapping.Permissions;
        }
        var ids=permissions.Where(p=>p.Value.HasFlag(WorkspacePermission.View)).Select(p=>p.Key).ToArray();
        var projects=await db.Projects.AsNoTracking().Where(p=>ids.Contains(p.Id)).ToArrayAsync(http.RequestAborted);
        var workspaces = new List<WorkspaceView> { new("user:" + UserId, "My workspace", WorkspacePermission.All) };
        workspaces.AddRange(projects.Select(p => new WorkspaceView("project:" + p.Id, p.Name, permissions[p.Id])));
        if (IsAdministrator && !LegacyImported) workspaces.Add(new("legacy", "Legacy workspace", WorkspacePermission.All));
        Workspaces = workspaces.ToArray();
        var requested = http.Request.Headers["X-SqlDeploy-Workspace"].FirstOrDefault();
        var selected = Workspaces.FirstOrDefault(w => w.Id == (string.IsNullOrWhiteSpace(requested) ? "user:" + UserId : requested));
        if (selected is null) throw new UnauthorizedAccessException("Workspace access is unavailable.");
        WorkspaceId = selected.Id;
        Permissions = selected.Permissions;
    }

    public void Apply(AppDbContext db) {db.UseWorkspace(WorkspaceId,UserId,Permissions);db.AutomationTargetIds=AutomationTargetIds;}
}

public sealed class WorkspaceMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext http, WorkspaceAccess access, IDbContextFactory<AppDbContext> factory, IAuthorizationService authorization)
    {
        if (http.User.Identity?.IsAuthenticated != true) { await next(http); return; }
        try { await access.InitializeAsync(http, factory, authorization); }
        catch (UnauthorizedAccessException ex)
        {
            http.Response.StatusCode = StatusCodes.Status403Forbidden;
            await http.Response.WriteAsJsonAsync(new { message = ex.Message });
            return;
        }
        try { await next(http); }
        catch (UnauthorizedAccessException) when (!http.Response.HasStarted)
        {
            http.Response.StatusCode = 403;
            await http.Response.WriteAsJsonAsync(new { message = "This resource or credential is unavailable in this workspace." });
        }
        catch (UnsupportedEngineException ex) when (!http.Response.HasStarted)
        {
            http.Response.StatusCode = 400;
            await http.Response.WriteAsJsonAsync(new { message = ex.Message });
        }
        catch (DbUpdateConcurrencyException) when (!http.Response.HasStarted)
        {
            http.Response.StatusCode = 409;
            await http.Response.WriteAsJsonAsync(new { message = "This resource changed. Refresh before saving." });
        }
        catch(IdempotencyConflictException ex) when(!http.Response.HasStarted){http.Response.StatusCode=409;await http.Response.WriteAsJsonAsync(new{message=ex.Message});}
        catch(IdempotencyKeyException ex) when(!http.Response.HasStarted){http.Response.StatusCode=400;await http.Response.WriteAsJsonAsync(new{message=ex.Message});}
    }
}
