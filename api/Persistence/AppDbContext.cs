using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
namespace SqlDeploy.Api.Persistence {
  public partial class AppDbContext : DbContext {
    public DbSet<OwnershipReview> OwnershipReviews => Set<OwnershipReview>();
    public DbSet<ReferenceDataPreview> ReferenceDataPreviews => Set<ReferenceDataPreview>();
    public DbSet<GitDelivery> GitDeliveries => Set<GitDelivery>();
    public DbSet<AutomationIdentity> AutomationIdentities => Set<AutomationIdentity>();
    public DbSet<ApiSubmission> ApiSubmissions => Set<ApiSubmission>();
    public DbSet<RolloutTemplate> RolloutTemplates => Set<RolloutTemplate>();
    public DbSet<CloneJob> CloneJobs => Set<CloneJob>();
    public DbSet<ReleaseReviewEntry> ReleaseReviewEntries => Set<ReleaseReviewEntry>();
    public DbSet<ConnectionHealth> ConnectionHealth => Set<ConnectionHealth>();
    public DbSet<DriftPolicy> DriftPolicies => Set<DriftPolicy>();
    public DbSet<DriftObservation> DriftObservations => Set<DriftObservation>();
    public DbSet<DriftDecision> DriftDecisions => Set<DriftDecision>();
    public DbSet<ImpactReport> ImpactReports => Set<ImpactReport>();
    public Guid[] AutomationTargetIds { get; set; } = [];
    public DbSet<ReleaseBundle> ReleaseBundles => Set<ReleaseBundle>();
    public DbSet<DeploymentPlan> DeploymentPlans => Set<DeploymentPlan>();
    public DbSet<ValidationEvidence> ValidationEvidence => Set<ValidationEvidence>();
    public DbSet<EnvironmentPolicy> EnvironmentPolicies => Set<EnvironmentPolicy>();
    public DbSet<DeploymentApproval> DeploymentApprovals => Set<DeploymentApproval>();
    public DbSet<Target> Targets => Set<Target>();
    public DbSet<Deployment> Deployments => Set<Deployment>();
    public DbSet<DeploymentAttempt> DeploymentAttempts => Set<DeploymentAttempt>();
    public DbSet<DeploymentStep> DeploymentSteps => Set<DeploymentStep>();
    public DbSet<DeploymentLog> DeploymentLogs => Set<DeploymentLog>();
    public DbSet<DeploymentScript> DeploymentScripts => Set<DeploymentScript>();
    public DbSet<DeploymentTargetStatus> DeploymentTargetStatuses => Set<DeploymentTargetStatus>();
    public DbSet<DeploymentPipeline> DeploymentPipelines => Set<DeploymentPipeline>();
    public DbSet<SchemaSnapshot> SchemaSnapshots => Set<SchemaSnapshot>();
    public DbSet<SchemaCompareNameOverride> SchemaCompareNameOverrides => Set<SchemaCompareNameOverride>();
    public DbSet<SchemaPollingTask> SchemaPollingTasks => Set<SchemaPollingTask>();
    public DbSet<SchemaPollingRun> SchemaPollingRuns => Set<SchemaPollingRun>();
    public DbSet<WorkClaim> WorkClaims => Set<WorkClaim>();
    public DbSet<AppUser> Users => Set<AppUser>();
    public DbSet<Project> Projects => Set<Project>();
    public DbSet<ProjectMembership> ProjectMemberships => Set<ProjectMembership>();
    public DbSet<ProjectGroupGrant> ProjectGroupGrants => Set<ProjectGroupGrant>();
    public DbSet<ConnectionProfile> ConnectionProfiles => Set<ConnectionProfile>();
    public DbSet<UserPreference> UserPreferences => Set<UserPreference>();
    public DbSet<SavedQuery> SavedQueries => Set<SavedQuery>();
    public DbSet<AuditEvent> AuditEvents => Set<AuditEvent>();
    public DbSet<RepositoryCredential> RepositoryCredentials => Set<RepositoryCredential>();
    public DbSet<QueryHistoryEntry> QueryHistory => Set<QueryHistoryEntry>();
    public DbSet<LegacyWorkspaceState> LegacyWorkspaceStates => Set<LegacyWorkspaceState>();
    public string? ActiveWorkspace { get; private set; }
    public Guid? ActorUserId { get; private set; }
    public WorkspacePermission Permissions { get; private set; } = WorkspacePermission.All;
    public IReadOnlyDictionary<Guid, Guid> SelectedProfiles { get; set; } = new Dictionary<Guid, Guid>();
    public bool Compatible(ConnectionProfile profile, bool write, bool background) => !profile.Disabled
      && (profile.ExpiresAtUtc is null || profile.ExpiresAtUtc > DateTime.UtcNow)
      && (profile.OwnerUserId == ActorUserId || profile.IsService)
      && (!background || profile.AllowBackgroundUse)
      && (write ? profile.Purpose == "ReadWrite" : profile.Purpose == "ReadOnly" || profile.OwnerUserId == ActorUserId || Permissions.HasFlag(WorkspacePermission.Deploy));

