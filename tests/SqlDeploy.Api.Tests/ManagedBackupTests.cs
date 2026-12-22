using System.IO.Compression;
using System.Text;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class ManagedBackupTests
{
    private const string Passphrase="recovery-fixture-passphrase-42";
    [Fact]
    public async Task BackupAndOfflineRecoveryPreserveKeyAndMigrationsAndQuarantineRestoredWork()
    {
        using var factory=new TestAppDb();using var folder=new TempFolder();var crypto=TestAppDb.NewCrypto();var actor=Guid.NewGuid();var target=new Target{WorkspaceId="user:"+actor,Name="fixture"};var profile=new ConnectionProfile{WorkspaceId=target.WorkspaceId,TargetId=target.Id,EncryptedSecret=crypto.Encrypt("Server=fixture;Password=credential-secret"),AllowBackgroundUse=true};var deployment=new Deployment{WorkspaceId=target.WorkspaceId,TargetIds=[target.Id],Status="Queued"};
        await using(var seed=factory.CreateDbContext()){seed.AddRange(target,profile,deployment,new RepositoryCredential{WorkspaceId=target.WorkspaceId,EncryptedSecret=crypto.Encrypt("repository-secret"),AllowBackgroundUse=true},new AutomationIdentity{WorkspaceId=target.WorkspaceId});await seed.SaveChangesAsync();}
        var migrations=Path.Combine(folder.Path,"Migrations");Directory.CreateDirectory(migrations);File.WriteAllText(Path.Combine(migrations,"0001_fixture.sql"),"-- +migrate Up\nSELECT 'migration-private-text';");MigrationMetadataStore.Write(migrations,new(){{"0001_fixture.sql",new("topic","v1",1)}});
        var service=new ManagedBackupService(factory,crypto,new TestWebEnvironment(folder.Path));var backup=await service.CreateAsync(actor,Passphrase,CancellationToken.None);Assert.Equal("Ready",backup.Status);var bytes=File.ReadAllBytes(service.PathFor(backup.Id));Assert.DoesNotContain("credential-secret",Encoding.UTF8.GetString(bytes));Assert.DoesNotContain("migration-private-text",Encoding.UTF8.GetString(bytes));
        var exercise=await service.ExerciseAsync(backup.Id,actor,Passphrase,CancellationToken.None);Assert.Equal(2,exercise.CredentialsDecrypted);Assert.Equal(1,exercise.MigrationFiles);Assert.Equal("Verified",exercise.Outcome);
        var restored=Path.Combine(folder.Path,"restored");var result=ManagedBackupService.RestoreOffline(service.PathFor(backup.Id),restored,Passphrase);Assert.Equal(2,result.CredentialsDecrypted);Assert.Equal("topic",MigrationMetadataStore.Read(Path.Combine(restored,"Migrations"))["0001_fixture.sql"].Topic);
        var keyFile=Path.Combine(restored,"recovered-key.b64");if(OperatingSystem.IsWindows()){var security=new FileInfo(keyFile).GetAccessControl();Assert.True(security.AreAccessRulesProtected);using var identity=System.Security.Principal.WindowsIdentity.GetCurrent();var sid=identity.User;var access=security.GetAccessRules(true,true,typeof(System.Security.Principal.SecurityIdentifier)).Cast<System.Security.AccessControl.FileSystemAccessRule>().ToArray();Assert.NotEmpty(access);foreach(var rule in access){Assert.Equal(sid,rule.IdentityReference);Assert.False(rule.IsInherited);}}else Assert.Equal(UnixFileMode.UserRead|UnixFileMode.UserWrite,File.GetUnixFileMode(keyFile));
        using(var db=new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite("Data Source="+Path.Combine(restored,"metadata.db")+";Pooling=False").Options)){Assert.Equal("NeedsReconciliation",(await db.Deployments.SingleAsync()).Status);Assert.False((await db.ConnectionProfiles.SingleAsync()).AllowBackgroundUse);Assert.True((await db.AutomationIdentities.SingleAsync()).Disabled);Assert.Null((await db.RecoveryHolds.SingleAsync()).ReviewedAtUtc);}
        var reviewFile=Path.Combine(folder.Path,"completed-review.txt");File.WriteAllText(reviewFile,"Fixture account, grants and database receipts have been reconciled.");ManagedBackupService.ReleaseHold(Path.Combine(restored,"metadata.db"),reviewFile);
        using(var db=new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite("Data Source="+Path.Combine(restored,"metadata.db")+";Pooling=False").Options)){Assert.NotNull((await db.RecoveryHolds.SingleAsync()).ReviewedAtUtc);Assert.Equal("NeedsReconciliation",(await db.Deployments.SingleAsync()).Status);Assert.False((await db.ConnectionProfiles.SingleAsync()).AllowBackgroundUse);}
        await using var live=factory.CreateDbContext();Assert.Equal("Queued",(await live.Deployments.SingleAsync()).Status);Assert.True((await live.ConnectionProfiles.SingleAsync()).AllowBackgroundUse);Assert.Single(await live.BackupRecoveryEvidence.ToArrayAsync());Assert.Empty(Directory.GetDirectories(service.Root));
    }
    [Fact]
    public async Task AuthenticationFailuresAndNonemptyDestinationsNeverOverwriteExistingFiles()
    {
        using var factory=new TestAppDb();using var folder=new TempFolder();var service=new ManagedBackupService(factory,TestAppDb.NewCrypto(),new TestWebEnvironment(folder.Path));var backup=await service.CreateAsync(Guid.NewGuid(),Passphrase,CancellationToken.None);var destination=Path.Combine(folder.Path,"recovery");
        Assert.Throws<InvalidOperationException>(()=>ManagedBackupService.RestoreOffline(service.PathFor(backup.Id),destination,"incorrect-passphrase"));Assert.False(Directory.Exists(destination));
        Directory.CreateDirectory(destination);var marker=Path.Combine(destination,"keep.txt");File.WriteAllText(marker,"unchanged");Assert.Throws<InvalidOperationException>(()=>ManagedBackupService.RestoreOffline(service.PathFor(backup.Id),destination,Passphrase));Assert.Equal("unchanged",File.ReadAllText(marker));
        var bytes=File.ReadAllBytes(service.PathFor(backup.Id));bytes[^1]^=1;var corrupt=Path.Combine(folder.Path,"corrupt.sdbak");File.WriteAllBytes(corrupt,bytes);Assert.Throws<InvalidOperationException>(()=>ManagedBackupService.RestoreOffline(corrupt,Path.Combine(folder.Path,"corrupt-output"),Passphrase));Assert.False(Directory.Exists(Path.Combine(folder.Path,"corrupt-output")));
    }
    [Fact]
    public void EncryptedArchivesStillRejectTraversalBeforeExtraction()
    {
        using var folder=new TempFolder();using var buffer=new MemoryStream();using(var zip=new ZipArchive(buffer,ZipArchiveMode.Create,true)){foreach(var path in new[]{"metadata.db","recovered-key.b64","../escaped.sql"}){using var writer=new StreamWriter(zip.CreateEntry(path).Open());writer.Write("fixture");}}
        var archive=Path.Combine(folder.Path,"malformed.sdbak");File.WriteAllBytes(archive,ManagedBackupService.Protect(buffer.ToArray(),Passphrase));var output=Path.Combine(folder.Path,"output");Assert.Throws<InvalidOperationException>(()=>ManagedBackupService.RestoreOffline(archive,output,Passphrase));Assert.False(Directory.Exists(output));Assert.False(File.Exists(Path.Combine(folder.Path,"escaped.sql")));
    }

    [Fact]
    public async Task AnArchiveIsCompactAndHoldsNoRemovedText()
    {
        using var folder=new TempFolder();using var store=new WorkClaimTests.Store();
        Directory.CreateDirectory(folder.Migrations);
        var service=new ManagedBackupService(store,TestAppDb.NewCrypto(),new TestWebEnvironment(folder.Path));
        var removed="UPDATE dbo.Orders SET Note = N'removed by retention';";
        await using(var db=store.CreateDbContext())
        {
            for(var i=0;i<500;i++)db.DeploymentScripts.Add(new(){DeploymentId=Guid.NewGuid(),Sql=string.Concat(Enumerable.Repeat(removed,40)),TargetName="kept"});
            await db.SaveChangesAsync();
            await db.DeploymentScripts.ExecuteUpdateAsync(s=>s.SetProperty(x=>x.Sql,""));
        }
        Assert.Contains(removed,System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(store.Root,"app.db"))));

        var backup=await service.CreateAsync(Guid.NewGuid(),Passphrase,CancellationToken.None);
        var restored=Path.Combine(folder.Path,"restored");ManagedBackupService.RestoreOffline(service.PathFor(backup.Id),restored,Passphrase);

        var bytes=File.ReadAllBytes(Path.Combine(restored,"metadata.db"));
        Assert.DoesNotContain(removed,System.Text.Encoding.UTF8.GetString(bytes));
        Assert.True(bytes.Length<new FileInfo(Path.Combine(store.Root,"app.db")).Length/2);
        await using var check=new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite($"Data Source={Path.Combine(restored,"metadata.db")};Pooling=False").Options);
        Assert.Equal(500,await check.DeploymentScripts.CountAsync(s=>s.TargetName=="kept"));
    }
}
