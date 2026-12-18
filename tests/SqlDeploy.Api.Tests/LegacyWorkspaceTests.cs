using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class LegacyWorkspaceTests
{
    [Theory]
    [InlineData("EXAMPLE\\migration-operator", "example\\MIGRATION-OPERATOR", true)]
    [InlineData("EXAMPLE\\migration-operator", "OTHER\\migration-operator", false)]
    [InlineData("EXAMPLE\\migration-operator", "migration-operator", false)]
    [InlineData("EXAMPLE\\migration-operator", "EXAMPLE\\alice", false)]
    [InlineData(null, "EXAMPLE\\migration-operator", false)]
    public void MigrationPermissionUsesExactAuthenticatedAccount(string? configuredAccount, string name, bool expected)
    {
        var claim = new Claim(ClaimTypes.Name, name);
        Assert.Equal(expected, LegacyWorkspaceService.IsMigrationUser(new(new ClaimsIdentity([claim], "Windows")), configuredAccount));
        Assert.False(LegacyWorkspaceService.IsMigrationUser(new(new ClaimsIdentity([claim])), configuredAccount));
    }

    [Fact]
    public async Task ImportPreservesAllResourcesCredentialsAndHistoryThenRemovesOnlyLegacyCopies()
    {
        using var app = new TestAppDb(); using var folder = new TempFolder(); var crypto = TestAppDb.NewCrypto();
        var user = Guid.NewGuid(); var destination = "user:" + user;
        var target = new Target { WorkspaceId = "legacy", Name = "Legacy" };
        var deployment = new Deployment { WorkspaceId = "legacy", TargetIds = [target.Id], Status = "Succeeded", RequestedBy = "Original requester" };
        var task = new SchemaPollingTask { WorkspaceId = "legacy", TargetId = target.Id };
        var profile = new ConnectionProfile { WorkspaceId = "legacy", TargetId = target.Id, IsService = true,
            EncryptedSecret = crypto.Encrypt("Server=legacy;Password=secret"), AllowBackgroundUse = true };
        var repository = new RepositoryCredential { WorkspaceId = "legacy", OwnerUserId = Guid.NewGuid(),
            EncryptedSecret = crypto.Encrypt("repository-token"), AllowBackgroundUse = true };
        var personal = new Target { WorkspaceId = destination, Name = "Existing" };
        var existingProfile = new ConnectionProfile { WorkspaceId = destination, TargetId = personal.Id, OwnerUserId = user, AllowBackgroundUse = true };
        var other = new Target { WorkspaceId = "project:" + Guid.NewGuid(), Name = "Other project" };
        await using (var seed = app.CreateDbContext())
        {
            seed.AddRange(target, deployment, task, profile, repository, personal, existingProfile, other,
                new DeploymentPipeline { WorkspaceId = "legacy" }, new SchemaSnapshot { WorkspaceId = "legacy", SourceTargetId = target.Id },
                new SchemaCompareNameOverride { WorkspaceId = "legacy", ObjectKey = "Table|dbo|Example", ConstraintName = "PK_Example" },
                new SavedQuery { WorkspaceId = "legacy", Name = "Saved", Sql = "SELECT 1" },
                new QueryHistoryEntry { WorkspaceId = "legacy", OwnerUserId = Guid.NewGuid(), Sql = "SELECT 2" },
                new AuditEvent { WorkspaceId = "legacy", Action = "OriginalEvent" },
                new DeploymentLog { DeploymentId = deployment.Id, Message = "Original log" },
                new DeploymentScript { DeploymentId = deployment.Id, Sql = "SELECT 3" },
                new DeploymentAttempt { DeploymentId = deployment.Id, State = "Succeeded" },
                new DeploymentStep { DeploymentId = deployment.Id, State = StepStates.Committed },
                new DeploymentTargetStatus { DeploymentId = deployment.Id, TargetId = target.Id },
                new SchemaPollingRun { TaskId = task.Id, Status = "Published" });
            await seed.SaveChangesAsync();
        }
        var source = folder.Write("001_legacy.sql", "SELECT 1");
        MigrationMetadataStore.Write(folder.Migrations, new() { ["001_legacy.sql"] = new("Legacy topic", "1.0", 2) });
        var service = new LegacyWorkspaceService(app, new TestWebEnvironment(folder.Path));
        Assert.Throws<InvalidOperationException>(() => service.Destroy(user));
        service.Import(user); service.Import(user);
        string copy;
        await using (var verify = app.CreateDbContext())
        {
            verify.UseWorkspace(destination, user);
            Assert.Equal(2, await verify.Targets.CountAsync());
            Assert.Equal("Original requester", (await verify.Deployments.SingleAsync()).RequestedBy);
            Assert.Single(await verify.DeploymentPipelines.ToListAsync());
            Assert.Single(await verify.SchemaSnapshots.ToListAsync());
            Assert.Single(await verify.SchemaCompareNameOverrides.ToListAsync());
            Assert.Single(await verify.SchemaPollingTasks.ToListAsync());
            Assert.Single(await verify.SavedQueries.ToListAsync());
            Assert.Equal(user, (await verify.QueryHistory.SingleAsync()).OwnerUserId);
            Assert.Equal("Original log", (await verify.DeploymentLogs.SingleAsync()).Message);
            Assert.Single(await verify.DeploymentScripts.ToListAsync());
            Assert.Single(await verify.DeploymentAttempts.ToListAsync());
            Assert.Single(await verify.DeploymentSteps.ToListAsync());
            Assert.Single(await verify.DeploymentTargetStatuses.ToListAsync());
            Assert.Single(await verify.SchemaPollingRuns.ToListAsync());
            var imported = await verify.ConnectionProfiles.SingleAsync(p => p.Id == profile.Id);
            Assert.Equal(user, imported.OwnerUserId); Assert.False(imported.IsService); Assert.False(imported.AllowBackgroundUse);
            Assert.Equal("Server=legacy;Password=secret", crypto.Decrypt(imported.EncryptedSecret));
            var importedRepository = await verify.RepositoryCredentials.SingleAsync();
            Assert.Equal(user, importedRepository.OwnerUserId); Assert.False(importedRepository.IsService); Assert.False(importedRepository.AllowBackgroundUse);
            Assert.Equal("repository-token", crypto.Decrypt(importedRepository.EncryptedSecret));
            Assert.True((await verify.ConnectionProfiles.SingleAsync(p => p.Id == existingProfile.Id)).AllowBackgroundUse);
            Assert.Equal(existingProfile.Revision, (await verify.ConnectionProfiles.SingleAsync(p => p.Id == existingProfile.Id)).Revision);
            copy = Path.Combine(verify.MigrationPath(folder.Path), Path.GetFileName(source));
        }
        Assert.True(File.Exists(source)); Assert.Equal(File.ReadAllText(source), File.ReadAllText(copy));
        var importedScript = Assert.Single(new MigrationParser().Load(Path.GetDirectoryName(copy)!));
        Assert.Equal(("Legacy topic", "1.0", 2), (importedScript.Topic, importedScript.ReleaseVersion, importedScript.Step));
        service.Destroy(user); service.Destroy(user);
        Assert.False(File.Exists(source)); Assert.Equal("SELECT 1", File.ReadAllText(copy));
        await using (var verify = app.CreateDbContext())
        {
            Assert.NotNull((await verify.LegacyWorkspaceStates.SingleAsync()).DestroyedAtUtc);
            Assert.Equal(other.WorkspaceId, (await verify.Targets.SingleAsync(t => t.Id == other.Id)).WorkspaceId);
            Assert.Equal(1, await verify.AuditEvents.CountAsync(e => e.Action == "ImportLegacyWorkspace"));
            Assert.Equal(1, await verify.AuditEvents.CountAsync(e => e.Action == "DestroyLegacyWorkspace"));
            await WorkspaceBootstrap.MigrateSecretsAsync(verify);
            Assert.DoesNotContain(await verify.Targets.ToListAsync(), t => t.WorkspaceId == "legacy");
        }
        await using var stale = app.CreateDbContext(); stale.UseWorkspace("legacy", user);
        stale.Targets.Add(new Target { Name = "Stale client" });
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => stale.SaveChangesAsync());
        await using var execution = app.CreateDbContext();
        var admin = new AppUser { IdentityKey = "test:admin", LegacyAdministrator = true };
        execution.Users.Add(admin); await execution.SaveChangesAsync();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => ExecutionAccess.ApplyAsync(execution, "legacy", admin.Id, WorkspacePermission.Query));
        Assert.Empty(await WorkspaceLogRecipients.ResolveAsync(execution, "legacy"));
    }

    [Theory]
    [InlineData("Running")]
    [InlineData("Queued")]
    [InlineData("Scheduled")]
    [InlineData("PendingApproval")]
    [InlineData("Blocked")]
    [InlineData("NeedsReconciliation")]
    [InlineData("PartiallyApplied")]
    [InlineData("RollbackFailed")]
    public async Task ImportRejectsOutstandingDeploymentsWithoutMovingAnything(string status)
    {
        using var app = new TestAppDb(); using var folder = new TempFolder();
        await using var db = app.CreateDbContext();
        db.AddRange(new Target { WorkspaceId = "legacy" }, new Deployment { WorkspaceId = "legacy", Status = status });
        await db.SaveChangesAsync();
        var service = new LegacyWorkspaceService(app, new TestWebEnvironment(folder.Path));
        Assert.Throws<InvalidOperationException>(() => service.Import(Guid.NewGuid()));
        Assert.Equal("legacy", (await db.Targets.AsNoTracking().SingleAsync()).WorkspaceId);
        Assert.Empty(await db.LegacyWorkspaceStates.ToListAsync());
    }

    [Fact]
    public async Task DestroyRemovesVerifiedReadOnlySqlAndKeepsTheRuntimeDirectory()
    {
        using var app = new TestAppDb(); using var folder = new TempFolder(); var user = Guid.NewGuid();
        var source = folder.Write("001_readonly.sql", "SELECT 1");
        var service = new LegacyWorkspaceService(app, new TestWebEnvironment(folder.Path));
        service.Import(user);
        using var personal = app.CreateDbContext(); personal.UseWorkspace("user:" + user, user);
        var copy = Path.Combine(personal.MigrationPath(folder.Path), "001_readonly.sql");
        File.SetAttributes(copy, File.GetAttributes(copy) | FileAttributes.ReadOnly);
        File.SetAttributes(source, File.GetAttributes(source) | FileAttributes.ReadOnly);
        try
        {
            service.Destroy(user);
            Assert.False(File.Exists(source));
            Assert.True(Directory.Exists(folder.Migrations));
            Assert.Equal("SELECT 1", File.ReadAllText(copy));
            Assert.False(File.GetAttributes(copy).HasFlag(FileAttributes.ReadOnly));
            Assert.NotNull((await personal.LegacyWorkspaceStates.SingleAsync()).DestroyedAtUtc);
        }
        finally
        {
            if (File.Exists(source)) File.SetAttributes(source, FileAttributes.Normal);
            File.SetAttributes(copy, FileAttributes.Normal);
        }
    }

    [Fact]
    public async Task LockedLegacyFileHasAnActionableErrorAndRemovalCanBeRetried()
    {
        if (!OperatingSystem.IsWindows()) return; // Windows sharing modes determine whether deletion is allowed.
        using var app = new TestAppDb(); using var folder = new TempFolder(); var user = Guid.NewGuid();
        var source = folder.Write("001_locked.sql", "SELECT 1");
        var service = new LegacyWorkspaceService(app, new TestWebEnvironment(folder.Path));
        service.Import(user);
        using (var locked = File.Open(source, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var error = Assert.Throws<InvalidOperationException>(() => service.Destroy(user));
            Assert.Contains("001_locked.sql", error.Message);
            Assert.Contains("IIS app pool", error.Message);
            Assert.IsType<IOException>(error.InnerException);
            await using var verify = app.CreateDbContext();
            Assert.Null((await verify.LegacyWorkspaceStates.SingleAsync()).DestroyedAtUtc);
            Assert.True(File.Exists(source));
        }
        service.Destroy(user);
        await using var retired = app.CreateDbContext();
        Assert.NotNull((await retired.LegacyWorkspaceStates.SingleAsync()).DestroyedAtUtc);
    }

    [Fact]
    public void ImportCreatesWritablePersonalCopiesOfReadOnlyLegacySql()
    {
        using var app = new TestAppDb(); using var folder = new TempFolder(); var user = Guid.NewGuid();
        var source = folder.Write("001_readonly.sql", "SELECT 1");
        File.SetAttributes(source, File.GetAttributes(source) | FileAttributes.ReadOnly);
        try
        {
            new LegacyWorkspaceService(app, new TestWebEnvironment(folder.Path)).Import(user);
            using var personal = app.CreateDbContext(); personal.UseWorkspace("user:" + user, user);
            var copy = Path.Combine(personal.MigrationPath(folder.Path), "001_readonly.sql");
            try
            {
                Assert.False(File.GetAttributes(copy).HasFlag(FileAttributes.ReadOnly));
                File.WriteAllText(copy, "SELECT 2");
                Assert.Equal("SELECT 1", File.ReadAllText(source));
            }
            finally { File.SetAttributes(copy, FileAttributes.Normal); }
        }
        finally { File.SetAttributes(source, FileAttributes.Normal); }
    }

    [Theory]
    [InlineData(true, "Published")]
    [InlineData(false, "Capturing")]
    [InlineData(false, "Publishing")]
    [InlineData(false, "Pending")]
    public async Task ImportRejectsActiveGitSync(bool enabled, string status)
    {
        using var app = new TestAppDb(); using var folder = new TempFolder();
        await using var db = app.CreateDbContext();
        var task = new SchemaPollingTask { WorkspaceId = "legacy", Enabled = enabled };
        db.AddRange(task, new SchemaPollingRun { TaskId = task.Id, Status = status }); await db.SaveChangesAsync();
        var service = new LegacyWorkspaceService(app, new TestWebEnvironment(folder.Path));
        Assert.Throws<InvalidOperationException>(() => service.Import(Guid.NewGuid()));
        Assert.Empty(await db.LegacyWorkspaceStates.ToListAsync());
    }

    [Theory]
    [InlineData("001_legacy.sql")]
    [InlineData("001_personal.sql")]
    public async Task FileConflictsRollBackImportAndChangedCopiesPreventDestruction(string existingName)
    {
        using var app = new TestAppDb(); using var folder = new TempFolder(); var user = Guid.NewGuid();
        await using var db = app.CreateDbContext();
        db.Targets.Add(new Target { WorkspaceId = "legacy" }); await db.SaveChangesAsync();
        var source = folder.Write("001_legacy.sql", "Legacy SQL");
        using var personal = app.CreateDbContext(); personal.UseWorkspace("user:" + user, user);
        var directory = personal.MigrationPath(folder.Path); Directory.CreateDirectory(directory);
        var conflict = Path.Combine(directory, existingName); File.WriteAllText(conflict, "Personal SQL");
        var service = new LegacyWorkspaceService(app, new TestWebEnvironment(folder.Path));
        Assert.Throws<InvalidOperationException>(() => service.Import(user));
        Assert.Equal("Personal SQL", File.ReadAllText(conflict));
        Assert.Equal("legacy", (await db.Targets.AsNoTracking().SingleAsync()).WorkspaceId);
        Assert.Empty(await db.LegacyWorkspaceStates.ToListAsync());
        File.Delete(conflict); service.Import(user);
        var copy = Path.Combine(directory, "001_legacy.sql"); File.WriteAllText(copy, "Edited SQL");
        Assert.Throws<InvalidOperationException>(() => service.Destroy(user)); Assert.True(File.Exists(source));
        File.WriteAllText(copy, "Legacy SQL");
        db.AuditEvents.Add(new AuditEvent { WorkspaceId = "legacy" }); await db.SaveChangesAsync();
        Assert.Throws<InvalidOperationException>(() => service.Destroy(user)); Assert.True(File.Exists(source));
    }
}