    public async Task<ConnectionProfile> ResolveProfileAsync(Target target, bool write = false, bool background = false, Guid? profileId = null)
    {
      var required = write ? WorkspacePermission.Deploy : WorkspacePermission.Query;
      if (!Permissions.HasFlag(required)) throw new UnauthorizedAccessException("This action is not permitted.");
      await RequireEnvironmentAsync(target,required);
      profileId ??= SelectedProfiles.TryGetValue(target.Id, out var selected) ? selected : null;
      var profiles = await ConnectionProfiles.Where(p => p.TargetId == target.Id).OrderBy(p => p.IsService).ThenBy(p => p.Id).ToListAsync();
      var profile = profiles.FirstOrDefault(p => (!profileId.HasValue || p.Id == profileId) && Compatible(p, write, background));
      if (profile is null) throw new UnauthorizedAccessException("The selected credential is unavailable, expired, or incompatible with this operation. Select an authorized profile and background grant.");
      target.ConnectionContext = new(profile.Id, profile.Name, profile.Server, profile.Database, profile.HeaderColor, profile.ServerAlias);
      return profile;
    }
    public void UseWorkspace(string workspace, Guid? actor, WorkspacePermission permissions = WorkspacePermission.All)
    {
      if (ChangeTracker.Entries().Any()) throw new InvalidOperationException("Set the workspace before accessing resources.");
      ActiveWorkspace = workspace; ActorUserId = actor; Permissions = permissions;
    }
    public string MigrationPath(string contentRoot) => WorkspaceMigrationPath(contentRoot, ActiveWorkspace);
    public static string WorkspaceMigrationPath(string contentRoot, string? workspace) => workspace is null or "legacy"
      ? Path.Combine(contentRoot, "Migrations")
      : Path.Combine(contentRoot, "WorkspaceMigrations", Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(workspace)));

    public async Task<string> ConnectionAsync(Target target, Services.CryptoService crypto, string purpose = "Read", bool background = false, Guid? profileId = null,CancellationToken ct=default)
    {
      DatabaseEngines.RequireSqlServer(target.Engine);
      return await ResolveConnectionAsync(target, crypto, purpose, profileId, ct, background);
    }

    // Opt in only at call sites that dispatch to the target's actual provider.
    public Task<string> EngineConnectionAsync(Target target, Services.CryptoService crypto, string purpose = "Read",
      bool background = false, Guid? profileId = null, CancellationToken ct = default)
      => ResolveConnectionAsync(target, crypto, purpose, profileId, ct, background);

    internal Task<string> InteractiveConnectionAsync(Target target, Services.CryptoService crypto, string purpose,
      Guid? profileId, CancellationToken ct) => ResolveConnectionAsync(target, crypto, purpose, profileId, ct, false);

    private async Task<string> ResolveConnectionAsync(Target target, Services.CryptoService crypto, string purpose,
      Guid? profileId, CancellationToken ct, bool background)
    {
      if (!DatabaseEngines.IsSupported(target.Engine)) throw new UnsupportedEngineException();
      if (ActiveWorkspace is null) {
        target.ConnectionContext = new(target.Id, null, target.Server, target.Database, target.HeaderColor, target.ServerAlias);
        return crypto.Decrypt(target.EncryptedConnectionString);
      }
      var profile = await ResolveProfileAsync(target, purpose == "Write", background, profileId);
      await RecordCredentialUseAsync(profile.Id, "UseCredential" + purpose);
      var connectionString=crypto.Decrypt(profile.EncryptedSecret);
      await Services.SandboxAccess.RequireAsync(this, connectionString, ct:ct, engine:target.Engine);
      return connectionString;
    }

