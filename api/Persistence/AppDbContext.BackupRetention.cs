using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Persistence;

public partial class AppDbContext
{
    public DbSet<ManagedBackup> ManagedBackups=>Set<ManagedBackup>();
    public DbSet<RecoveryHold> RecoveryHolds=>Set<RecoveryHold>();
    public DbSet<BackupRecoveryEvidence> BackupRecoveryEvidence=>Set<BackupRecoveryEvidence>();
    public DbSet<ExternalBackupEvidence> ExternalBackupEvidence=>Set<ExternalBackupEvidence>();
    public DbSet<RetentionPolicy> RetentionPolicies=>Set<RetentionPolicy>();
    public DbSet<RetentionReview> RetentionReviews=>Set<RetentionReview>();
    private void BackupRetentionModel(ModelBuilder mb)
    {
        mb.Entity<ManagedBackup>().HasIndex(b=>b.CreatedAtUtc);
        mb.Entity<BackupRecoveryEvidence>().HasIndex(e=>new{e.BackupId,e.CreatedAtUtc});
        mb.Entity<ExternalBackupEvidence>().HasIndex(e=>new{e.WorkspaceId,e.TargetId,e.CompletedAtUtc});
        mb.Entity<ExternalBackupEvidence>().HasQueryFilter(e=>ActiveWorkspace==null || (e.WorkspaceId ?? "legacy")==ActiveWorkspace);
        mb.Entity<RetentionPolicy>().HasIndex(p=>new{p.WorkspaceId,p.ActorUserId}).IsUnique();
        mb.Entity<RetentionPolicy>().Property(p=>p.Revision).IsConcurrencyToken();
        mb.Entity<RetentionPolicy>().HasQueryFilter(p=>ActiveWorkspace==null || (p.WorkspaceId ?? "legacy")==ActiveWorkspace && p.ActorUserId==ActorUserId);
        mb.Entity<RetentionReview>().HasQueryFilter(r=>ActiveWorkspace==null || (r.WorkspaceId ?? "legacy")==ActiveWorkspace && r.ActorUserId==ActorUserId);
    }
    private void ProtectBackupEvidence()
    {
        if(ChangeTracker.Entries<BackupRecoveryEvidence>().Any(e=>e.State is EntityState.Modified or EntityState.Deleted) || ChangeTracker.Entries<ExternalBackupEvidence>().Any(e=>e.State is EntityState.Modified or EntityState.Deleted))throw new InvalidOperationException("Backup recovery evidence is append-only.");
    }
}
