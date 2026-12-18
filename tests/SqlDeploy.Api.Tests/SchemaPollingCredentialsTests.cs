using System.Text.Json;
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

public sealed class SchemaPollingCredentialsTests : IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly AppDbContext _db;
    private readonly CryptoService _crypto;
    private readonly SchemaPollingController _controller;

    public SchemaPollingCredentialsTests()
    {
        _connection.Open();
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options);
        _db.Database.EnsureCreated();
        var keyName = "SQLDEPLOY_GIT_CREDENTIAL_TEST_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(keyName, Convert.ToBase64String(new byte[32]));
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Crypto:KeyEnvVar"] = keyName }).Build();
        try { _crypto = new CryptoService(configuration); }
        finally { Environment.SetEnvironmentVariable(keyName, null); }
        _controller = new SchemaPollingController(_db, _crypto, null!, configuration);
    }

    [Theory]
    [InlineData("")]
    [InlineData("https://example.invalid/org/repo.git")]
    public async Task NewTaskReusesSavedRepositoryAndKeepsIndependentEncryptedPat(string repositoryUrl)
    {
        var source = await AddSource();
        var target = new Target { Name = "New connection" };
        _db.Targets.Add(target);
        await _db.SaveChangesAsync();
        var result = Assert.IsType<CreatedAtActionResult>(await _controller.Create(
            new CreateSchemaPollingTaskDto(target.Id, 30, repositoryUrl, "develop", null, false, "new-task", source.Id)));
        var view = Assert.IsType<SchemaPollingTaskView>(result.Value);
        var saved = await _db.SchemaPollingTasks.SingleAsync(t => t.Id == view.Id);
        Assert.Equal(source.RepositoryUrl, saved.RepositoryUrl);
        Assert.Equal(target.Id, saved.TargetId);
        Assert.Equal("develop", saved.Branch);
        Assert.False(saved.Enabled);
        Assert.Equal("saved-test-pat", _crypto.Decrypt(saved.EncryptedToken));
        Assert.NotEqual(source.EncryptedToken, saved.EncryptedToken);
        Assert.DoesNotContain("saved-test-pat", JsonSerializer.Serialize(view));
        Assert.DoesNotContain("EncryptedToken", JsonSerializer.Serialize(view));

        source.EncryptedToken = _crypto.Encrypt("rotated-source-pat");
        await _db.SaveChangesAsync();
        _db.SchemaPollingTasks.Remove(source);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        Assert.Equal("saved-test-pat", _crypto.Decrypt((await _db.SchemaPollingTasks.FindAsync(view.Id))!.EncryptedToken));
    }

    [Fact]
    public async Task ExportOptionsRoundTripAndOlderUpdatesPreserveThem()
    {
        var source = await AddSource();
        var options = new SchemaPollingOptions(["Table", "View"], SchemaPollingOptions.DefaultComparison with { IgnoreWhitespace = true }, false);
        var created = Assert.IsType<CreatedAtActionResult>(await _controller.Create(
            new CreateSchemaPollingTaskDto(source.TargetId, 30, source.RepositoryUrl, "main", null, false, "options", source.Id, options)));
        var view = Assert.IsType<SchemaPollingTaskView>(created.Value);
        _db.ChangeTracker.Clear();
        Assert.Equal(options.Comparison, SchemaPollingOptions.Read((await _db.SchemaPollingTasks.FindAsync(view.Id))!.OptionsJson).Comparison);
        var updated = Assert.IsType<OkObjectResult>(await _controller.Update(view.Id,
            new UpdateSchemaPollingTaskDto(60, source.RepositoryUrl, "develop", "", true, "options")));
        var saved = Assert.IsType<SchemaPollingTaskView>(updated.Value);
        Assert.Equal(options.ObjectTypes, saved.Options!.ObjectTypes);
        Assert.Equal(options.Comparison, saved.Options.Comparison);
        Assert.False(saved.Options.IgnoreDefaultConstraintNames);
    }

    [Fact]
    public async Task InvalidExportScopeIsRejectedWithoutChangingTask()
    {
        var source = await AddSource();
        Assert.IsType<BadRequestObjectResult>(await _controller.Update(source.Id,
            new UpdateSchemaPollingTaskDto(30, source.RepositoryUrl, "develop", "", true, "options", new SchemaPollingOptions([]))));
        Assert.Null(source.OptionsJson);
        Assert.NotEqual("develop", source.Branch);
    }

    [Fact]
    public async Task SavedPatCannotBeSentToDifferentRepositoryForCreationOrDiscovery()
    {
        var source = await AddSource();
        const string otherUrl = "https://other.invalid/repo.git";
        var create = Assert.IsType<BadRequestObjectResult>(await _controller.Create(
            new CreateSchemaPollingTaskDto(source.TargetId, 30, otherUrl, "main", "", false, "new-task", source.Id)));
        var discover = Assert.IsType<BadRequestObjectResult>(await _controller.DiscoverBranches(
            new DiscoverSchemaPollingBranchesDto(otherUrl, null, source.Id)));
        Assert.Contains("saved repository URL", JsonSerializer.Serialize(create.Value));
        Assert.Contains("saved repository URL", JsonSerializer.Serialize(discover.Value));
        Assert.Single(await _db.SchemaPollingTasks.ToListAsync());
    }

    [Fact]
    public async Task ReplacementPatAndManualSetupRemainSupported()
    {
        var source = await AddSource();
        foreach (var sourceId in new Guid?[] { source.Id, null })
        {
            var result = Assert.IsType<CreatedAtActionResult>(await _controller.Create(
                new CreateSchemaPollingTaskDto(source.TargetId, 30, source.RepositoryUrl, "main", "replacement-test-pat", false, "new-task", sourceId)));
            var view = Assert.IsType<SchemaPollingTaskView>(result.Value);
            var task = await _db.SchemaPollingTasks.FindAsync(view.Id);
            Assert.Equal("replacement-test-pat", _crypto.Decrypt(task!.EncryptedToken));
        }
        Assert.Equal("saved-test-pat", _crypto.Decrypt(source.EncryptedToken));
    }

    [Fact]
    public async Task MissingSourceAndUnreadablePatReturnActionableErrorsWithoutCreatingTasks()
    {
        var source = await AddSource();
        var missing = Assert.IsType<BadRequestObjectResult>(await _controller.Create(
            new CreateSchemaPollingTaskDto(source.TargetId, 30, source.RepositoryUrl, "main", null, false, "new-task", Guid.NewGuid())));
        Assert.Contains("no longer exists", JsonSerializer.Serialize(missing.Value));
        source.EncryptedToken = "";
        await _db.SaveChangesAsync();
        var unreadable = Assert.IsType<BadRequestObjectResult>(await _controller.Create(
            new CreateSchemaPollingTaskDto(source.TargetId, 30, source.RepositoryUrl, "main", null, false, "new-task", source.Id)));
        Assert.Contains("must be re-entered", JsonSerializer.Serialize(unreadable.Value));
        Assert.Single(await _db.SchemaPollingTasks.ToListAsync());
    }

    [Fact]
    public async Task NewTaskWithoutSavedSourceStillRequiresPat()
    {
        var source = await AddSource();
        var result = Assert.IsType<BadRequestObjectResult>(await _controller.Create(
            new CreateSchemaPollingTaskDto(source.TargetId, 30, source.RepositoryUrl, "main", null, false, "new-task")));
        Assert.Contains("choose a saved Git repository", JsonSerializer.Serialize(result.Value));
    }

    [Fact]
    public async Task BulkIntervalPreservesIndependentSettingsCredentialsAndUnselectedTasks()
    {
        var first = await AddSource();
        var second = await AddSource();
        var unselected = await AddSource();
        second.Enabled = true;
        second.Branch = "develop";
        second.OptionsJson = JsonSerializer.Serialize(new SchemaPollingOptions(["View"], SchemaPollingOptions.DefaultComparison with { IgnoreComments = true }, false));
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        var originals = await _db.SchemaPollingTasks.AsNoTracking().Where(t => t.Id == first.Id || t.Id == second.Id).ToListAsync();
        var snapshots = originals.ToDictionary(t => t.Id, t => JsonSerializer.Serialize(t));

        var result = Assert.IsType<OkObjectResult>(await _controller.BulkUpdate(new([first.Id, second.Id, first.Id], PollIntervalMinutes: 30)));
        var views = Assert.IsType<SchemaPollingTaskView[]>(result.Value);
        Assert.Equal(2, views.Length);
        Assert.DoesNotContain("EncryptedToken", JsonSerializer.Serialize(views));
        Assert.DoesNotContain("saved-test-pat", JsonSerializer.Serialize(views));
        _db.ChangeTracker.Clear();
        foreach (var id in snapshots.Keys)
        {
            var saved = (await _db.SchemaPollingTasks.FindAsync(id))!;
            Assert.Equal(30, saved.PollIntervalMinutes);
            var before = JsonSerializer.Deserialize<SchemaPollingTask>(snapshots[id])!;
            before.PollIntervalMinutes = saved.PollIntervalMinutes;
            before.UpdatedAtUtc = saved.UpdatedAtUtc;
            Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(saved));
        }
        Assert.Equal(60, (await _db.SchemaPollingTasks.FindAsync(unselected.Id))!.PollIntervalMinutes);
    }

    [Fact]
    public async Task BulkOptionsMergeEachTasksUncheckedSettingsAndSupportFalseValues()
    {
        var first = await AddSource();
        var second = await AddSource();
        second.OptionsJson = JsonSerializer.Serialize(new SchemaPollingOptions(["Table"], SchemaPollingOptions.DefaultComparison with { IgnoreWhitespace = true }, false));
        first.Enabled = second.Enabled = true;
        await _db.SaveChangesAsync();

        Assert.IsType<OkObjectResult>(await _controller.BulkUpdate(new([first.Id, second.Id], ObjectTypes: ["View"])));
        _db.ChangeTracker.Clear();
        var firstSaved = (await _db.SchemaPollingTasks.FindAsync(first.Id))!;
        var secondSaved = (await _db.SchemaPollingTasks.FindAsync(second.Id))!;
        Assert.Equal(["View"], SchemaPollingOptions.Read(firstSaved.OptionsJson).ObjectTypes!);
        Assert.Equal(["View"], SchemaPollingOptions.Read(secondSaved.OptionsJson).ObjectTypes!);
        Assert.False(SchemaPollingOptions.Read(firstSaved.OptionsJson).Comparison!.IgnoreWhitespace);
        Assert.True(SchemaPollingOptions.Read(secondSaved.OptionsJson).Comparison!.IgnoreWhitespace);
        Assert.True(SchemaPollingOptions.Read(firstSaved.OptionsJson).IgnoreDefaultConstraintNames);
        Assert.False(SchemaPollingOptions.Read(secondSaved.OptionsJson).IgnoreDefaultConstraintNames);

        var comparison = SchemaPollingOptions.DefaultComparison with { IgnoreComments = true };
        Assert.IsType<OkObjectResult>(await _controller.BulkUpdate(new([first.Id, second.Id], PollIntervalMinutes: 15, Enabled: false, Comparison: comparison, IgnoreDefaultConstraintNames: false)));
        _db.ChangeTracker.Clear();
        foreach (var saved in await _db.SchemaPollingTasks.ToListAsync())
        {
            var options = SchemaPollingOptions.Read(saved.OptionsJson);
            Assert.Equal(["View"], options.ObjectTypes!);
            Assert.Equal(comparison, options.Comparison);
            Assert.False(options.IgnoreDefaultConstraintNames);
            Assert.False(saved.Enabled);
            Assert.Equal(15, saved.PollIntervalMinutes);
        }
    }

    [Fact]
    public async Task BulkValidationRejectsWholeBatchWithoutTrackedChanges()
    {
        var first = await AddSource();
        var second = await AddSource();
        BulkUpdateSchemaPollingTasksDto[] invalid = [
            new([], PollIntervalMinutes: 30),
            new([first.Id, second.Id]),
            new([first.Id, second.Id], PollIntervalMinutes: 14),
            new([first.Id, second.Id], PollIntervalMinutes: 30, ObjectTypes: []),
            new([first.Id, second.Id], Enabled: true, ObjectTypes: ["Unknown"]),
            new([first.Id, second.Id], PollIntervalMinutes: 30, Comparison: SchemaPollingOptions.DefaultComparison with { IgnoreDefaultSchemaQualifiers = true, DefaultSchema = " " })
        ];
        foreach (var dto in invalid)
        {
            Assert.IsType<BadRequestObjectResult>(await _controller.BulkUpdate(dto));
            Assert.False(_db.ChangeTracker.HasChanges());
            Assert.Equal(60, first.PollIntervalMinutes);
            Assert.Equal(60, second.PollIntervalMinutes);
            Assert.Null(first.OptionsJson);
            Assert.Null(second.OptionsJson);
        }
    }

    [Fact]
    public async Task MissingOrCrossWorkspaceTasksRejectWholeBatch()
    {
        var first = await AddSource();
        var second = await AddSource();
        first.WorkspaceId = "project:one";
        second.WorkspaceId = "project:two";
        await _db.SaveChangesAsync();
        Assert.IsType<NotFoundObjectResult>(await _controller.BulkUpdate(new([first.Id, Guid.NewGuid()], PollIntervalMinutes: 30)));
        _db.ChangeTracker.Clear();
        _db.UseWorkspace("project:one", Guid.NewGuid());
        Assert.IsType<NotFoundObjectResult>(await _controller.BulkUpdate(new([first.Id, second.Id], PollIntervalMinutes: 30)));
        Assert.False(_db.ChangeTracker.HasChanges());
        Assert.Equal(60, first.PollIntervalMinutes);
        Assert.Equal(60, second.PollIntervalMinutes);
    }

    [Fact]
    public async Task RunActionsRejectCrossWorkspaceAndReadOnlyRequestsBeforeDispatch()
    {
        var task = await AddSource();
        var run = new SchemaPollingRun { TaskId = task.Id, Status = "CaptureRetry" };
        _db.SchemaPollingRuns.Add(run);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        _db.UseWorkspace("project:other", Guid.NewGuid());
        Assert.IsType<NotFoundResult>(await _controller.CancelRun(task.Id, run.Id, default));
        Assert.IsType<NotFoundResult>(await _controller.RetryRun(task.Id, run.Id, default));
        _db.UseWorkspace("legacy", Guid.NewGuid(), WorkspacePermission.Query);
        Assert.Equal(403, Assert.IsType<ObjectResult>(await _controller.CancelRun(task.Id, run.Id, default)).StatusCode);
        Assert.Equal(403, Assert.IsType<ObjectResult>(await _controller.RetryRun(task.Id, run.Id, default)).StatusCode);
    }

    private async Task<SchemaPollingTask> AddSource()
    {
        var target = new Target { Name = "Source connection" };
        var task = new SchemaPollingTask {
            TargetId = target.Id, RepositoryUrl = "https://example.invalid/org/repo.git",
            Branch = "main", Alias = "source", PollIntervalMinutes = 60,
            EncryptedToken = _crypto.Encrypt("saved-test-pat")
        };
        _db.Targets.Add(target);
        _db.SchemaPollingTasks.Add(task);
        await _db.SaveChangesAsync();
        return task;
    }

    public void Dispose() { _db.Dispose(); _connection.Dispose(); }
}
