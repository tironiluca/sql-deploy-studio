using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class WorkspaceMigrationTests
{
    [Fact]
    public async Task NotificationUpgradeBackfillsStableCursorsForExistingLogs()
    {
        using var folder=new TempFolder();var options=new DbContextOptionsBuilder<AppDbContext>().UseSqlite("Data Source="+Path.Combine(folder.Path,"logs.db")).Options;await using var db=new AppDbContext(options);
        await db.GetService<IMigrator>().MigrateAsync("20261020081405_AddPrivateImpactReports");var deployment=Guid.NewGuid();var log=Guid.NewGuid();
        await db.Database.ExecuteSqlRawAsync("INSERT INTO DeploymentLogs (Id,DeploymentId,TargetId,Timestamp,Level,Message) VALUES ({0},{1},{2},{3},'info','retained before upgrade')",log,deployment,Guid.Empty,DateTime.UtcNow);
        await DatabaseInitializer.EnsureMigratedAsync(db);var cursor=await db.DeploymentLogCursors.SingleAsync();Assert.True(cursor.Id>0);Assert.Equal(log,cursor.DeploymentLogId);
        db.DeploymentLogs.Add(new(){DeploymentId=deployment,Message="new line"});await db.SaveChangesAsync();Assert.True((await db.DeploymentLogCursors.MaxAsync(c=>c.Id))>cursor.Id);
    }
    [Fact]
    public async Task ExistingQueriesAndHistoryReceiveEmptyDefinitionsOnUpgrade()
    {
        using var folder = new TempFolder();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite("Data Source="+Path.Combine(folder.Path,"assets.db")).Options;
        await using var db = new AppDbContext(options);
        await db.GetService<IMigrator>().MigrateAsync("20261019064339_AddProjectGroupAndEnvironmentAccess");
        await db.Database.ExecuteSqlRawAsync("INSERT INTO SavedQueries (Id,WorkspaceId,Name,Sql,Revision,UpdatedAtUtc) VALUES ({0},'legacy','Old','SELECT 1','r1',{1})",Guid.NewGuid(),DateTime.UtcNow);
        await db.Database.ExecuteSqlRawAsync("INSERT INTO QueryHistory (Id,WorkspaceId,OwnerUserId,Sql,TargetIdsJson,FailedTargets,ExecutedAtUtc,ProfileBindingsJson) VALUES ({0},'legacy',{1},'SELECT 1','[]',0,{2},'[]')",Guid.NewGuid(),Guid.NewGuid(),DateTime.UtcNow);
        await DatabaseInitializer.EnsureMigratedAsync(db);
        var saved = await db.SavedQueries.SingleAsync();
        Assert.Equal("Query",saved.Kind);Assert.Empty(saved.Parameters);Assert.Equal("SELECT 1",saved.Sql);
        Assert.Empty((await db.QueryHistory.SingleAsync()).Parameters);
    }
    [Fact]
    public async Task LegacyRetirementPersistsInMigratedDatabaseAfterRestart()
    {
        using var folder = new TempFolder();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite("Data Source=" + Path.Combine(folder.Path, "app.db")).Options;
        var factory = new FileDatabaseFactory(options);
        await using (var db = factory.CreateDbContext())
        {
            await db.GetService<IMigrator>().MigrateAsync("20261016065735_AddDurableMigrationSteps");
            await DatabaseInitializer.EnsureMigratedAsync(db);
            db.Targets.Add(new SqlDeploy.Api.Models.Target { Name = "Old connection" });
            await db.SaveChangesAsync();
            await WorkspaceBootstrap.MigrateSecretsAsync(db);
        }
        var user = Guid.NewGuid();
        var service = new LegacyWorkspaceService(factory, new TestWebEnvironment(folder.Path));
        service.Import(user); service.Destroy(user);
        await using var restarted = new AppDbContext(options);
        await DatabaseInitializer.EnsureMigratedAsync(restarted);
        await WorkspaceBootstrap.MigrateSecretsAsync(restarted);
        Assert.NotNull((await restarted.LegacyWorkspaceStates.SingleAsync()).DestroyedAtUtc);
        Assert.Equal("user:" + user, (await restarted.Targets.SingleAsync()).WorkspaceId);
    }

    [Fact]
    public async Task LegacyUpgradeAndMetadataRestorePreserveCredentialsAndHistory()
    {
        using var folder=new TempFolder(); var crypto=TestAppDb.NewCrypto();var target=Guid.NewGuid();var deployment=Guid.NewGuid();
        var path=Path.Combine(folder.Path,"app.db");var backupPath=Path.Combine(folder.Path,"backup.db");
        var options=new DbContextOptionsBuilder<AppDbContext>().UseSqlite("Data Source="+path).Options;
        await using(var db=new AppDbContext(options))
        {
            await db.GetService<IMigrator>().MigrateAsync("20261015113744_AddScheduledDeploymentsAndOutOfBand");
            var legacyCipher=crypto.Encrypt("Server=legacy;Database=example;Password=old-secret")[3..];
            await db.Database.ExecuteSqlRawAsync("INSERT INTO Targets (Id,Name,EncryptedConnectionString,Tags,CreatedAt) VALUES ({0},'Legacy',{1},'[]',{2})",target,legacyCipher,DateTime.UtcNow);
            await db.Database.ExecuteSqlRawAsync("INSERT INTO Deployments (Id,CreatedAt,RequestedBy,Mode,Versions,TargetIds,Status) VALUES ({0},{1},'original requester',0,'[]','[]','Succeeded')",deployment,DateTime.UtcNow);
            await DatabaseInitializer.EnsureMigratedAsync(db);await WorkspaceBootstrap.MigrateSecretsAsync(db);
            var saved=await db.Targets.SingleAsync();var profile=await db.ConnectionProfiles.SingleAsync();
            Assert.Equal("sqlserver", saved.Engine);
            Assert.Equal(target,saved.Id);Assert.Equal("legacy",saved.WorkspaceId);Assert.Equal("",saved.EncryptedConnectionString);
            Assert.False(profile.AllowBackgroundUse);Assert.True(profile.IsService);
            Assert.Equal("Server=legacy;Database=example;Password=old-secret",crypto.Decrypt(profile.EncryptedSecret));
            Assert.Equal(deployment,(await db.Deployments.SingleAsync()).Id);
            await WorkspaceBootstrap.MigrateSecretsAsync(db);Assert.Single(await db.ConnectionProfiles.ToListAsync());
        }
        using(var source=new SqliteConnection("Data Source="+path))
        using(var backup=new SqliteConnection("Data Source="+backupPath))
        {source.Open();backup.Open();source.BackupDatabase(backup);}
        await using var restored=new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite("Data Source="+backupPath).Options);
        Assert.Equal(target,(await restored.Targets.SingleAsync()).Id);
        Assert.Equal("original requester",(await restored.Deployments.SingleAsync()).RequestedBy);
        Assert.Equal("Server=legacy;Database=example;Password=old-secret",crypto.Decrypt((await restored.ConnectionProfiles.SingleAsync()).EncryptedSecret));
    }

    private sealed class FileDatabaseFactory(DbContextOptions<AppDbContext> options) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(options);
    }
}