    public async Task<ProfileBinding[]> BindProfilesAsync(Guid[] ids, bool write = true, IReadOnlyDictionary<Guid, Guid>? selections = null, bool allowNative = false)
    {
      if (ids.Length == 0) throw new InvalidOperationException("Select at least one connection.");
      var distinct = ids.Distinct().ToArray();
      var targets = await Targets.Where(t => distinct.Contains(t.Id)).ToListAsync();
      if (targets.Count != distinct.Length) throw new UnauthorizedAccessException("One or more connections are unavailable.");
      foreach (var target in targets) DatabaseEngines.RequireSupported(target.Engine, allowNative);
      if (ActiveWorkspace is null) return [];
      if (write && await Deployments.AnyAsync(d => d.ReconciledAtUtc == null && (d.Status == DeploymentStatuses.NeedsReconciliation || d.Status == DeploymentStatuses.PartiallyApplied || d.Status == DeploymentStatuses.RollbackFailed)
          && d.TargetIds.Any(id => distinct.Contains(id))))
        throw new InvalidOperationException("A selected connection has unresolved execution history. Reconcile that deployment before submitting another write.");
      var bindings = new List<ProfileBinding>();
      foreach (var target in targets)
      {
        ConnectionProfile profile;
        try { profile = await ResolveProfileAsync(target, write, true, selections?.TryGetValue(target.Id, out var selection) == true ? selection : null); }
        catch (UnauthorizedAccessException) { throw new InvalidOperationException($"Configure an authorized background credential for {target.Name}. The selected profile must allow this operation and must not be expired or disabled."); }
        bindings.Add(new(target.Id, profile.Id, profile.Revision, target.Revision, target.ConnectionContext));
      }
      return bindings.ToArray();
    }

    public async Task<string> RepositoryTokenAsync(SchemaPollingTask task, Services.CryptoService crypto, bool background = false)
    {
      if (ActiveWorkspace is null) return crypto.Decrypt(task.EncryptedToken);
      var profile = await RepositoryCredentials.SingleOrDefaultAsync(p => p.Id == task.RepositoryCredentialId && !p.Disabled);
      if (profile is null || background && !profile.AllowBackgroundUse || new Uri(profile.RepositoryUrl).AbsoluteUri != new Uri(task.RepositoryUrl).AbsoluteUri)
        throw new UnauthorizedAccessException("The repository credential or its background grant is unavailable.");
      await RecordCredentialUseAsync(profile.Id, background ? "UseRepositoryBackground" : "UseRepository");
      return crypto.Decrypt(profile.EncryptedSecret);
    }

