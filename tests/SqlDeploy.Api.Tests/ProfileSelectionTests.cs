using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class ProfileSelectionTests
{
    [Fact]
    public async Task ExplicitBindingSelectsExactEntryAndRejectsOtherOwnersTargetsPurposesAndExpiredGrants()
    {
        using var factory = new TestAppDb(); var user = Guid.NewGuid(); var crypto = TestAppDb.NewCrypto();
        await using var db = factory.CreateDbContext(); db.UseWorkspace("project:test", user);
        var target = new Target(); var otherTarget = new Target();
        var read = new ConnectionProfile { TargetId = target.Id, OwnerUserId = user, Purpose = "ReadOnly", EncryptedSecret = crypto.Encrypt("read"), AllowBackgroundUse = true };
        var write = new ConnectionProfile { TargetId = target.Id, OwnerUserId = user, EncryptedSecret = crypto.Encrypt("write"), AllowBackgroundUse = true, HeaderColor = "#112233" };
        var foreign = new ConnectionProfile { TargetId = target.Id, OwnerUserId = Guid.NewGuid(), EncryptedSecret = crypto.Encrypt("foreign") };
        db.AddRange(target, otherTarget, read, write, foreign); await db.SaveChangesAsync();
        Assert.Equal("write", await db.ConnectionAsync(target, crypto, profileId: write.Id));
        Assert.Equal(write.Id, target.ConnectionContext!.EntryId);
        Assert.Equal("#112233", target.ConnectionContext.HeaderColor);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => db.ConnectionAsync(target, crypto, "Write", profileId: read.Id));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => db.ConnectionAsync(target, crypto, profileId: foreign.Id));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => db.ConnectionAsync(otherTarget, crypto, profileId: write.Id));
        db.SelectedProfiles = new Dictionary<Guid, Guid> { [target.Id] = write.Id };
        var binding = Assert.Single(await db.BindProfilesAsync([target.Id])); Assert.Equal(write.Id, binding.ProfileId);
        write.ExpiresAtUtc = DateTime.UtcNow.AddSeconds(-1); await db.SaveChangesAsync();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => db.ConnectionAsync(target, crypto));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => ExecutionAccess.TargetsAsync(db, [target.Id], System.Text.Json.JsonSerializer.Serialize(new[] { binding }), true));
        write.ExpiresAtUtc = null; write.AllowBackgroundUse = false; await db.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.BindProfilesAsync([target.Id]));
        Assert.Equal("write", await db.ConnectionAsync(target, crypto));
    }

    [Fact]
    public async Task QueryRoleCannotUseServiceWriteCredentialsThroughBackgroundReadBinding()
    {
        using var factory = new TestAppDb(); await using var db = factory.CreateDbContext();
        const string scope="project:test";
        var target = new Target {WorkspaceId=scope}; var service = new ConnectionProfile {WorkspaceId=scope, TargetId = target.Id, IsService = true, AllowBackgroundUse = true };
        db.AddRange(target, service); await db.SaveChangesAsync();
        db.ChangeTracker.Clear();db.UseWorkspace(scope, Guid.NewGuid(), WorkspacePermission.View | WorkspacePermission.Query);
        service=await db.ConnectionProfiles.SingleAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.BindProfilesAsync([target.Id], false));
        service.Purpose = "ReadOnly"; await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>db.SaveChangesAsync());db.ChangeTracker.Clear();
        await using(var administrator=factory.CreateDbContext()){var row=await administrator.ConnectionProfiles.SingleAsync();row.Purpose="ReadOnly";await administrator.SaveChangesAsync();}
        Assert.Equal(service.Id, Assert.Single(await db.BindProfilesAsync([target.Id], false)).ProfileId);
    }
}
