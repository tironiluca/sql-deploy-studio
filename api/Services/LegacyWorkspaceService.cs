using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;

namespace SqlDeploy.Api.Services;

public sealed class LegacyWorkspaceService(IDbContextFactory<AppDbContext> factory, IWebHostEnvironment environment,
    ILogger<LegacyWorkspaceService>? logger = null)
{
    internal static bool IsMigrationUser(ClaimsPrincipal principal, string? configuredAccount)
    {
        return principal.Identity?.IsAuthenticated == true
            && !string.IsNullOrWhiteSpace(configuredAccount)
            && string.Equals(principal.Identity.Name, configuredAccount.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    public void Import(Guid userId)
    {
        lock (MigrationParser.FileAccessLock)
        {
            using var db = factory.CreateDbContext();
            using var transaction = db.Database.BeginTransaction();
            var state = db.LegacyWorkspaceStates.SingleOrDefault();
            if (state is not null)
            {
                if (state.ImportedByUserId != userId) throw new InvalidOperationException("Legacy workspace was imported by another account.");
                return; // Safe to retry a completed import, including after removal.
            }
            if (db.Deployments.Any(d => (d.WorkspaceId == null || d.WorkspaceId == "legacy") &&
                (d.Status == DeploymentStatuses.PendingApproval || d.Status == DeploymentStatuses.Blocked ||
                 d.Status == DeploymentStatuses.Observing || d.Status == DeploymentStatuses.AwaitingRelease || d.Status == DeploymentStatuses.Scheduled || d.Status == DeploymentStatuses.Queued || d.Status == DeploymentStatuses.Running ||
                 d.Status == DeploymentStatuses.NeedsReconciliation || d.ReconciledAtUtc == null &&
                 (d.Status == DeploymentStatuses.PartiallyApplied || d.Status == DeploymentStatuses.RollbackFailed))))
                throw new InvalidOperationException("Finish or cancel outstanding Legacy deployments and reconcile incomplete executions before importing.");
            if (db.SchemaPollingTasks.Any(t => (t.WorkspaceId == null || t.WorkspaceId == "legacy") &&
                (t.Enabled || db.SchemaPollingRuns.Any(r => r.TaskId == t.Id &&
                    (r.Status == "Capturing" || r.Status == "Publishing" || r.Status == "Pending" || r.CaptureJson != null)))))
                throw new InvalidOperationException("Pause Legacy Git Sync tasks and finish active publishing before importing.");

            var destination = "user:" + userId;
            if (db.SchemaCompareNameOverrides.Any(legacy => (legacy.WorkspaceId == null || legacy.WorkspaceId == "legacy") &&
                db.SchemaCompareNameOverrides.Any(existing => existing.WorkspaceId == destination &&
                    existing.ObjectKey == legacy.ObjectKey && existing.ConstraintName == legacy.ConstraintName)))
                throw new InvalidOperationException("A Legacy constraint-name override already exists in My workspace. Resolve the duplicate before importing.");

            var destinationPath = DestinationPath(userId);
            var scripts = LegacyScripts().Select(path => new { Name = Path.GetFileName(path), Bytes = File.ReadAllBytes(path) }).ToArray();
            var existingScripts = Directory.Exists(destinationPath) ? Directory.GetFiles(destinationPath, "*.sql") : [];
            var sourceMetadata = MigrationMetadataStore.Read(LegacyPath);
            var destinationMetadata = MigrationMetadataStore.Read(destinationPath);
            foreach (var script in scripts)
            {
                var path = Path.Combine(destinationPath, script.Name);
                if (File.Exists(path) && (!File.ReadAllBytes(path).AsSpan().SequenceEqual(script.Bytes)
                        || (sourceMetadata.GetValueOrDefault(script.Name) ?? MigrationMetadata.Empty)
                            != (destinationMetadata.GetValueOrDefault(script.Name) ?? MigrationMetadata.Empty)) ||
                    existingScripts.Any(existing => MigrationParser.VersionOf(existing) == MigrationParser.VersionOf(script.Name) &&
                        !string.Equals(Path.GetFileName(existing), script.Name, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException($"Migration {script.Name} conflicts with a personal migration. Rename or resolve it before importing.");
            }

            // Convert only the imported profiles, leaving existing personal grants untouched.
            var revision = Guid.NewGuid().ToString("N");
            db.ConnectionProfiles.Where(p => p.WorkspaceId == null || p.WorkspaceId == "legacy").ExecuteUpdate(s => s
                .SetProperty(p => p.OwnerUserId, userId).SetProperty(p => p.IsService, false)
                .SetProperty(p => p.AllowBackgroundUse, false).SetProperty(p => p.Revision, revision));
            db.RepositoryCredentials.Where(p => p.WorkspaceId == null || p.WorkspaceId == "legacy").ExecuteUpdate(s => s
                .SetProperty(p => p.OwnerUserId, userId).SetProperty(p => p.IsService, false)
                .SetProperty(p => p.AllowBackgroundUse, false).SetProperty(p => p.Revision, revision));
            db.QueryHistory.Where(q => q.WorkspaceId == null || q.WorkspaceId == "legacy")
                .ExecuteUpdate(s => s.SetProperty(q => q.OwnerUserId, userId));
            Transfer<Target>(db, destination);
            Transfer<Deployment>(db, destination);
            Transfer<DeploymentPipeline>(db, destination);
            Transfer<SchemaSnapshot>(db, destination);
            Transfer<SchemaCompareNameOverride>(db, destination);
            Transfer<SchemaPollingTask>(db, destination);
            Transfer<ConnectionProfile>(db, destination);
            Transfer<RepositoryCredential>(db, destination);
            Transfer<SavedQuery>(db, destination);
            Transfer<OwnershipReview>(db, destination);
            Transfer<ReferenceDataPreview>(db, destination);
            Transfer<GitDelivery>(db, destination);
            Transfer<ApiSubmission>(db, destination);
            Transfer<RolloutTemplate>(db, destination);
            Transfer<CloneJob>(db, destination);
            Transfer<ReleaseReviewEntry>(db, destination);
            Transfer<ConnectionHealth>(db, destination);
            Transfer<DriftPolicy>(db, destination);
            Transfer<DriftObservation>(db, destination);
            Transfer<DriftDecision>(db, destination);
            Transfer<ImpactReport>(db, destination);
            Transfer<NotificationSubscription>(db, destination);
            Transfer<NotificationRecord>(db, destination);
            Transfer<NotificationDelivery>(db, destination);
            Transfer<ExternalBackupEvidence>(db,destination);
            Transfer<RetentionPolicy>(db,destination);
            Transfer<RetentionReview>(db,destination);
            Transfer<QueryHistoryEntry>(db, destination);
            Transfer<AuditEvent>(db, destination);
            Directory.CreateDirectory(destinationPath);
            foreach (var script in scripts)
                if (sourceMetadata.TryGetValue(script.Name, out var metadata)) destinationMetadata[script.Name] = metadata;
            MigrationMetadataStore.Write(destinationPath, destinationMetadata);
            foreach (var script in scripts)
            {
                var path = Path.Combine(destinationPath, script.Name);
                if (File.Exists(path)) continue;
                // Keep the source until Destroy; a failed database commit can be retried without losing scripts.
                // Copy content without inheriting a read-only attribute from deployment-owned files.
                using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                output.Write(script.Bytes);
            }
            db.LegacyWorkspaceStates.Add(new LegacyWorkspaceState { ImportedByUserId = userId, ImportedAtUtc = DateTime.UtcNow });
            db.AuditEvents.Add(new AuditEvent { WorkspaceId = destination, ActorUserId = userId,
                Action = "ImportLegacyWorkspace", ResourceType = "Workspace", ResourceId = "legacy" });
            db.SaveChanges();
            transaction.Commit();
        }
    }

    public void Destroy(Guid userId)
    {
        lock (MigrationParser.FileAccessLock)
        {
            using var db = factory.CreateDbContext();
            using var transaction = db.Database.BeginTransaction();
            var state = db.LegacyWorkspaceStates.SingleOrDefault();
            if (state is null || state.ImportedByUserId != userId)
                throw new InvalidOperationException("Import Legacy workspace into My workspace before destroying it.");
            if (state.DestroyedAtUtc is not null) return;
            // Inspect every workspace resource, including credentials hidden by ordinary request filters.
            foreach (var entity in db.Model.GetEntityTypes().Where(e => typeof(IWorkspaceResource).IsAssignableFrom(e.ClrType)))
            {
                var table = entity.GetTableName()!;
                using var command = db.Database.GetDbConnection().CreateCommand();
                command.Transaction = transaction.GetDbTransaction();
                command.CommandText = $"SELECT EXISTS (SELECT 1 FROM \"{table}\" WHERE \"WorkspaceId\" IS NULL OR \"WorkspaceId\" = 'legacy')";
                if (Convert.ToInt64(command.ExecuteScalar()) != 0)
                    throw new InvalidOperationException("Legacy workspace still contains resources. Removal was stopped to preserve them.");
            }
            var destinationPath = DestinationPath(userId);
            var scripts = LegacyScripts();
            foreach (var source in scripts)
            {
                var copy = Path.Combine(destinationPath, Path.GetFileName(source));
                if (!File.Exists(copy) || !ReadMigrationScript(source).AsSpan().SequenceEqual(ReadMigrationScript(copy)))
                    throw new InvalidOperationException("A Legacy SQL file changed after import. Preserve matching copies in My workspace before destroying Legacy workspace.");
            }
            // Repair read-only personal copies produced by earlier versions, after verifying all copies.
            foreach (var source in scripts) MakeWritable(Path.Combine(destinationPath, Path.GetFileName(source)));
            foreach (var source in scripts)
            {
                MakeWritable(source);
                try { File.Delete(source); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { throw FileAccessFailure("remove", source, ex); }
            }
            // Keep the IIS-managed runtime directory and its ACLs. Its removal is not part of retiring the workspace.
            state.DestroyedAtUtc = DateTime.UtcNow;
            db.AuditEvents.Add(new AuditEvent { WorkspaceId = "user:" + userId, ActorUserId = userId,
                Action = "DestroyLegacyWorkspace", ResourceType = "Workspace", ResourceId = "legacy" });
            db.SaveChanges();
            transaction.Commit();
        }
    }

    private static void Transfer<T>(AppDbContext db, string destination) where T : class, IWorkspaceResource =>
        db.Set<T>().Where(resource => resource.WorkspaceId == null || resource.WorkspaceId == "legacy")
            .ExecuteUpdate(s => s.SetProperty(resource => resource.WorkspaceId, destination));

    private string LegacyPath => Path.Combine(environment.ContentRootPath, "Migrations");
    private string[] LegacyScripts()
    {
        try { return Directory.Exists(LegacyPath) ? Directory.GetFiles(LegacyPath, "*.sql") : []; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { throw FileAccessFailure("list", LegacyPath, ex); }
    }
    private byte[] ReadMigrationScript(string path)
    {
        try { return File.ReadAllBytes(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { throw FileAccessFailure("read", path, ex); }
    }
    private void MakeWritable(string path)
    {
        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReadOnly) != 0) File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { throw FileAccessFailure("clear the read-only attribute on", path, ex); }
    }
    private InvalidOperationException FileAccessFailure(string operation, string path, Exception exception)
    {
        logger?.LogError(exception, "Could not {Operation} migration path {MigrationPath}", operation, path);
        return new InvalidOperationException($"Could not {operation} '{Path.GetFileName(path)}'. The API process account (the IIS app pool identity under IIS) needs Modify permission on Migrations and WorkspaceMigrations. Check for a file lock and retry. The API log contains the underlying error.", exception);
    }
    private string DestinationPath(Guid userId)
    {
        using var db = factory.CreateDbContext();
        db.UseWorkspace("user:" + userId, userId);
        return db.MigrationPath(environment.ContentRootPath);
    }
}