    private void PrepareWorkspaceWrites()
    {
      ProtectBackupEvidence();
      if(ChangeTracker.Entries<ImpactReport>().Any(e=>e.State is EntityState.Modified or EntityState.Deleted))throw new InvalidOperationException("Impact reports are append-only.");
      if (ChangeTracker.Entries<ReleaseBundle>().Any(e => e.State is EntityState.Modified or EntityState.Deleted))
        throw new InvalidOperationException("Releases are immutable. Freeze a new revision instead.");
      if (ChangeTracker.Entries<DeploymentPlan>().Any(e => e.State is EntityState.Modified or EntityState.Deleted))
        throw new InvalidOperationException("Plans are immutable. Create a new plan for review.");
      if (ChangeTracker.Entries<ValidationEvidence>().Any(e => e.State is EntityState.Modified or EntityState.Deleted))
        throw new InvalidOperationException("Validation evidence is append-only.");
      if(ChangeTracker.Entries<DeploymentApproval>().Any(e=>e.State is EntityState.Modified or EntityState.Deleted))throw new InvalidOperationException("Approval records are append-only.");
      if(ChangeTracker.Entries<ReleaseReviewEntry>().Any(e=>e.State is EntityState.Modified or EntityState.Deleted))throw new InvalidOperationException("Release review records are append-only. Add a correction instead.");
      if(ChangeTracker.Entries<DriftObservation>().Any(e=>e.State is EntityState.Modified or EntityState.Deleted) || ChangeTracker.Entries<DriftDecision>().Any(e=>e.State is EntityState.Modified or EntityState.Deleted))throw new InvalidOperationException("Drift observations and decisions are append-only.");
      CaptureNotificationTransitions();
      if (ActiveWorkspace is null) return;
      if (ActiveWorkspace == "legacy" && LegacyWorkspaceStates.Any())
        throw new UnauthorizedAccessException("Legacy workspace has been imported and is closed for changes.");
      var entries = ChangeTracker.Entries().Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted).ToList();
      foreach (var entry in entries)
      {
        if (entry.Entity is IWorkspaceResource resource)
        {
          if (entry.State == EntityState.Added && resource.WorkspaceId is null) resource.WorkspaceId = ActiveWorkspace;
          if (resource.WorkspaceId != ActiveWorkspace) throw new UnauthorizedAccessException("Cross-workspace writes are forbidden.");
          if (entry.State == EntityState.Modified && entry.Property(nameof(IWorkspaceResource.WorkspaceId)).IsModified)
            throw new UnauthorizedAccessException("Use an explicit resource transfer operation.");
          if (entry.Entity is not AuditEvent)
            AuditEvents.Add(new AuditEvent { WorkspaceId = ActiveWorkspace, ActorUserId = ActorUserId,
              Action = entry.State.ToString(), ResourceType = entry.Metadata.ClrType.Name,
              ResourceId = entry.Properties.FirstOrDefault(p => p.Metadata.IsPrimaryKey())?.CurrentValue?.ToString() ?? "" });
        }
      }
    }
    private async Task ValidateEnvironmentWritesAsync(CancellationToken ct=default) {
      if(ActiveWorkspace is null)return;
      foreach(var entry in ChangeTracker.Entries<Target>().Where(e=>e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted).ToArray()) {
        await RequireEnvironmentAsync(entry.Entity,WorkspacePermission.ManageConnections,ct);
        if(entry.State==EntityState.Modified && entry.Property(t=>t.Environment).OriginalValue!=entry.Entity.Environment)
          await RequireEnvironmentAsync(new Target {Environment=entry.Property(t=>t.Environment).OriginalValue},WorkspacePermission.ManageConnections,ct);
      }
      foreach(var entry in ChangeTracker.Entries<SchemaPollingTask>().Where(e=>e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted).ToArray()) {
        var target=ChangeTracker.Entries<Target>().Select(e=>e.Entity).FirstOrDefault(t=>t.Id==entry.Entity.TargetId) ?? await Targets.AsNoTracking().SingleOrDefaultAsync(t=>t.Id==entry.Entity.TargetId,ct);
        if(target is null)throw new UnauthorizedAccessException("The polling connection is unavailable.");
        await RequireEnvironmentAsync(target,WorkspacePermission.Query|WorkspacePermission.ManageConnections,ct);
      }
      foreach(var entry in ChangeTracker.Entries<ConnectionProfile>().Where(e=>e.Entity.IsService && (e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)).ToArray()) {
        var target=ChangeTracker.Entries<Target>().Select(e=>e.Entity).FirstOrDefault(t=>t.Id==entry.Entity.TargetId) ?? await Targets.AsNoTracking().SingleOrDefaultAsync(t=>t.Id==entry.Entity.TargetId,ct);
        if(target is null)throw new UnauthorizedAccessException("The credential connection is unavailable.");
        await RequireEnvironmentAsync(target,WorkspacePermission.ManageConnections,ct);
      }
    }
    public override int SaveChanges(bool acceptAllChangesOnSuccess) { ValidateEnvironmentWritesAsync().GetAwaiter().GetResult();PrepareWorkspaceWrites(); return base.SaveChanges(acceptAllChangesOnSuccess); }
    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    { await ValidateEnvironmentWritesAsync(cancellationToken);PrepareWorkspaceWrites(); return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken); }
    private readonly DbContextOptions<AppDbContext> _options;
    private readonly Services.IWindowsGroupDirectory directory;
    public AppDbContext(DbContextOptions<AppDbContext> options,Services.IWindowsGroupDirectory? directory=null) : base(options) { _options = options;this.directory=directory ?? Services.WindowsGroupDirectory.Default; }
    internal Task<IReadOnlySet<string>> DirectoryGroupsAsync(AppUser user,CancellationToken ct=default) {
      return directory.GroupsAsync(user,ct);
    }
    public async Task<bool> EnvironmentAllowedAsync(Target target,WorkspacePermission permission,CancellationToken ct=default) {
      if(ActiveWorkspace is null)return true;
      if((Permissions&permission)!=permission || ActorUserId is null)return false;
      var key=Services.EnvironmentPolicies.EnvironmentKey(target.Environment);
      var policy=await EnvironmentPolicies.AsNoTracking().SingleOrDefaultAsync(p=>p.Environment==key,ct);
      if(policy is null || Services.EnvironmentPolicies.Read(policy).ActionGrants is null)return true;
      var actor=await Users.AsNoTracking().SingleOrDefaultAsync(u=>u.Id==ActorUserId && !u.Disabled,ct);
      if(actor is null)return false;
      return await Services.ProjectAuthorization.EnvironmentAllowedAsync(this,ActiveWorkspace,actor,target.Environment,permission,ct);
    }
    public async Task RequireEnvironmentAsync(Target target,WorkspacePermission permission,CancellationToken ct=default) {
      if(!await EnvironmentAllowedAsync(target,permission,ct))throw new UnauthorizedAccessException("This environment action is not granted to the current account.");
    }
    internal async Task RecordCredentialUseAsync(Guid credentialId, string action)
    {
      if (ActiveWorkspace is null) return;
      await using var audit = new AppDbContext(_options);
      audit.AuditEvents.Add(new AuditEvent { WorkspaceId = ActiveWorkspace, ActorUserId = ActorUserId,
        Action = action, ResourceType = "Credential", ResourceId = credentialId.ToString() });
      await audit.SaveChangesAsync();
    }
    protected override void OnModelCreating(ModelBuilder mb) {
      BackupRetentionModel(mb);
      NotificationModel(mb);
      mb.Entity<ImpactReport>().HasIndex(x=>new{x.WorkspaceId,x.ActorUserId,x.TargetId,x.CreatedAtUtc});
      mb.Entity<ImpactReport>().HasQueryFilter(x=>ActiveWorkspace==null || (x.WorkspaceId ?? "legacy")==ActiveWorkspace && x.ActorUserId==ActorUserId);
      mb.Entity<DriftPolicy>().Property(x=>x.Revision).IsConcurrencyToken();
      mb.Entity<DriftPolicy>().HasOne<SchemaSnapshot>().WithMany().HasForeignKey(x=>x.BaselineSnapshotId).OnDelete(DeleteBehavior.Restrict);
      mb.Entity<DriftPolicy>().HasQueryFilter(x=>ActiveWorkspace==null || (x.WorkspaceId ?? "legacy")==ActiveWorkspace);
      mb.Entity<DriftObservation>().HasOne<DriftPolicy>().WithMany().HasForeignKey(x=>x.PolicyId).OnDelete(DeleteBehavior.Restrict);
      mb.Entity<DriftObservation>().HasOne<SchemaSnapshot>().WithMany().HasForeignKey(x=>x.BaselineSnapshotId).OnDelete(DeleteBehavior.Restrict);
      mb.Entity<DriftObservation>().HasIndex(x=>new{x.WorkspaceId,x.PolicyId,x.TargetId,x.CreatedAtUtc});
      mb.Entity<DriftObservation>().HasQueryFilter(x=>ActiveWorkspace==null || (x.WorkspaceId ?? "legacy")==ActiveWorkspace);
      mb.Entity<DriftDecision>().HasOne<DriftObservation>().WithMany().HasForeignKey(x=>x.ObservationId).OnDelete(DeleteBehavior.Restrict);
      mb.Entity<DriftDecision>().HasIndex(x=>new{x.PolicyId,x.TargetId,x.PolicyRevision});
      mb.Entity<DriftDecision>().HasQueryFilter(x=>ActiveWorkspace==null || (x.WorkspaceId ?? "legacy")==ActiveWorkspace);
      mb.Entity<ConnectionHealth>().HasIndex(x=>new{x.WorkspaceId,x.ActorUserId,x.ProfileId}).IsUnique();
      mb.Entity<ConnectionHealth>().HasQueryFilter(x=>ActiveWorkspace==null || (x.WorkspaceId ?? "legacy")==ActiveWorkspace && x.ActorUserId==ActorUserId);
      mb.Entity<ReleaseReviewEntry>().HasOne<Deployment>().WithMany().HasForeignKey(x=>x.DeploymentId).OnDelete(DeleteBehavior.Restrict);
      mb.Entity<ReleaseReviewEntry>().HasIndex(x=>new{x.DeploymentId,x.AuthorUserId,x.ClientMutationId}).IsUnique();
      mb.Entity<ReleaseReviewEntry>().HasIndex(x=>new{x.DeploymentId,x.Id});
      mb.Entity<ReleaseReviewEntry>().HasQueryFilter(x=>ActiveWorkspace==null || (x.WorkspaceId ?? "legacy")==ActiveWorkspace && Deployments.Any(d=>d.Id==x.DeploymentId));
      mb.Entity<CloneJob>().HasIndex(x=>x.ActiveDestinationKey).IsUnique();
      mb.Entity<CloneJob>().HasIndex(x=>new{x.Status,x.LeaseExpiresAtUtc});
      mb.Entity<CloneJob>().Property(x=>x.ClaimNonce).IsConcurrencyToken();
      mb.Entity<CloneJob>().HasQueryFilter(x=>ActiveWorkspace==null || (x.WorkspaceId ?? "legacy")==ActiveWorkspace);
      mb.Entity<RolloutTemplate>().Property(x=>x.Revision).IsConcurrencyToken();
      mb.Entity<RolloutTemplate>().HasIndex(x=>new{x.WorkspaceId,x.Name}).IsUnique();
      mb.Entity<RolloutTemplate>().HasQueryFilter(x=>ActiveWorkspace==null || (x.WorkspaceId ?? "legacy")==ActiveWorkspace);
      mb.Entity<ReleaseBundle>().HasIndex(x => new { x.WorkspaceId, x.CreatedAtUtc });
      mb.Entity<ReleaseBundle>().HasQueryFilter(x => ActiveWorkspace == null || (x.WorkspaceId ?? "legacy") == ActiveWorkspace);
      mb.Entity<DeploymentPlan>().HasIndex(x => new { x.WorkspaceId, x.CreatedAtUtc });
      mb.Entity<DeploymentPlan>().HasQueryFilter(x => ActiveWorkspace == null || (x.WorkspaceId ?? "legacy") == ActiveWorkspace && (AutomationTargetIds.Length==0 || x.CreatedByUserId==ActorUserId));
      mb.Entity<ValidationEvidence>().HasIndex(x => new {x.DeploymentId,x.TargetId,x.CreatedAtUtc});
      mb.Entity<ValidationEvidence>().HasOne<Deployment>().WithMany().HasForeignKey(x=>x.DeploymentId).OnDelete(DeleteBehavior.Restrict);
      mb.Entity<ValidationEvidence>().HasQueryFilter(x=>ActiveWorkspace==null || Deployments.Any(d=>d.Id==x.DeploymentId));
      mb.Entity<EnvironmentPolicy>().HasIndex(x=>new {x.WorkspaceId,x.Environment}).IsUnique();
      mb.Entity<EnvironmentPolicy>().Property(x=>x.Revision).IsConcurrencyToken();
      mb.Entity<EnvironmentPolicy>().HasQueryFilter(x=>ActiveWorkspace==null || (x.WorkspaceId ?? "legacy")==ActiveWorkspace);
      mb.Entity<DeploymentApproval>().HasIndex(x=>new {x.DeploymentId,x.UserId}).IsUnique();
      mb.Entity<DeploymentApproval>().HasOne<Deployment>().WithMany().HasForeignKey(x=>x.DeploymentId).OnDelete(DeleteBehavior.Restrict);
      mb.Entity<DeploymentApproval>().HasQueryFilter(x=>ActiveWorkspace==null || Deployments.Any(d=>d.Id==x.DeploymentId));
      mb.Entity<Target>().HasKey(x => x.Id);
      mb.Entity<Target>().Property(x => x.Revision).IsConcurrencyToken();
      mb.Entity<Deployment>().HasKey(x => x.Id);
      mb.Entity<DeploymentAttempt>().HasIndex(x => new { x.State, x.LeaseExpiresAtUtc });
      mb.Entity<DeploymentStep>().HasIndex(x => new { x.DeploymentId, x.TargetId, x.StartedAtUtc });
      mb.Entity<DeploymentStep>().HasOne<Deployment>().WithMany().HasForeignKey(x => x.DeploymentId);
      mb.Entity<DeploymentAttempt>().HasOne<Deployment>().WithMany().HasForeignKey(x => x.DeploymentId);
      mb.Entity<Deployment>().Property(x => x.Status).IsConcurrencyToken();
      mb.Entity<Deployment>().Property(x => x.ReconciledAtUtc).IsConcurrencyToken();
      mb.Entity<Deployment>().HasIndex(x => new { x.PipelineId, x.StageIndex });
      mb.Entity<Deployment>().HasIndex(x => new { x.Status, x.ScheduledForUtc });
      mb.Entity<DeploymentLog>().HasKey(x => x.Id);
      mb.Entity<DeploymentLog>().HasIndex(x => new { x.DeploymentId, x.Timestamp });
      mb.Entity<DeploymentScript>().HasKey(x => x.Id);
      mb.Entity<DeploymentScript>().HasIndex(x => new { x.DeploymentId, x.CapturedAt });
      mb.Entity<DeploymentTargetStatus>().HasKey(x => x.Id);
      mb.Entity<DeploymentTargetStatus>().HasIndex(x => new { x.DeploymentId, x.TargetId });
      mb.Entity<DeploymentPipeline>().HasKey(x => x.Id);
      mb.Entity<SchemaSnapshot>().HasKey(x => x.Id);
      mb.Entity<SchemaSnapshot>().HasIndex(x => x.SourceTargetId);
      mb.Entity<SchemaCompareNameOverride>().HasKey(x => x.Id);
      mb.Entity<SchemaCompareNameOverride>().HasIndex(x => new { x.WorkspaceId, x.ObjectKey, x.ConstraintName }).IsUnique();
      mb.Entity<SchemaPollingTask>().HasKey(x => x.Id);
      mb.Entity<SchemaPollingTask>().HasIndex(x => new { x.Enabled, x.NextDueAtUtc });
      mb.Entity<SchemaPollingRun>().HasKey(x => x.Id);
      // A cancelled run must never be revived by a worker saving an earlier state.
      mb.Entity<SchemaPollingRun>().Property(x => x.Status).IsConcurrencyToken();
      // Status alone cannot fence a stalled process: a later owner may return the
      // run to the same status. The claim token identifies the owner.
      mb.Entity<SchemaPollingRun>().Property(x => x.ClaimToken).IsConcurrencyToken();
      mb.Entity<WorkClaim>().HasKey(x => x.Resource);
      mb.Entity<SchemaPollingRun>().HasIndex(x => new { x.TaskId, x.Status, x.StartedAtUtc });
      mb.Entity<AppUser>().HasIndex(x => x.IdentityKey).IsUnique();
      mb.Entity<ProjectMembership>().HasKey(x => new { x.ProjectId, x.UserId });
      mb.Entity<ProjectGroupGrant>().HasKey(x=>new {x.ProjectId,x.GroupSid});
      mb.Entity<ProjectGroupGrant>().HasOne<Project>().WithMany().HasForeignKey(x=>x.ProjectId);
      mb.Entity<ProjectGroupGrant>().Property(x=>x.Revision).IsConcurrencyToken();
      mb.Entity<ProjectMembership>().HasOne<AppUser>().WithMany().HasForeignKey(x => x.UserId);
      mb.Entity<ProjectMembership>().HasOne<Project>().WithMany().HasForeignKey(x => x.ProjectId);
      mb.Entity<UserPreference>().HasKey(x => new { x.UserId, x.Key });
      mb.Entity<QueryHistoryEntry>().HasIndex(x => new { x.OwnerUserId, x.ExecutedAtUtc });
      mb.Entity<UserPreference>().Property(x => x.Revision).IsConcurrencyToken();
      mb.Entity<SavedQuery>().Property(x => x.Revision).IsConcurrencyToken();
      mb.Entity<ConnectionProfile>().Property(x => x.Revision).IsConcurrencyToken();
      mb.Entity<RepositoryCredential>().Property(x => x.Revision).IsConcurrencyToken();
      mb.Entity<ConnectionProfile>().HasOne<Target>().WithMany().HasForeignKey(x => x.TargetId).OnDelete(DeleteBehavior.Cascade);
      mb.Entity<ConnectionProfile>().HasIndex(x => new { x.TargetId, x.OwnerUserId, x.IsService });
      mb.Entity<Target>().HasQueryFilter(x => ActiveWorkspace == null || (x.WorkspaceId ?? "legacy") == ActiveWorkspace && (AutomationTargetIds.Length==0 || AutomationTargetIds.Contains(x.Id)));
      mb.Entity<Deployment>().HasQueryFilter(x => ActiveWorkspace == null || (x.WorkspaceId ?? "legacy") == ActiveWorkspace && (AutomationTargetIds.Length==0 || x.ActorUserId==ActorUserId));
      mb.Entity<DeploymentPipeline>().HasQueryFilter(x => ActiveWorkspace == null || (x.WorkspaceId ?? "legacy") == ActiveWorkspace);
      mb.Entity<SchemaSnapshot>().HasQueryFilter(x => ActiveWorkspace == null || (x.WorkspaceId ?? "legacy") == ActiveWorkspace);
      mb.Entity<SchemaCompareNameOverride>().HasQueryFilter(x => ActiveWorkspace == null || (x.WorkspaceId ?? "legacy") == ActiveWorkspace);
      mb.Entity<SchemaPollingTask>().HasQueryFilter(x => ActiveWorkspace == null || (x.WorkspaceId ?? "legacy") == ActiveWorkspace);
      mb.Entity<ConnectionProfile>().HasQueryFilter(x => ActiveWorkspace == null ||
        ((x.WorkspaceId ?? "legacy") == ActiveWorkspace && (x.OwnerUserId == ActorUserId || x.IsService)));
      mb.Entity<RepositoryCredential>().HasQueryFilter(x => ActiveWorkspace == null ||
        ((x.WorkspaceId ?? "legacy") == ActiveWorkspace && (x.OwnerUserId == ActorUserId || x.IsService)));
      mb.Entity<SavedQuery>().HasQueryFilter(x => ActiveWorkspace == null || (x.WorkspaceId ?? "legacy") == ActiveWorkspace);
      mb.Entity<OwnershipReview>().HasQueryFilter(x => ActiveWorkspace == null || x.WorkspaceId == ActiveWorkspace && x.ActorUserId == ActorUserId);
      mb.Entity<ReferenceDataPreview>().HasQueryFilter(x => ActiveWorkspace == null || x.WorkspaceId == ActiveWorkspace && x.ActorUserId == ActorUserId);
      mb.Entity<GitDelivery>().HasQueryFilter(x => ActiveWorkspace == null || x.WorkspaceId == ActiveWorkspace && x.ActorUserId == ActorUserId);
      mb.Entity<AutomationIdentity>().HasQueryFilter(x=>ActiveWorkspace==null || x.WorkspaceId==ActiveWorkspace);
      mb.Entity<AutomationIdentity>().Property(x=>x.Revision).IsConcurrencyToken();
      mb.Entity<AutomationIdentity>().HasIndex(x=>x.ServiceUserId).IsUnique();
      mb.Entity<ApiSubmission>().HasIndex(x=>new{x.WorkspaceId,x.ActorUserId,x.Operation,x.Key}).IsUnique();
      mb.Entity<ApiSubmission>().HasQueryFilter(x=>ActiveWorkspace==null || x.WorkspaceId==ActiveWorkspace && x.ActorUserId==ActorUserId);
      mb.Entity<QueryHistoryEntry>().HasQueryFilter(x => ActiveWorkspace == null || x.WorkspaceId == ActiveWorkspace && x.OwnerUserId == ActorUserId);
      mb.Entity<AuditEvent>().HasQueryFilter(x => ActiveWorkspace == null || (x.WorkspaceId ?? "legacy") == ActiveWorkspace);
      mb.Entity<UserPreference>().HasQueryFilter(x => ActiveWorkspace == null || x.UserId == ActorUserId);
      mb.Entity<DeploymentLog>().HasQueryFilter(x => ActiveWorkspace == null || Deployments.Any(d => d.Id == x.DeploymentId));
      mb.Entity<DeploymentAttempt>().HasQueryFilter(x => ActiveWorkspace == null || Deployments.Any(d => d.Id == x.DeploymentId));
      mb.Entity<DeploymentStep>().HasQueryFilter(x => ActiveWorkspace == null || Deployments.Any(d => d.Id == x.DeploymentId));
      mb.Entity<DeploymentScript>().HasQueryFilter(x => ActiveWorkspace == null || Deployments.Any(d => d.Id == x.DeploymentId));
      mb.Entity<DeploymentTargetStatus>().HasQueryFilter(x => ActiveWorkspace == null || Deployments.Any(d => d.Id == x.DeploymentId));
      mb.Entity<SchemaPollingRun>().HasQueryFilter(x => ActiveWorkspace == null || SchemaPollingTasks.Any(t => t.Id == x.TaskId));
    }
  }
}
