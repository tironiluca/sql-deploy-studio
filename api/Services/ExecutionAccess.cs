using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;

namespace SqlDeploy.Api.Services;

public static class ExecutionAccess
{
    public const string AccountUnavailable = "The execution account is unavailable.";
    // Refusals are worded for a deployment request. Work that is not one (Git Sync) swaps this sentence for its own remedy.
    public const string NewRequest = "Create a new reviewed request.";

    public static Task<AppUser?> AccountAsync(AppDbContext db, Guid? actor, CancellationToken ct = default) =>
        actor.HasValue ? db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == actor && !u.Disabled, ct) : Task.FromResult<AppUser?>(null);

    public static async Task ApplyAsync(AppDbContext db, string? workspace, Guid? actor, WorkspacePermission required)
    {
        if (workspace is null) return; // Unscoped contexts are reserved for internal tests and migration tools.
        var user = await AccountAsync(db, actor);
        if (user is null) throw new UnauthorizedAccessException($"{AccountUnavailable} {NewRequest}");
        var permissions = WorkspacePermission.All;
        if (workspace.StartsWith("project:") && Guid.TryParse(workspace[8..], out var project))
            permissions = await ProjectAuthorization.PermissionsAsync(db,project,user);
        else if (workspace != "user:" + actor && !(workspace == "legacy" && user.LegacyAdministrator
            && !await db.LegacyWorkspaceStates.AnyAsync())) permissions = 0;
        if ((permissions & required) != required) throw new UnauthorizedAccessException("The execution grant was revoked.");
        var automation=AutomationAccess.IsService(user)?await AutomationAccess.GrantAsync(db,user,workspace):null;
        db.ChangeTracker.Clear();
        db.UseWorkspace(workspace, actor, permissions);
        if(automation is not null)db.AutomationTargetIds=AutomationAccess.Targets(automation);
    }

    public static async Task<List<Target>> TargetsAsync(AppDbContext db, Guid[] ids, string bindingsJson, bool write,CryptoService? crypto=null,Guid? sandboxJobId=null, bool allowNative = false)
    {
        if (ids.Length == 0) throw new UnauthorizedAccessException("This request has no selected connections. Create a new reviewed request.");
        var targets = await db.Targets.AsNoTracking().Where(t => ids.Contains(t.Id)).ToListAsync();
        if (targets.Count != ids.Distinct().Count()) throw new UnauthorizedAccessException("A selected connection is no longer available.");
        foreach (var target in targets) DatabaseEngines.RequireSupported(target.Engine, allowNative);
        if (db.ActiveWorkspace is null) return targets;
        if (write && await db.Deployments.AnyAsync(d => d.ReconciledAtUtc == null && (d.Status == DeploymentStatuses.NeedsReconciliation || d.Status == DeploymentStatuses.PartiallyApplied || d.Status == DeploymentStatuses.RollbackFailed)
            && d.TargetIds.Any(id => ids.Contains(id))))
            throw new UnauthorizedAccessException("A selected connection has unresolved execution history. Reconcile it before another write starts.");
        var bindings = JsonSerializer.Deserialize<ProfileBinding[]>(bindingsJson) ?? [];
        foreach (var target in targets)
        {
            await db.RequireEnvironmentAsync(target,write?WorkspacePermission.Deploy:WorkspacePermission.Query);
            var binding = bindings.SingleOrDefault(b => b.TargetId == target.Id);
            var profile = binding is null ? null : await db.ConnectionProfiles.AsNoTracking().SingleOrDefaultAsync(p => p.Id == binding.ProfileId && p.TargetId == target.Id);
            if (binding is null || profile is null || !db.Compatible(profile, write, true) || profile.Revision != binding.Revision
                || target.Revision != binding.TargetRevision || write && profile.Purpose == "ReadOnly")
                throw new UnauthorizedAccessException($"A connection or credential grant changed. {NewRequest}");
            target.EncryptedConnectionString = profile.EncryptedSecret; // Detached, authorized execution copy only.
            if(crypto is not null)await SandboxAccess.RequireAsync(db,crypto.Decrypt(profile.EncryptedSecret),sandboxJobId,engine:target.Engine);
            target.ConnectionContext = new(profile.Id, profile.Name, profile.Server, profile.Database, profile.HeaderColor, profile.ServerAlias);
            await db.RecordCredentialUseAsync(profile.Id, "UseBackgroundCredential");
        }
        return targets;
    }
}
