using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;

namespace SqlDeploy.Api.Services;

public static class WorkspaceBootstrap
{
    public static async Task MigrateSecretsAsync(AppDbContext db)
    {
        // A completed import is permanent; restarting must not recreate Legacy workspace.
        if (await db.LegacyWorkspaceStates.AnyAsync()) return;
        await using var transaction = await db.Database.BeginTransactionAsync();
        await db.Targets.Where(x => x.WorkspaceId == null).ExecuteUpdateAsync(s => s.SetProperty(x => x.WorkspaceId, "legacy"));
        await db.Deployments.Where(x => x.WorkspaceId == null).ExecuteUpdateAsync(s => s.SetProperty(x => x.WorkspaceId, "legacy"));
        await db.DeploymentPipelines.Where(x => x.WorkspaceId == null).ExecuteUpdateAsync(s => s.SetProperty(x => x.WorkspaceId, "legacy"));
        await db.SchemaSnapshots.Where(x => x.WorkspaceId == null).ExecuteUpdateAsync(s => s.SetProperty(x => x.WorkspaceId, "legacy"));
        await db.SchemaCompareNameOverrides.Where(x => x.WorkspaceId == null).ExecuteUpdateAsync(s => s.SetProperty(x => x.WorkspaceId, "legacy"));
        await db.SchemaPollingTasks.Where(x => x.WorkspaceId == null).ExecuteUpdateAsync(s => s.SetProperty(x => x.WorkspaceId, "legacy"));
        foreach (var target in await db.Targets.Where(t => t.Revision == "").ToListAsync()) target.Revision = Guid.NewGuid().ToString("N");
        var legacy = await db.Targets.Where(t => t.EncryptedConnectionString != "").ToListAsync();
        foreach (var target in legacy)
        {
            if (!await db.ConnectionProfiles.AnyAsync(p => p.TargetId == target.Id))
                db.ConnectionProfiles.Add(new ConnectionProfile { TargetId = target.Id, WorkspaceId = target.WorkspaceId ?? "legacy",
                    EncryptedSecret = target.EncryptedConnectionString, IsService = true, AllowBackgroundUse = false });
            target.EncryptedConnectionString = "";
        }
        var tasks = await db.SchemaPollingTasks.Where(t => t.EncryptedToken != "").ToListAsync();
        foreach (var task in tasks)
        {
            if (task.RepositoryCredentialId is null) {
                var credential = new RepositoryCredential { WorkspaceId = task.WorkspaceId ?? "legacy", RepositoryUrl = task.RepositoryUrl,
                    EncryptedSecret = task.EncryptedToken, IsService = true };
                db.RepositoryCredentials.Add(credential); task.RepositoryCredentialId = credential.Id;
            }
            task.EncryptedToken = "";
        }
        // Legacy tasks need an explicit execution identity and background grant.
        await db.SchemaPollingTasks.Where(t => t.ActorUserId == null && t.Enabled)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.Enabled, false));
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
    }
}
