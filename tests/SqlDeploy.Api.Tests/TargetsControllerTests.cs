using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SqlDeploy.Api.Controllers;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class TargetsControllerTests : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly AppDbContext _db;
    private readonly CryptoService _crypto;
    private readonly TargetsController _controller;

    public TargetsControllerTests()
    {
        _connection.Open();
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);
        _db.Database.EnsureCreated();
        var keyName = "SQLDEPLOY_TARGET_TEST_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(keyName, Convert.ToBase64String(new byte[32]));
        try {
            _crypto = new CryptoService(new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["Crypto:KeyEnvVar"] = keyName }).Build());
        } finally { Environment.SetEnvironmentVariable(keyName, null); }
        _controller = new TargetsController(_db, _crypto, new SqlExecutor());
    }

    [Fact]
    public async Task CreateAndReadEncryptSecretAndNormalizeMetadata()
    {
        var view = Assert.IsType<TargetView>(Assert.IsType<OkObjectResult>(await _controller.Create(
            new CreateTargetDto(" Dev ", "Server=dev;Password=secret", [" DEV ", "dev", "", "QA"]))).Value);
        var stored = await _db.Targets.SingleAsync();
        Assert.Equal("Dev", view.Name);
        Assert.Equal(new[] { "DEV", "QA" }, view.Tags);
        Assert.Equal("********", view.ConnectionStringMasked);
        Assert.NotEqual("Server=dev;Password=secret", stored.EncryptedConnectionString);
        Assert.Equal("Server=dev;Password=secret", _crypto.Decrypt(stored.EncryptedConnectionString));
        Assert.Equal(view, Assert.IsType<OkObjectResult>(await _controller.GetById(view.Id)).Value);
        Assert.Single(Assert.IsAssignableFrom<IEnumerable<TargetView>>(Assert.IsType<OkObjectResult>(await _controller.Get()).Value));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task MetadataEditKeepsSavedSecret(string? replacement)
    {
        var target = await AddTarget();
        var encrypted = target.EncryptedConnectionString;
        var createdAt = target.CreatedAt;
        var result = await _controller.Update(target.Id, new UpdateTargetDto(" Renamed ", replacement, [" Prod "]));
        Assert.IsType<OkObjectResult>(result);
        _db.ChangeTracker.Clear();
        var stored = await _db.Targets.SingleAsync();
        Assert.Equal(target.Id, stored.Id);
        Assert.Equal(createdAt, stored.CreatedAt);
        Assert.Equal("Renamed", stored.Name);
        Assert.Equal(new[] { "Prod" }, stored.Tags);
        Assert.Equal(encrypted, stored.EncryptedConnectionString);
    }

    [Fact]
    public async Task EditReplacesEncryptedSecretAndCanClearTags()
    {
        var target = await AddTarget();
        var view = Assert.IsType<TargetView>(Assert.IsType<OkObjectResult>(await _controller.Update(
            target.Id, new UpdateTargetDto("Dev", "Server=new;Password=replacement", []))).Value);
        Assert.Equal("Server=new;Password=replacement", _crypto.Decrypt(target.EncryptedConnectionString));
        Assert.Empty(view.Tags);
        Assert.Equal("********", view.ConnectionStringMasked);
    }

    [Theory]
    [InlineData("", "Server=dev")]
    [InlineData("   ", "Server=dev")]
    [InlineData("Dev", "")]
    [InlineData("Dev", "   ")]
    public async Task CreateRejectsMissingRequiredValues(string name, string connection)
    {
        Assert.IsType<BadRequestObjectResult>(await _controller.Create(new CreateTargetDto(name, connection, null)));
        Assert.Empty(await _db.Targets.ToListAsync());
    }

    [Fact]
    public async Task InvalidEditDoesNotChangeStoredTarget()
    {
        var target = await AddTarget();
        Assert.IsType<BadRequestObjectResult>(await _controller.Update(target.Id, new UpdateTargetDto(" ", "replacement", [])));
        Assert.Equal("Dev", target.Name);
        Assert.Equal("Server=dev;Password=secret", _crypto.Decrypt(target.EncryptedConnectionString));
    }

    [Fact]
    public async Task PaletteUpdatesPersonalHeadersTogetherWithoutRevisingCredentials()
    {
        var actor = Guid.NewGuid();
        _db.UseWorkspace("user:" + actor, actor);
        var first = await AddTarget();
        var second = await AddTarget();
        var secret = _crypto.Encrypt("Server=dev;Password=secret");
        var firstProfile = new ConnectionProfile { TargetId = first.Id, OwnerUserId = actor, EncryptedSecret = secret, AllowBackgroundUse = true };
        var secondProfile = new ConnectionProfile { TargetId = second.Id, OwnerUserId = actor, EncryptedSecret = secret };
        var serviceProfile = new ConnectionProfile { TargetId = second.Id, IsService = true, EncryptedSecret = secret, HeaderColor = "#000000" };
        _db.AddRange(firstProfile, secondProfile, serviceProfile);
        await _db.SaveChangesAsync();
        var profileRevision = firstProfile.Revision;
        var changes = new TargetsController.HeaderColorChange[] {
            new(first.Id, first.Revision, firstProfile.Id, "#ffff00"),
            new(second.Id, second.Revision, serviceProfile.Id, "#ff0000"),
        };
        Assert.IsType<ConflictObjectResult>(await _controller.UpdateHeaderColors(changes));
        Assert.Null(firstProfile.HeaderColor);

        changes[1] = changes[1] with { EntryId = secondProfile.Id };
        var result = Assert.IsType<OkObjectResult>(await _controller.UpdateHeaderColors(changes));
        var views = Assert.IsAssignableFrom<IEnumerable<TargetView>>(result.Value).ToDictionary(view => view.Id);
        Assert.Equal("#FFFF00", views[first.Id].EditableConnectionContext?.HeaderColor);
        Assert.Equal("#FF0000", views[second.Id].EditableConnectionContext?.HeaderColor);
        _db.ChangeTracker.Clear();
        var stored = await _db.ConnectionProfiles.FindAsync(firstProfile.Id);
        Assert.Equal(profileRevision, stored!.Revision);
        Assert.Equal(secret, stored.EncryptedSecret);
        Assert.True(stored.AllowBackgroundUse);
        Assert.Equal("#000000", (await _db.ConnectionProfiles.FindAsync(serviceProfile.Id))!.HeaderColor);
    }

    [Fact]
    public async Task MissingTargetReturnsNotFoundForReadUpdateAndDelete()
    {
        var id = Guid.NewGuid();
        Assert.IsType<NotFoundResult>(await _controller.GetById(id));
        Assert.IsType<NotFoundResult>(await _controller.Update(id, new UpdateTargetDto("Dev", null, null)));
        Assert.IsType<NotFoundResult>(await _controller.Delete(id));
    }

    [Theory]
    [InlineData(DeploymentStatuses.PendingApproval)]
    [InlineData(DeploymentStatuses.Blocked)]
    [InlineData(DeploymentStatuses.Queued)]
    [InlineData(DeploymentStatuses.Running)]
    public async Task DeleteRejectsUnfinishedDeploymentReferences(string status)
    {
        var target = await AddTarget();
        _db.Deployments.Add(new Deployment { TargetIds = [target.Id], Status = status });
        await _db.SaveChangesAsync();
        Assert.IsType<ConflictObjectResult>(await _controller.Delete(target.Id));
        Assert.Single(await _db.Targets.ToListAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeleteRejectsExistingGitSyncTasks(bool enabled)
    {
        var target = await AddTarget();
        _db.SchemaPollingTasks.Add(new SchemaPollingTask { TargetId = target.Id, Enabled = enabled });
        await _db.SaveChangesAsync();
        Assert.IsType<ConflictObjectResult>(await _controller.Delete(target.Id));
        Assert.Single(await _db.Targets.ToListAsync());
    }

    [Fact]
    public async Task DeleteRetainsHistoryAndSnapshotsAndIgnoresOtherConnectionsWork()
    {
        var target = await AddTarget();
        _db.Deployments.Add(new Deployment { TargetIds = [target.Id], Status = DeploymentStatuses.Succeeded });
        _db.Deployments.Add(new Deployment { TargetIds = [Guid.NewGuid()], Status = DeploymentStatuses.Running });
        _db.DeploymentTargetStatuses.Add(new DeploymentTargetStatus { TargetId = target.Id, TargetName = target.Name });
        _db.DeploymentLogs.Add(new DeploymentLog { TargetId = target.Id, Message = "Completed" });
        _db.SchemaSnapshots.Add(new SchemaSnapshot { SourceTargetId = target.Id, SourceTargetName = target.Name });
        await _db.SaveChangesAsync();
        Assert.IsType<NoContentResult>(await _controller.Delete(target.Id));
        Assert.Empty(await _db.Targets.ToListAsync());
        Assert.Equal(2, await _db.Deployments.CountAsync());
        Assert.Single(await _db.DeploymentTargetStatuses.ToListAsync());
        Assert.Single(await _db.DeploymentLogs.ToListAsync());
        Assert.Single(await _db.SchemaSnapshots.ToListAsync());
    }

    private async Task<Target> AddTarget()
    {
        var target = new Target { Name = "Dev", Tags = ["DEV"], EncryptedConnectionString = _crypto.Encrypt("Server=dev;Password=secret") };
        _db.Targets.Add(target);
        await _db.SaveChangesAsync();
        return target;
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); }
}
