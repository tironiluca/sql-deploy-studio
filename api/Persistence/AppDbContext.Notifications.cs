using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;

namespace SqlDeploy.Api.Persistence;

public partial class AppDbContext
{
    public DbSet<NotificationSubscription> NotificationSubscriptions => Set<NotificationSubscription>();
    public DbSet<NotificationRecord> NotificationRecords => Set<NotificationRecord>();
    public DbSet<NotificationDelivery> NotificationDeliveries => Set<NotificationDelivery>();
    public DbSet<NotificationDeliveryAttempt> NotificationDeliveryAttempts => Set<NotificationDeliveryAttempt>();
    public DbSet<DeploymentLogCursor> DeploymentLogCursors => Set<DeploymentLogCursor>();
    public DbSet<LegacyNotificationOutbox> LegacyNotificationOutbox => Set<LegacyNotificationOutbox>();

    private void CaptureNotificationTransitions()
    {
        foreach(var log in ChangeTracker.Entries<DeploymentLog>().Where(e=>e.State==EntityState.Added).Select(e=>e.Entity).ToArray())
            if(!ChangeTracker.Entries<DeploymentLogCursor>().Any(e=>e.State==EntityState.Added && e.Entity.DeploymentLogId==log.Id))DeploymentLogCursors.Add(new(){DeploymentLogId=log.Id,DeploymentId=log.DeploymentId});
        foreach (var entry in ChangeTracker.Entries<Deployment>().Where(e => e.State == EntityState.Added || e.State == EntityState.Modified && e.Property(d => d.Status).IsModified).ToArray())
        {
            var deployment = entry.Entity; var kind = deployment.Status switch
            {
                DeploymentStatuses.PendingApproval => NotificationKinds.ApprovalRequested,
                DeploymentStatuses.Scheduled => NotificationKinds.DeploymentScheduled,
                DeploymentStatuses.Rejected => NotificationKinds.DeploymentRejected,
                DeploymentStatuses.Cancelled => NotificationKinds.DeploymentCancelled,
                DeploymentStatuses.Succeeded or DeploymentStatuses.Failed or DeploymentStatuses.RolledBack or DeploymentStatuses.NeedsReconciliation or DeploymentStatuses.PartiallyApplied or DeploymentStatuses.RollbackFailed => NotificationKinds.DeploymentFinished,
                _ => null
            };
            if(deployment.Status==DeploymentStatuses.Queued)deployment.QueuedAtUtc=DateTime.UtcNow;
            if(deployment.Status==DeploymentStatuses.PendingApproval)deployment.ApprovalRequestedAtUtc=DateTime.UtcNow;
            if (kind is not null && (kind!=NotificationKinds.DeploymentFinished || DeploymentStatuses.RequiresApproval(deployment.Mode))) AddNotification(deployment.WorkspaceId, "Deployment", deployment.Id, kind, deployment.Status);
        }
        foreach (var entry in ChangeTracker.Entries<SchemaPollingRun>().Where(e => e.State == EntityState.Added || e.State == EntityState.Modified).ToArray())
        {
            var run = entry.Entity;
            var retryWarning=run.Status=="Pending" && run.AttemptCount==3 && run.Error is not null;
            if (run.Status != "Failed" && !run.OutOfBand && !retryWarning) continue;
            if (entry.State != EntityState.Added && !entry.Property(r => r.Status).IsModified && !entry.Property(r => r.OutOfBand).IsModified && !entry.Property(r=>r.AttemptCount).IsModified) continue;
            var task = ChangeTracker.Entries<SchemaPollingTask>().Select(e => e.Entity).FirstOrDefault(t => t.Id == run.TaskId) ?? SchemaPollingTasks.IgnoreQueryFilters().AsNoTracking().SingleOrDefault(t => t.Id == run.TaskId);
            if (task is null) continue;
            if (run.Status == "Failed") AddNotification(task.WorkspaceId, "SchemaPollingRun", run.Id, NotificationKinds.SchemaPollingFailed, "Failed");
            if (retryWarning) AddNotification(task.WorkspaceId,"SchemaPollingRun",run.Id,NotificationKinds.SchemaPollingFailed,"Retrying");
            if (run.OutOfBand) AddNotification(task.WorkspaceId, "SchemaPollingRun", run.Id, NotificationKinds.OutOfBandChange, "Changed");
        }
    }
    internal void AddNotification(string? workspace, string type, Guid resourceId, string kind, string state)
    {
        var key = $"{type}:{resourceId}:{kind}:{state}";
        if (ChangeTracker.Entries<NotificationRecord>().Any(e => e.State == EntityState.Added && e.Entity.DedupeKey == key)) return;
        NotificationRecords.Add(new() { WorkspaceId = workspace ?? ActiveWorkspace ?? "legacy", ResourceType = type, ResourceId = resourceId, Kind = kind, State = state, DedupeKey = key });
    }
    private void NotificationModel(ModelBuilder mb)
    {
        mb.Entity<LegacyNotificationOutbox>().HasIndex(n=>new{n.PayloadSha256,n.Channel});
        mb.Entity<LegacyNotificationOutbox>().HasIndex(n=>new{n.Status,n.NextAttemptAtUtc});
        mb.Entity<DeploymentLogCursor>().HasIndex(c=>c.DeploymentLogId).IsUnique();
        mb.Entity<DeploymentLogCursor>().HasIndex(c=>new{c.DeploymentId,c.Id});
        mb.Entity<DeploymentLogCursor>().HasOne<DeploymentLog>().WithMany().HasForeignKey(c=>c.DeploymentLogId).OnDelete(DeleteBehavior.Cascade);
        mb.Entity<DeploymentLogCursor>().HasQueryFilter(c=>ActiveWorkspace==null || Deployments.Any(d=>d.Id==c.DeploymentId));
        mb.Entity<NotificationSubscription>().Property(s=>s.Revision).IsConcurrencyToken();
        mb.Entity<NotificationSubscription>().HasIndex(s=>new{s.WorkspaceId,s.UserId});
        mb.Entity<NotificationSubscription>().HasQueryFilter(s=>ActiveWorkspace==null || (s.WorkspaceId ?? "legacy")==ActiveWorkspace && s.UserId==ActorUserId);
        mb.Entity<NotificationRecord>().HasIndex(n=>new{n.RoutedAtUtc,n.CreatedAtUtc});
        mb.Entity<NotificationRecord>().HasQueryFilter(n=>ActiveWorkspace==null || (n.WorkspaceId ?? "legacy")==ActiveWorkspace);
        mb.Entity<NotificationDelivery>().HasIndex(d=>new{d.SubscriptionId,d.DedupeKey}).IsUnique();
        mb.Entity<NotificationDelivery>().HasIndex(d=>new{d.Status,d.NextAttemptAtUtc});
        mb.Entity<NotificationDelivery>().HasOne<NotificationSubscription>().WithMany().HasForeignKey(d=>d.SubscriptionId).OnDelete(DeleteBehavior.Restrict);
        mb.Entity<NotificationDelivery>().HasOne<NotificationRecord>().WithMany().HasForeignKey(d=>d.EventId).OnDelete(DeleteBehavior.Restrict);
        mb.Entity<NotificationDelivery>().HasQueryFilter(d=>ActiveWorkspace==null || (d.WorkspaceId ?? "legacy")==ActiveWorkspace && d.UserId==ActorUserId);
        mb.Entity<NotificationDeliveryAttempt>().HasOne<NotificationDelivery>().WithMany().HasForeignKey(a=>a.DeliveryId).OnDelete(DeleteBehavior.Restrict);
        mb.Entity<NotificationDeliveryAttempt>().HasIndex(a=>new{a.DeliveryId,a.Number}).IsUnique();
        mb.Entity<NotificationDeliveryAttempt>().HasQueryFilter(a=>ActiveWorkspace==null || NotificationDeliveries.Any(d=>d.Id==a.DeliveryId));
    }
}
