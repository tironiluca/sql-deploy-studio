using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

// The Git fixture temporarily replaces process-level Git configuration so all
// HTTPS URLs resolve to a disposable local repository, without any credentials.
[CollectionDefinition("SchemaPollingEnvironment", DisableParallelization = true)]
public sealed class SchemaPollingEnvironmentCollection;

[Collection("SchemaPollingEnvironment")]
public sealed partial class SchemaPollingTests
{
    [Fact]
    public async Task CancelRunStopsActiveCaptureAndManualRetryPreservesTerminalHistory()
    {
        await using var fixture = await PollingFixture.CreateAsync();
        var task = await fixture.AddTaskAsync();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var worker = fixture.Worker(async (_, ct) =>
        {
            if (++calls > 1) throw new InvalidOperationException("Database unavailable.");
            started.SetResult();
            try { await Task.Delay(Timeout.Infinite, ct); }
            finally { stopped.SetResult(); }
            return [Schema(1)];
        });
        var id = await worker.RunNowAsync(task.Id, default);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await using var db = fixture.CreateDbContext();
        var controller = new SqlDeploy.Api.Controllers.SchemaPollingController(db, fixture.Crypto, worker, fixture.Configuration);
        Assert.IsType<Microsoft.AspNetCore.Mvc.NotFoundResult>(await controller.CancelRun(Guid.NewGuid(), id, default));
        Assert.IsType<Microsoft.AspNetCore.Mvc.ConflictObjectResult>(await controller.RetryRun(task.Id, id, default));
        Assert.IsType<Microsoft.AspNetCore.Mvc.NoContentResult>(await controller.CancelRun(task.Id, id, default));
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await worker.RecoverAsync(default);
        var cancelled = await fixture.ReadRunAsync(id);
        Assert.Equal("Cancelled", cancelled.Status);
        Assert.NotNull(cancelled.FinishedAtUtc);
        Assert.Null(cancelled.TaskSnapshotJson);
        Assert.Null(cancelled.RetryAtUtc);
        Assert.Null(cancelled.Error);
        var queue = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>((await controller.Queue(default)).Result);
        Assert.Empty(Assert.IsType<SchemaPollingQueueItem[]>(queue.Value));

        var next = await worker.RetryRunAsync(task.Id, id, default);
        Assert.NotEqual(id, next);
        await fixture.WaitForAsync(next, r => r.Status == "Failed");
        var last = await worker.RetryRunAsync(task.Id, next, default);
        await fixture.WaitForAsync(last, r => r.Status == "Failed");
        Assert.Equal(3, (await fixture.ReadRunsAsync(task.Id)).Count);
        Assert.Equal("Cancelled", (await fixture.ReadRunAsync(id)).Status);
        Assert.Equal(task.NextDueAtUtc, (await db.SchemaPollingTasks.SingleAsync()).NextDueAtUtc);
    }

    [Fact]
    public async Task CancelRunWhileWaitingForCapacityNeverReadsTheDatabase()
    {
        await using var fixture = await PollingFixture.CreateAsync();
        fixture.Configuration["SchemaPolling:MaxConcurrentCaptures"] = "1";
        var first = await fixture.AddTaskAsync();
        var second = await fixture.AddTaskAsync();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var worker = fixture.Worker(async (_, ct) =>
        {
            Interlocked.Increment(ref calls);
            await release.Task.WaitAsync(ct);
            throw new TimeoutException("Temporary failure");
        });
        var active = await worker.RunNowAsync(first.Id, default);
        var queued = await worker.RunNowAsync(second.Id, default);
        try { await worker.CancelRunAsync(second.Id, queued, default); }
        finally { release.TrySetResult(); }
        await fixture.WaitForAsync(active, r => r.Status == "CaptureRetry");
        await worker.CancelRunAsync(first.Id, active, default);
        await worker.ProcessRetriesAsync(default);
        var cancelled = await fixture.ReadRunAsync(queued);
        Assert.Equal("Cancelled", cancelled.Status);
        Assert.Equal(0, cancelled.CaptureAttemptCount);
        Assert.Equal("Cancelled", (await fixture.ReadRunAsync(active)).Status);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task RetryRunSkipsCaptureAndPublicationBackoffWithoutRecapturingSql()
    {
        await using var fixture = await PollingFixture.CreateAsync();
        var task = await fixture.AddTaskAsync();
        var reads = 0;
        using var worker = fixture.Worker((_, _) =>
        {
            if (++reads == 1) throw new TimeoutException("Temporary failure");
            return Task.FromResult<IReadOnlyCollection<SchemaSnapshotObject>>([Schema(1)]);
        });
        var id = await worker.RunNowAsync(task.Id, default);
        await fixture.WaitForAsync(id, r => r.Status == "CaptureRetry");
        Assert.Equal(id, await worker.RetryRunAsync(task.Id, id, default));
        await fixture.WaitForAsync(id, r => r.Status == "Pending" && r.AttemptCount == 1);
        await fixture.UseLocalGitAsync();
        Assert.Equal(id, await worker.RetryRunAsync(task.Id, id, default));
        await fixture.WaitForAsync(id, r => r.Status == "Published");
        var result = Assert.Single(await fixture.ReadRunsAsync(task.Id));
        Assert.Equal(2, result.AttemptCount);
        Assert.Equal(2, result.CaptureAttemptCount);
        Assert.Equal(2, reads);
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.RetryRunAsync(task.Id, id, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.CancelRunAsync(task.Id, id, default));
    }

    [Fact]
    public async Task CancelRunUnblocksLaterCapturesAndPreventsStalePublisherFromPushing()
    {
        await using var fixture = await PollingFixture.CreateAsync();
        await fixture.UseLocalGitAsync();
        var task = await fixture.AddTaskAsync();
        var first = await fixture.AddPendingAsync(task.Id, Schema(1));
        var second = await fixture.AddPendingAsync(task.Id, Schema(2));
        using var worker = fixture.Worker();
        await using var db = fixture.CreateDbContext();
        var stale = await db.SchemaPollingRuns.SingleAsync(r => r.Id == first.Id);
        stale.Status = "Publishing";
        stale.AttemptCount = 1;
        await db.SaveChangesAsync();
        await worker.CancelRunAsync(task.Id, first.Id, default);
        stale.Status = "Pushing";
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => db.SaveChangesAsync());
        await worker.RecoverAsync(default);
        await worker.ProcessRetriesAsync(default);
        var cancelled = await fixture.ReadRunAsync(first.Id);
        Assert.Equal("Cancelled", cancelled.Status);
        Assert.Null(cancelled.CaptureJson);
        Assert.Equal("Published", (await fixture.ReadRunAsync(second.Id)).Status);
    }

    [Fact]
    public async Task CancelRunCannotInterruptAPushAndRecoveryKeepsThePayload()
    {
        await using var fixture = await PollingFixture.CreateAsync();
        var task = await fixture.AddTaskAsync();
        var run = await fixture.AddPendingAsync(task.Id, Schema(1));
        using var worker = fixture.Worker();
        await using var db = fixture.CreateDbContext();
        (await db.SchemaPollingRuns.SingleAsync()).Status = "Pushing";
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.CancelRunAsync(task.Id, run.Id, default));
        await worker.RecoverAsync(default);
        var recovered = await fixture.ReadRunAsync(run.Id);
        Assert.Equal("Pending", recovered.Status);
        Assert.Equal(run.CaptureJson, recovered.CaptureJson);
    }

    [Fact]
    public async Task TransientReadRetriesOneClaimWithOriginalOptionsAndRedactedError()
    {
        await using var fixture = await PollingFixture.CreateAsync(); await fixture.UseLocalGitAsync();
        var task = await fixture.AddTaskAsync();
        await using (var db = fixture.CreateDbContext()) {
            (await db.SchemaPollingTasks.FindAsync(task.Id))!.OptionsJson = JsonSerializer.Serialize(new SchemaPollingOptions(["Table"]).Validate());
            await db.SaveChangesAsync();
        }
        var attempts = 0; var scopes = new List<string?>();
        using var worker = fixture.Worker((snapshot, _) => {
            scopes.Add(snapshot.OptionsJson);
            if (++attempts == 1) throw new TimeoutException("Echo test-pat Password='quoted; secret'");
            return Task.FromResult<IReadOnlyCollection<SchemaSnapshotObject>>([Schema(1)]);
        });
        var id = await worker.RunNowAsync(task.Id, CancellationToken.None);
        await fixture.WaitForAsync(id, run => run.Status == "CaptureRetry");
        var failed = await fixture.ReadRunAsync(id);
        Assert.Null(failed.CaptureJson); Assert.Equal(1, failed.CaptureAttemptCount);
        Assert.DoesNotContain("test-pat", failed.Error); Assert.DoesNotContain("quoted; secret", failed.Error);
        await using (var db = fixture.CreateDbContext()) {
            (await db.SchemaPollingTasks.FindAsync(task.Id))!.OptionsJson = JsonSerializer.Serialize(new SchemaPollingOptions(["View"]).Validate());
            await db.SaveChangesAsync();
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.RunNowAsync(task.Id, CancellationToken.None));
        await fixture.MakeDueAsync(id); await worker.ProcessRetriesAsync(CancellationToken.None);
        var published = await fixture.ReadRunAsync(id);
        Assert.Equal("Published", published.Status); Assert.Equal(2, published.CaptureAttemptCount);
        Assert.Equal(scopes[0], scopes[1]);
        var manifest = JsonSerializer.Deserialize<TrackedSchemaManifest>(await fixture.GitAsync(fixture.RemotePath, "show", "schema-history:schemas/Sample DB/manifest.json"));
        Assert.Equal("Table", manifest!.Scope); Assert.Equal(SchemaPollingFiles.Exporter, manifest.Exporter);
        await using var check = fixture.CreateDbContext(); Assert.Single(await check.SchemaPollingRuns.ToListAsync());
    }

    [Fact]
    public async Task CaptureRetriesAreBoundedAndNeverPublishFailedReads()
    {
        await using var fixture = await PollingFixture.CreateAsync(); await fixture.UseLocalGitAsync();
        var task = await fixture.AddTaskAsync();
        using var worker = fixture.Worker((_, _) => throw new TimeoutException("Database read timed out."));
        var id = await worker.RunNowAsync(task.Id, CancellationToken.None);
        await fixture.WaitForAsync(id, run => run.Status == "CaptureRetry");
        for (var i = 0; i < 2; i++) { await fixture.MakeDueAsync(id); await worker.ProcessRetriesAsync(CancellationToken.None); }
        var failed = await fixture.ReadRunAsync(id);
        Assert.Equal("Failed", failed.Status); Assert.Equal(3, failed.CaptureAttemptCount);
        Assert.Null(failed.CaptureJson); Assert.Null(failed.RetryAtUtc); Assert.Null(failed.CommitHash);
        Assert.Equal("1", (await fixture.GitAsync(fixture.RemotePath, "rev-list", "--count", "schema-history")).Trim());
    }

    [Fact]
    public async Task TaskScopeChangesPublishBaselineRevisionWithoutOutOfBandAlert()
    {
        await using var fixture = await PollingFixture.CreateAsync(); await fixture.UseLocalGitAsync();
        var task = await fixture.AddTaskAsync();
        using var worker = fixture.Worker((snapshot, _) => Task.FromResult<IReadOnlyCollection<SchemaSnapshotObject>>(
            SchemaPollingOptions.Read(snapshot.OptionsJson).ObjectTypes!.Contains("Table") ? [Schema(1)] : []));
        var first = await worker.RunNowAsync(task.Id, CancellationToken.None);
        await fixture.WaitForAsync(first, run => run.Status == "Published");
        await using (var db = fixture.CreateDbContext()) {
            (await db.SchemaPollingTasks.FindAsync(task.Id))!.OptionsJson = JsonSerializer.Serialize(new SchemaPollingOptions(["View"]).Validate());
            await db.SaveChangesAsync();
        }
        var second = await worker.RunNowAsync(task.Id, CancellationToken.None);
        await fixture.WaitForAsync(second, run => run.Status == "Published");
        var revised = await fixture.ReadRunAsync(second);
        Assert.Equal("Scope", revised.BaselineRevision); Assert.False(revised.OutOfBand);
        var message = await fixture.GitAsync(fixture.RemotePath, "show", "-s", "--format=%B", revised.CommitHash!);
        Assert.Contains("revise scope baseline", message);
        Assert.Contains("selected object types changed", message);
    }

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task ScheduledLiveCapturePublishesOnlyItsScopeAndStopsAfterProfileRevocation()
    {
        await using var database = await MigrationIntegritySqlTests.Database.CreateAsync(SqlServerQualification.Connection);
        await database.ExecuteAsync("CREATE TABLE dbo.PollFixture (Id int NOT NULL PRIMARY KEY);");
        await database.ExecuteAsync("CREATE VIEW dbo.PollView AS SELECT Id FROM dbo.PollFixture;");
        await using var fixture = await PollingFixture.CreateAsync();
        await fixture.UseLocalGitAsync();

        var actor = new AppUser { IdentityKey = "test:poll-owner", DisplayName = "Poll owner" };
        var project = new Project { Name = "Live polling fixture" };
        var scope = "project:" + project.Id;
        var target = new Target { WorkspaceId=scope, Name="Sample DB", EncryptedConnectionString="" };
        var profile = new ConnectionProfile { WorkspaceId=scope, TargetId=target.Id, OwnerUserId=actor.Id,
            Name="A disposable SQL profile", EncryptedSecret=fixture.Crypto.Encrypt(database.ConnectionString), AllowBackgroundUse=true };
        var credential = new RepositoryCredential { WorkspaceId=scope, OwnerUserId=actor.Id, RepositoryUrl=PollingFixture.RemoteUrl,
            EncryptedSecret=fixture.Crypto.Encrypt("synthetic-live-test-pat"), AllowBackgroundUse=true };
        var task = new SchemaPollingTask { WorkspaceId=scope, ActorUserId=actor.Id, TargetId=target.Id, Enabled=true,
            NextDueAtUtc=DateTime.UtcNow.AddMinutes(-1), PollIntervalMinutes=15, RepositoryUrl=PollingFixture.RemoteUrl,
            Branch="schema-history", RepositoryCredentialId=credential.Id, CreatedBy="Poll owner",
            ProfileBindingsJson=JsonSerializer.Serialize(new[]{ new ProfileBinding(target.Id, profile.Id, profile.Revision, target.Revision) }),
            OptionsJson=JsonSerializer.Serialize(new SchemaPollingOptions(["Table"]).Validate()) };
        await using (var db=fixture.CreateDbContext())
        {
            db.AddRange(actor, project, new ProjectMembership { ProjectId=project.Id, UserId=actor.Id, Permissions=WorkspacePermission.All },
                target, profile, credential, task);
            await db.SaveChangesAsync();
        }
        // Use the real capture constructor, not the fixture's injected snapshot reader.
        using var worker=new SchemaPollingWorker(fixture,fixture.Crypto,fixture.Configuration,NullLogger<SchemaPollingWorker>.Instance);
        const string branch="schema-history";
        await worker.ProcessDueTasksAsync(default);
        var first=Assert.Single(await fixture.ReadRunsAsync(task.Id));
        await fixture.WaitForAsync(first.Id,r=>r.Status=="Published",TimeSpan.FromSeconds(45));
        Assert.Equal(1,(await fixture.ReadRunAsync(first.Id)).ObjectCount);
        var files=await fixture.GitAsync(fixture.RemotePath,"ls-tree","-r","--name-only",branch);
        Assert.Contains("Table/dbo.PollFixture.sql",files);
        Assert.DoesNotContain("PollView",files);

        await database.ExecuteAsync("ALTER VIEW dbo.PollView AS SELECT Id, 1 AS Marker FROM dbo.PollFixture;");
        var unchanged=await worker.RunNowAsync(task.Id,default);
        await fixture.WaitForAsync(unchanged,r=>r.Status=="NoChange",TimeSpan.FromSeconds(45));

        await database.ExecuteAsync("ALTER TABLE dbo.PollFixture ADD Quantity int NULL;");
        var changed=await worker.RunNowAsync(task.Id,default);
        await fixture.WaitForAsync(changed,r=>r.Status=="Published",TimeSpan.FromSeconds(45));
        var captured=await fixture.ReadRunAsync(changed);
        Assert.Equal(1,captured.ChangedCount);
        Assert.True(captured.OutOfBand);
        var script=await fixture.GitAsync(fixture.RemotePath,"show",branch+":schemas/Sample DB/Table/dbo.PollFixture.sql");
        Assert.Contains("Quantity",script);
        Assert.DoesNotContain("synthetic-live-test-pat",script);

        await using(var db=fixture.CreateDbContext())
        {
            (await db.SchemaPollingTasks.FindAsync(task.Id))!.OptionsJson=JsonSerializer.Serialize(new SchemaPollingOptions(["View"]).Validate());
            await db.SaveChangesAsync();
        }
        var revised=await worker.RunNowAsync(task.Id,default);
        await fixture.WaitForAsync(revised,r=>r.Status=="Published",TimeSpan.FromSeconds(45));
        var revision=await fixture.ReadRunAsync(revised);
        Assert.Equal("Scope",revision.BaselineRevision);
        Assert.False(revision.OutOfBand);
        var commits=await fixture.GitAsync(fixture.RemotePath,"rev-list","--count",branch);

        await using(var db=fixture.CreateDbContext())
        {
            (await db.ConnectionProfiles.FindAsync(profile.Id))!.AllowBackgroundUse=false;
            await db.SaveChangesAsync();
        }
        var revoked=await worker.RunNowAsync(task.Id,default);
        await fixture.WaitForAsync(revoked,r=>r.Status=="Failed",TimeSpan.FromSeconds(45));
        var rejected=await fixture.ReadRunAsync(revoked);
        Assert.Null(rejected.CommitHash);
        Assert.Null(rejected.CaptureJson);
        Assert.Null(rejected.RetryAtUtc);
        Assert.Contains("grant",rejected.Error!,StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(database.ConnectionString,rejected.Error!,StringComparison.OrdinalIgnoreCase);
        Assert.Equal(commits,await fixture.GitAsync(fixture.RemotePath,"rev-list","--count",branch));
    }

    [Fact]
    public async Task InitialPublicationFailurePersistsPendingAndCanRetryWithoutRestart()
    {
        await using var fixture = await PollingFixture.CreateAsync();
        var task = await fixture.AddTaskAsync();
        using var worker = fixture.Worker((_, _) => Task.FromResult<IReadOnlyCollection<SchemaSnapshotObject>>([Schema(1)]));

        var runId = await worker.RunNowAsync(task.Id, CancellationToken.None);
        await fixture.WaitForAsync(runId, r => r.Status == "Pending" && r.AttemptCount == 1);
        var run = await fixture.ReadRunAsync(runId);
        Assert.Contains("Git fetch failed", run.Error);
        Assert.NotNull(run.CaptureJson);
        Assert.Null(run.FinishedAtUtc);
        var payload = run.CaptureJson;

        await fixture.MakeDueAsync(runId);
        await worker.ProcessRetriesAsync(CancellationToken.None);

        run = await fixture.ReadRunAsync(runId);
        Assert.Equal("Pending", run.Status);
        Assert.Equal(2, run.AttemptCount);
        Assert.Equal(payload, run.CaptureJson);
        Assert.Null(run.FinishedAtUtc);
        Assert.InRange(run.RetryAtUtc!.Value, DateTime.UtcNow.AddMinutes(14), DateTime.UtcNow.AddMinutes(16));
    }

    [Fact]
    public async Task IdenticalCapturesPublishOnceThenRecordNoChange()
    {
        await using var fixture = await PollingFixture.CreateAsync();
        await fixture.UseLocalGitAsync();
        var task = await fixture.AddTaskAsync();
        using var worker = fixture.Worker();
        var first = await fixture.AddPendingAsync(task.Id, Schema(1));
        await worker.ProcessRetriesAsync(CancellationToken.None);
        var published = await fixture.ReadRunAsync(first.Id);
        Assert.Equal("Published", published.Status);
        Assert.Equal(1, published.AddedCount);
        Assert.NotNull(published.CommitHash);
        Assert.Null(published.CommitMessage);
        Assert.Null(published.BaseManifestHash);
        Assert.Null(published.PushBaseCommitHash);
        Assert.Null(published.CaptureJson);
        Assert.Empty(Directory.EnumerateFileSystemEntries(fixture.CheckoutRoot));
        var files = await fixture.GitAsync(fixture.RemotePath, "ls-tree", "-r", "--name-only", "schema-history");
        Assert.Equal("schemas/Sample DB/Table/dbo.Invoice.sql\nschemas/Sample DB/manifest.json\n", files);

        var second = await fixture.AddPendingAsync(task.Id, Schema(1));
        await worker.ProcessRetriesAsync(CancellationToken.None);
        var unchanged = await fixture.ReadRunAsync(second.Id);
        Assert.Equal("NoChange", unchanged.Status);
        Assert.Equal(1, unchanged.AttemptCount);
        Assert.Equal(0, unchanged.AddedCount + unchanged.ChangedCount + unchanged.RemovedCount);
        Assert.Null(unchanged.CommitHash);
        Assert.Null(unchanged.CaptureJson);
        Assert.Null(unchanged.Error);
        Assert.NotNull(unchanged.FinishedAtUtc);
        Assert.Equal("2", (await fixture.GitAsync(fixture.RemotePath, "rev-list", "--count", "schema-history")).Trim());
    }

    // A change Git Sync sees is "out of band" when no SQL Deploy Apply/Rollback on the
    // same connection explains it. The baseline is never flagged.
    [Fact]
    public async Task ChangesNoDeploymentExplainsAreFlaggedOutOfBandAndNotified()
    {
        await using var fixture = await PollingFixture.CreateAsync();
        await fixture.UseLocalGitAsync();
        var task = await fixture.AddTaskAsync();
        var notifier = new RecordingNotifier();
        using var worker = fixture.Worker(notifications: notifier);

        var baseline = await fixture.AddPendingAsync(task.Id, Schema(1));
        await worker.ProcessRetriesAsync(CancellationToken.None);
        var published = await fixture.ReadRunAsync(baseline.Id);
        Assert.Equal("Published", published.Status);
        Assert.False(published.OutOfBand);
        Assert.Empty(notifier.Events);

        // Someone changed the database directly: nothing in SQL Deploy accounts for it.
        var manual = await fixture.AddPendingAsync(task.Id, Schema(2));
        await worker.ProcessRetriesAsync(CancellationToken.None);
        var flagged = await fixture.ReadRunAsync(manual.Id);
        Assert.Equal("Published", flagged.Status);
        Assert.True(flagged.OutOfBand);
        var alert = Assert.Single(notifier.Events);
        Assert.Equal(NotificationKinds.OutOfBandChange, alert.Kind);
        Assert.Contains("Sample DB", alert.Title);

        // An Apply on that connection overlaps the next window, so its change is expected.
        await using (var db = fixture.CreateDbContext())
        {
            var deployment = new Deployment { Mode = DeployMode.Apply, TargetIds = [task.TargetId], Status = DeploymentStatuses.Succeeded };
            db.Deployments.Add(deployment);
            db.DeploymentTargetStatuses.Add(new DeploymentTargetStatus { DeploymentId = deployment.Id, TargetId = task.TargetId, StartedAt = DateTime.UtcNow, FinishedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }
        var deployed = await fixture.AddPendingAsync(task.Id, Schema(3));
        await worker.ProcessRetriesAsync(CancellationToken.None);
        var expected = await fixture.ReadRunAsync(deployed.Id);
        Assert.Equal("Published", expected.Status);
        Assert.False(expected.OutOfBand);
        Assert.Single(notifier.Events);

        var unchanged = await fixture.AddPendingAsync(task.Id, Schema(3));
        await worker.ProcessRetriesAsync(CancellationToken.None);
        Assert.False((await fixture.ReadRunAsync(unchanged.Id)).OutOfBand);
    }

    [Fact]
    public async Task APermanentCaptureFailureRaisesAGitSyncAlert()
    {
        await using var fixture = await PollingFixture.CreateAsync();
        var task = await fixture.AddTaskAsync();
        var notifier = new RecordingNotifier();
        using var worker = fixture.Worker((_, _) => throw new InvalidOperationException("Login failed for user"), notifier);

        var runId = await worker.RunNowAsync(task.Id, CancellationToken.None);
        await fixture.WaitForAsync(runId, r => r.Status == "Failed");
        for (var i = 0; i < 100 && notifier.Events.Count == 0; i++) await Task.Delay(20);

        var alert = Assert.Single(notifier.Events);
        Assert.Equal(NotificationKinds.SchemaPollingFailed, alert.Kind);
        Assert.Contains("Sample DB", alert.Title);
        Assert.Contains("Login failed", alert.Message);
    }

    [Fact]
    public async Task IgnoredChangesKeepGitSqlAndManifestButLiteralChangesPublish()
    {
        await using var fixture = await PollingFixture.CreateAsync();
        await fixture.UseLocalGitAsync();
        var task = await fixture.AddTaskAsync();
        var options = new SchemaPollingOptions(["View"], SchemaPollingOptions.DefaultComparison with { IgnoreWhitespace = true, IgnoreComments = true, IgnoreCase = true }).Validate();
        await using (var db = fixture.CreateDbContext())
        {
            (await db.SchemaPollingTasks.FindAsync(task.Id))!.OptionsJson = JsonSerializer.Serialize(options);
            await db.SaveChangesAsync();
        }
        var sql = "CREATE VIEW [dbo].[Test] AS SELECT 'COLLATE First' AS Value;\n";
        using var worker = fixture.Worker((_, _) => Task.FromResult<IReadOnlyCollection<SchemaSnapshotObject>>([
            new("View|dbo|Test", "dbo", "Test", "View", sql, sql), Schema(1)]));
        var first = await worker.RunNowAsync(task.Id, CancellationToken.None);
        await fixture.WaitForAsync(first, run => run.Status == "Published");
        Assert.Equal(1, (await fixture.ReadRunAsync(first)).ObjectCount);
        var baseline = await fixture.GitAsync(fixture.RemotePath, "show", "schema-history:schemas/Sample DB/manifest.json");
        sql = "create view dbo.Test as\n select 'COLLATE First' as value; -- formatting only\n";
        var second = await worker.RunNowAsync(task.Id, CancellationToken.None);
        await fixture.WaitForAsync(second, run => run.Status == "NoChange");
        Assert.Equal(baseline, await fixture.GitAsync(fixture.RemotePath, "show", "schema-history:schemas/Sample DB/manifest.json"));
        Assert.Equal("CREATE VIEW [dbo].[Test] AS SELECT 'COLLATE First' AS Value;\n", await fixture.GitAsync(fixture.RemotePath, "show", "schema-history:schemas/Sample DB/View/dbo.Test.sql"));
        sql = sql.Replace("First", "Second");
        var third = await worker.RunNowAsync(task.Id, CancellationToken.None);
        await fixture.WaitForAsync(third, run => run.Status == "Published");
        Assert.Equal(1, (await fixture.ReadRunAsync(third)).ChangedCount);
    }

    [Fact]
    public async Task QueuedExportRetainsItsScopeAndOptionsAfterTaskChanges()
    {
        await using var fixture = await PollingFixture.CreateAsync();
        var task = await fixture.AddTaskAsync();
        var column = new SchemaSnapshotColumn("Text", "[Text] nvarchar(40) COLLATE Latin1_General_CI_AS NULL CONSTRAINT [DF_Text] DEFAULT ('ok')", "DF_Text");
        var script = $"CREATE TABLE [dbo].[Example] (\n  {column.Definition}\n);";
        using var worker = fixture.Worker((_, _) => Task.FromResult<IReadOnlyCollection<SchemaSnapshotObject>>([
            new("Table|dbo|Example", "dbo", "Example", "Table", script, script, [column], [], [], [], [])]));
        var runId = await worker.RunNowAsync(task.Id, CancellationToken.None);
        await fixture.WaitForAsync(runId, run => run.Status == "Pending" && run.AttemptCount == 1);
        var payload = (await fixture.ReadRunAsync(runId)).CaptureJson;
        var tracked = Assert.Single(JsonSerializer.Deserialize<TrackedSchemaObject[]>(payload!)!);
        Assert.DoesNotContain("COLLATE", tracked.Script);
        Assert.DoesNotContain("DF_Text", tracked.Script);
        Assert.True(tracked.Comparison!.IgnoreColumnCollation);
        await using (var db = fixture.CreateDbContext())
        {
            (await db.SchemaPollingTasks.FindAsync(task.Id))!.OptionsJson = JsonSerializer.Serialize(
                new SchemaPollingOptions(["View"], SchemaPollingOptions.DefaultComparison with { IgnoreColumnCollation = false }, false));
            await db.SaveChangesAsync();
        }
        await fixture.UseLocalGitAsync();
        await fixture.MakeDueAsync(runId);
        await worker.ProcessRetriesAsync(CancellationToken.None);
        Assert.Equal("Published", (await fixture.ReadRunAsync(runId)).Status);
        Assert.Equal(tracked.Script, await fixture.GitAsync(fixture.RemotePath, "show", "schema-history:schemas/Sample DB/Table/dbo.Example.sql"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExistingExportAndQueuedCaptureMigrateOnceWithoutChangingSql(bool underscoreLayout)
    {
        await using var fixture = await PollingFixture.CreateAsync();
        await fixture.UseLocalGitAsync();
        var task = await fixture.AddTaskAsync();
        var schema = Schema(1);
        var legacyFile = underscoreLayout ? SchemaPollingFiles.UnderscoreFileName(schema.Key) : SchemaPollingFiles.LegacyFileName(schema.Key);
        var seed = Path.Combine(fixture.Root, "seed");
        var directory = Path.Combine(seed, "schemas", underscoreLayout ? "Sample DB" : task.Id.ToString("D"));
        Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(directory, legacyFile))!);
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, legacyFile), schema.CreateScript);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(schema.CreateScript))).ToLowerInvariant();
        await File.WriteAllTextAsync(Path.Combine(directory, "manifest.json"), JsonSerializer.Serialize(
            new TrackedSchemaManifest(2, [new(schema.Key, legacyFile, hash)], SchemaPollingFiles.Scope, underscoreLayout ? task.Id : null)));
        await File.WriteAllTextAsync(Path.Combine(seed, "unrelated.txt"), "keep me\n");
        await fixture.GitAsync(seed, "add", ".");
        await fixture.GitAsync(seed, "-c", "user.name=Tests", "-c", "user.email=test@example.invalid", "commit", "-m", "legacy export");
        await fixture.GitAsync(seed, "push", fixture.RemotePath, "HEAD:refs/heads/schema-history");

        var pending = await fixture.AddPendingAsync(task.Id, schema);
        await using (var db = fixture.CreateDbContext())
        {
            (await db.SchemaPollingRuns.SingleAsync(r => r.Id == pending.Id)).CaptureJson = JsonSerializer.Serialize(
                new[] { new TrackedSchemaObject(schema.Key, legacyFile, hash, schema.CreateScript) });
            await db.SaveChangesAsync();
        }
        using var worker = fixture.Worker();
        await worker.ProcessRetriesAsync(CancellationToken.None);
        var migrated = await fixture.ReadRunAsync(pending.Id);
        Assert.Equal("Published", migrated.Status);
        Assert.Equal(0, migrated.AddedCount + migrated.ChangedCount + migrated.RemovedCount);
        var message = await fixture.GitAsync(fixture.RemotePath, "show", "-s", "--format=%B", migrated.CommitHash!);
        Assert.Contains("reorganize schema files", message);
        var files = await fixture.GitAsync(fixture.RemotePath, "ls-tree", "-r", "--name-only", "schema-history");
        Assert.DoesNotContain(task.Id.ToString("D"), files);
        Assert.DoesNotContain(legacyFile, files);
        Assert.Contains("schemas/Sample DB/Table/dbo.Invoice.sql", files);
        Assert.Equal(schema.CreateScript, await fixture.GitAsync(fixture.RemotePath, "show", "schema-history:schemas/Sample DB/Table/dbo.Invoice.sql"));
        Assert.Equal("keep me\n", await fixture.GitAsync(fixture.RemotePath, "show", "schema-history:unrelated.txt"));
        var repeat = await fixture.AddPendingAsync(task.Id, schema);
        await worker.ProcessRetriesAsync(CancellationToken.None);
        Assert.Equal("NoChange", (await fixture.ReadRunAsync(repeat.Id)).Status);
        Assert.Equal("3", (await fixture.GitAsync(fixture.RemotePath, "rev-list", "--count", "schema-history")).Trim());
    }

    [Fact]
    public async Task ObjectTypesStaySeparateAndChangesKeepTheSameFilePath()
    {
        await using var fixture = await PollingFixture.CreateAsync();
        await fixture.UseLocalGitAsync();
        var task = await fixture.AddTaskAsync();
        var view = new SchemaSnapshotObject("View|dbo|Invoice", "dbo", "Invoice", "View", "SELECT 1", "CREATE VIEW [dbo].[Invoice] AS SELECT 1 AS Id;\n");
        using var worker = fixture.Worker();
        await fixture.AddPendingAsync(task.Id, Schema(1), view);
        await worker.ProcessRetriesAsync(CancellationToken.None);
        var files = await fixture.GitAsync(fixture.RemotePath, "ls-tree", "-r", "--name-only", "schema-history");
        Assert.Contains("schemas/Sample DB/Table/dbo.Invoice.sql", files);
        Assert.Contains("schemas/Sample DB/View/dbo.Invoice.sql", files);
        var updated = view with { CreateScript = "CREATE VIEW [dbo].[Invoice] AS SELECT 2 AS Id;\n" };
        var second = await fixture.AddPendingAsync(task.Id, updated);
        await worker.ProcessRetriesAsync(CancellationToken.None);
        var result = await fixture.ReadRunAsync(second.Id);
        Assert.Equal("Published", result.Status);
        Assert.Equal(1, result.ChangedCount);
        Assert.Equal(1, result.RemovedCount);
        files = await fixture.GitAsync(fixture.RemotePath, "ls-tree", "-r", "--name-only", "schema-history");
        Assert.DoesNotContain("Table/", files);
        Assert.Contains("View/dbo.Invoice.sql", files);
        Assert.Equal(updated.CreateScript, await fixture.GitAsync(fixture.RemotePath, "show", "schema-history:schemas/Sample DB/View/dbo.Invoice.sql"));
    }

    [Fact]
    public async Task RenamedConnectionMovesItsExportAndDoesNotLeaveStaleFiles()
    {
        await using var fixture = await PollingFixture.CreateAsync();
        await fixture.UseLocalGitAsync();
        var task = await fixture.AddTaskAsync();
        using var worker = fixture.Worker();
        await fixture.AddPendingAsync(task.Id, Schema(1));
        await worker.ProcessRetriesAsync(CancellationToken.None);
        await using (var db = fixture.CreateDbContext())
        {
            (await db.Targets.SingleAsync()).Name = "Renamed connection";
            await db.SaveChangesAsync();
        }
        var renamed = await fixture.AddPendingAsync(task.Id, Schema(1));
        await worker.ProcessRetriesAsync(CancellationToken.None);
        Assert.Equal("Published", (await fixture.ReadRunAsync(renamed.Id)).Status);
        var files = await fixture.GitAsync(fixture.RemotePath, "ls-tree", "-r", "--name-only", "schema-history");
        Assert.DoesNotContain("Sample DB", files);
        Assert.Contains("schemas/Renamed connection/Table/dbo.Invoice.sql", files);
    }

    [Fact]
    public async Task SameConnectionFolderCannotBeOverwrittenByAnotherTask()
    {
        await using var fixture = await PollingFixture.CreateAsync();
        await fixture.UseLocalGitAsync();
        var task = await fixture.AddTaskAsync();
        using var worker = fixture.Worker();
        await fixture.AddPendingAsync(task.Id, Schema(1));
        await worker.ProcessRetriesAsync(CancellationToken.None);
        var other = await fixture.AddTaskAsync();
        var conflicting = await fixture.AddPendingAsync(other.Id, Schema(2));
        await worker.ProcessRetriesAsync(CancellationToken.None);
        var result = await fixture.ReadRunAsync(conflicting.Id);
        Assert.Equal("Pending", result.Status);
        Assert.Contains("belongs to another polling task", result.Error);
        Assert.Equal(Schema(1).CreateScript, await fixture.GitAsync(fixture.RemotePath, "show", "schema-history:schemas/Sample DB/Table/dbo.Invoice.sql"));
    }

    [Fact]
    public async Task PushRetryReusesPersistedMessageAfterAliasChanges()
    {
        await using var fixture = await PollingFixture.CreateAsync();
        await fixture.UseLocalGitAsync();
        var task = await fixture.AddTaskAsync();
        await using (var db = fixture.CreateDbContext())
        {
            (await db.SchemaPollingTasks.SingleAsync()).Alias = "original";
            await db.SaveChangesAsync();
        }
        var hook = Path.Combine(fixture.RemotePath, "hooks", "pre-receive");
        await File.WriteAllTextAsync(hook, "#!/bin/sh\nexit 1\n");
        // Git for Windows runs hooks regardless of mode; on Linux a hook without the execute bit is silently skipped.
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(hook, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        using var worker = fixture.Worker();
        var run = await fixture.AddPendingAsync(task.Id, Schema(1));
        await worker.ProcessRetriesAsync(CancellationToken.None);
        var failed = await fixture.ReadRunAsync(run.Id);
        Assert.Equal("Pending", failed.Status);
        Assert.NotNull(failed.CommitMessage);
        Assert.NotNull(failed.PushBaseCommitHash);
        Assert.Empty(Directory.EnumerateFileSystemEntries(fixture.CheckoutRoot));
        Assert.StartsWith("schema(original): record baseline", failed.CommitMessage);

        File.Delete(hook);
        await using (var db = fixture.CreateDbContext())
        {
            (await db.SchemaPollingTasks.SingleAsync()).Alias = "renamed";
            await db.SaveChangesAsync();
        }
        await fixture.MakeDueAsync(run.Id);
        await worker.ProcessRetriesAsync(CancellationToken.None);
        var published = await fixture.ReadRunAsync(run.Id);
        Assert.Equal("Published", published.Status);
        Assert.Null(published.CommitMessage);
        Assert.Null(published.PushBaseCommitHash);
        var remoteMessage = (await fixture.GitAsync(fixture.RemotePath, "log", "-1", "--format=%B", "schema-history")).TrimEnd();
        Assert.Equal(failed.CommitMessage, remoteMessage);
        Assert.Contains($"Capture-Run: {run.Id:D}", remoteMessage);
    }

    [Fact]
    public async Task PublicationFetchesOnlyTheRemoteTipAndDisposesItsCheckout()
    {
        await using var fixture = await PollingFixture.CreateAsync();
        await fixture.UseLocalGitAsync();
        await fixture.AdvanceRemoteAsync();
        var task = await fixture.AddTaskAsync();
        var run = await fixture.AddPendingAsync(task.Id, Schema(1));
        var objects = JsonSerializer.Deserialize<TrackedSchemaObject[]>(run.CaptureJson!)!;
        var publisher = new SchemaGitPublisher(fixture.Configuration, NullLogger.Instance);

        var result = await publisher.PublishAsync(task, run, objects, "Sample DB", "test-pat",
            async (_, _, _) =>
            {
                var work = Path.Combine(Assert.Single(Directory.EnumerateDirectories(fixture.CheckoutRoot)), "work");
                Assert.Equal("1", (await fixture.GitAsync(work, "rev-list", "--count", "HEAD")).Trim());
            },
            (_, _, _, _, _) => Task.CompletedTask, (_, _, _, _) => Task.CompletedTask, CancellationToken.None);

        Assert.Equal(result.CommitHash, (await fixture.GitAsync(fixture.RemotePath, "rev-parse", "schema-history")).Trim());
        Assert.Equal("3", (await fixture.GitAsync(fixture.RemotePath, "rev-list", "--count", "schema-history")).Trim());
        Assert.Empty(Directory.EnumerateFileSystemEntries(fixture.CheckoutRoot));
    }

    [Fact]
    public async Task PublicationReportsStartAfterAcquiringTheBranchLock()
    {
        await using var fixture = await PollingFixture.CreateAsync();
        await fixture.UseLocalGitAsync();
        var firstTask = await fixture.AddTaskAsync();
        var secondTask = await fixture.AddTaskAsync();
        var firstRun = await fixture.AddPendingAsync(firstTask.Id, Schema(1));
        var secondRun = await fixture.AddPendingAsync(secondTask.Id, Schema(1));
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publisher = new SchemaGitPublisher(fixture.Configuration, NullLogger.Instance);

        Task<PublishResult> Publish(SchemaPollingTask task, SchemaPollingRun run, string connection, Func<CancellationToken, Task> begin) =>
            publisher.PublishAsync(task, run, JsonSerializer.Deserialize<TrackedSchemaObject[]>(run.CaptureJson!)!, connection, "test-pat",
                (_, _, _) => Task.CompletedTask, (_, _, _, _, _) => Task.CompletedTask, (_, _, _, _) => Task.CompletedTask,
                CancellationToken.None, begin);

        var first = Publish(firstTask, firstRun, "Sample DB", _ => { firstStarted.SetResult(); return allowFirst.Task; });
        Task<PublishResult> second;
        try
        {
            await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            second = Publish(secondTask, secondRun, "QA DB", _ => { secondStarted.SetResult(); return Task.CompletedTask; });
            Assert.False(secondStarted.Task.IsCompleted);
        }
        finally { allowFirst.TrySetResult(); }

        var published = await Task.WhenAll(first, second);
        Assert.All(published, run => Assert.NotNull(run.CommitHash));
        Assert.True(secondStarted.Task.IsCompletedSuccessfully);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(10)]
    public async Task RetryRecognizesAnAcceptedPushAfterTheRemoteBranchAdvances(int interveningCommits)
    {
        await using var fixture = await PollingFixture.CreateAsync();
        await fixture.UseLocalGitAsync();
        var task = await fixture.AddTaskAsync();
        var run = await fixture.AddPendingAsync(task.Id, Schema(1));
        var baseCommit = (await fixture.GitAsync(fixture.RemotePath, "rev-parse", "schema-history")).Trim();
        using var worker = fixture.Worker();
        await worker.ProcessRetriesAsync(CancellationToken.None);
        var published = await fixture.ReadRunAsync(run.Id);
        Assert.Equal("Published", published.Status);
        var message = await fixture.GitAsync(fixture.RemotePath, "show", "-s", "--format=%B", published.CommitHash!);
        if (interveningCommits > 0) await fixture.AdvanceRemoteAsync(interveningCommits);

        // Restore the durable state from before the push to simulate losing the result.
        await using (var db = fixture.CreateDbContext())
        {
            var pending = await db.SchemaPollingRuns.SingleAsync(r => r.Id == run.Id);
            pending.Status = "Pending";
            pending.FinishedAtUtc = null;
            pending.CommitHash = null;
            pending.CaptureJson = run.CaptureJson;
            pending.BaseManifestHash = "<empty>";
            pending.CommitMessage = message.TrimEnd();
            pending.PushBaseCommitHash = baseCommit;
            await db.SaveChangesAsync();
        }

        await worker.ProcessRetriesAsync(CancellationToken.None);
        var recovered = await fixture.ReadRunAsync(run.Id);
        Assert.Equal("Published", recovered.Status);
        Assert.Equal(published.CommitHash, recovered.CommitHash);
        Assert.Equal(published.AddedCount, recovered.AddedCount);
        Assert.Equal((2 + interveningCommits).ToString(), (await fixture.GitAsync(fixture.RemotePath, "rev-list", "--count", "schema-history")).Trim());
        Assert.Empty(Directory.EnumerateFileSystemEntries(fixture.CheckoutRoot));
    }

    [Fact]
    public async Task CheckoutCleanupRemovesAbandonedRepositoriesAndKeepsActiveOnes()
    {
        await using var fixture = await PollingFixture.CreateAsync();
        using var active = new SchemaGitCheckout(fixture.Configuration, NullLogger.Instance);
        var abandoned = Path.Combine(fixture.CheckoutRoot, "poll-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(abandoned);
        await File.WriteAllTextAsync(Path.Combine(abandoned, "active.lock"), "");
        var objects = Path.Combine(abandoned, "work", ".git", "objects");
        Directory.CreateDirectory(objects);
        var readOnlyFile = Path.Combine(objects, "object");
        await File.WriteAllTextAsync(readOnlyFile, "git object");
        File.SetAttributes(readOnlyFile, FileAttributes.ReadOnly);

        SchemaGitCheckout.CleanAbandoned(fixture.Configuration, NullLogger.Instance);

        Assert.False(Directory.Exists(abandoned));
        Assert.True(Directory.Exists(active.WorkingDirectory));
    }

    [Fact]
    public async Task ExtendedGitOutagePreservesAndEventuallyPublishesEveryCaptureInOrder()
    {
        await using var fixture = await PollingFixture.CreateAsync();
        await fixture.UseLocalGitAsync();
        var task = await fixture.AddTaskAsync();
        using var worker = fixture.Worker();
        var first = await fixture.AddPendingAsync(task.Id, Schema(1));
        var second = await fixture.AddPendingAsync(task.Id, Schema(2));
        var offlinePath = Path.Combine(fixture.Root, "offline.git");
        Directory.Move(fixture.RemotePath, offlinePath);

        for (var attempt = 1; attempt <= 5; attempt++)
        {
            await fixture.MakeDueAsync(first.Id);
            await worker.ProcessRetriesAsync(CancellationToken.None);
            var failed = await fixture.ReadRunAsync(first.Id);
            Assert.Equal("Pending", failed.Status);
            Assert.Equal(attempt, failed.AttemptCount);
            Assert.Equal(first.CaptureJson, failed.CaptureJson);
            Assert.Null(failed.FinishedAtUtc);
            Assert.Contains("Git fetch failed", failed.Error);
            var minutes = attempt switch { 1 => 5, 2 => 15, _ => 60 };
            Assert.InRange(failed.RetryAtUtc!.Value, DateTime.UtcNow.AddMinutes(minutes - 1), DateTime.UtcNow.AddMinutes(minutes + 1));
            var waiting = await fixture.ReadRunAsync(second.Id);
            Assert.Equal("Pending", waiting.Status);
            Assert.Equal(0, waiting.AttemptCount);
            Assert.Equal(second.CaptureJson, waiting.CaptureJson);
        }

        // A later capture that is already due must not bypass the head's backoff.
        await worker.ProcessRetriesAsync(CancellationToken.None);
        Assert.Equal(5, (await fixture.ReadRunAsync(first.Id)).AttemptCount);
        Assert.Equal(0, (await fixture.ReadRunAsync(second.Id)).AttemptCount);

        Directory.Move(offlinePath, fixture.RemotePath);
        await fixture.MakeDueAsync(first.Id);
        await worker.ProcessRetriesAsync(CancellationToken.None);
        var firstPublished = await fixture.ReadRunAsync(first.Id);
        Assert.Equal("Published", firstPublished.Status);
        Assert.Equal(6, firstPublished.AttemptCount);
        Assert.Null(firstPublished.CaptureJson);
        Assert.Equal("Pending", (await fixture.ReadRunAsync(second.Id)).Status);

        await worker.ProcessRetriesAsync(CancellationToken.None);
        var secondPublished = await fixture.ReadRunAsync(second.Id);
        Assert.Equal("Published", secondPublished.Status);
        Assert.Equal(1, secondPublished.ChangedCount);
        Assert.Null(secondPublished.CaptureJson);
        var history = await fixture.GitAsync(fixture.RemotePath, "log", "--reverse", "--format=%B", "schema-history");
        Assert.True(history.IndexOf($"Capture-Run: {first.Id:D}", StringComparison.Ordinal)
            < history.IndexOf($"Capture-Run: {second.Id:D}", StringComparison.Ordinal));
        var path = $"schemas/Sample DB/{SchemaPollingFiles.FileName(Schema(1).Key)}";
        Assert.Equal(Schema(1).CreateScript, await fixture.GitAsync(fixture.RemotePath, "show", $"{firstPublished.CommitHash}:{path}"));
        Assert.Equal(Schema(2).CreateScript, await fixture.GitAsync(fixture.RemotePath, "show", $"{secondPublished.CommitHash}:{path}"));
        Assert.Equal("3", (await fixture.GitAsync(fixture.RemotePath, "rev-list", "--count", "schema-history")).Trim());
    }

    [Fact]
    public async Task RestartRecoversLegacyFailedPublicationsButNotFailedDatabaseReads()
    {
        await using var fixture = await PollingFixture.CreateAsync();
        var task = await fixture.AddTaskAsync();
        var stranded = await fixture.AddPendingAsync(task.Id, Schema(1));
        var interrupted = await fixture.AddPendingAsync(task.Id, Schema(2));
        var readFailure = new SchemaPollingRun { TaskId = task.Id, Status = "Failed", Error = "Database unavailable", FinishedAtUtc = DateTime.UtcNow };
        await using (var db = fixture.CreateDbContext())
        {
            var old = await db.SchemaPollingRuns.SingleAsync(r => r.Id == stranded.Id);
            old.Status = "Failed"; old.FinishedAtUtc = DateTime.UtcNow; old.RetryAtUtc = null; old.AttemptCount = 4;
            (await db.SchemaPollingRuns.SingleAsync(r => r.Id == interrupted.Id)).Status = "Publishing";
            db.Add(readFailure);
            await db.SaveChangesAsync();
        }

        using var worker = fixture.Worker();
        await worker.RecoverAsync(CancellationToken.None);

        var recovered = await fixture.ReadRunAsync(stranded.Id);
        Assert.Equal("Pending", recovered.Status);
        Assert.Equal(stranded.CaptureJson, recovered.CaptureJson);
        Assert.Null(recovered.FinishedAtUtc);
        Assert.True(recovered.RetryAtUtc <= DateTime.UtcNow);
        Assert.Equal("Pending", (await fixture.ReadRunAsync(interrupted.Id)).Status);
        Assert.Equal("Failed", (await fixture.ReadRunAsync(readFailure.Id)).Status);
        await worker.ProcessRetriesAsync(CancellationToken.None);
        Assert.Equal(5, (await fixture.ReadRunAsync(stranded.Id)).AttemptCount);
        Assert.Equal(0, (await fixture.ReadRunAsync(interrupted.Id)).AttemptCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentRequestsAndSchedulerShareOneCaptureClaim(bool includeScheduler)
    {
        await using var fixture = await PollingFixture.CreateAsync();
        var task = await fixture.AddTaskAsync();
        var captureEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCapture = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var captureCount = 0;
        using var worker = fixture.Worker(async (_, _) =>
        {
            Interlocked.Increment(ref captureCount);
            captureEntered.TrySetResult();
            await releaseCapture.Task;
            return [Schema(1)];
        });
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = Enumerable.Range(0, 16).Select(_ => Task.Run(async () =>
        {
            await start.Task;
            try { return (Guid?)await worker.RunNowAsync(task.Id, CancellationToken.None); }
            catch (InvalidOperationException ex) { Assert.Contains("already active", ex.Message); return null; }
        })).ToList();
        if (includeScheduler)
        {
            requests.Add(Task.Run(async () =>
            {
                await start.Task;
                await worker.ProcessDueTasksAsync(CancellationToken.None);
                return (Guid?)null;
            }));
        }

        Guid firstId;
        try
        {
            start.SetResult();
            var claimed = await Task.WhenAll(requests).WaitAsync(TimeSpan.FromSeconds(20));
            await captureEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await using var db = fixture.CreateDbContext();
            var onlyRun = Assert.Single(await db.SchemaPollingRuns.ToListAsync());
            firstId = onlyRun.Id;
            Assert.Equal("Capturing", onlyRun.Status);
            Assert.Equal(1, Volatile.Read(ref captureCount));
            var persistedTask = await db.SchemaPollingTasks.SingleAsync();
            if (claimed.Any(id => id.HasValue))
            {
                Assert.Single(claimed, id => id.HasValue);
                Assert.Equal(task.NextDueAtUtc, persistedTask.NextDueAtUtc);
            }
            else
            {
                Assert.True(includeScheduler);
                Assert.Equal(task.NextDueAtUtc, onlyRun.ScheduledAtUtc);
                Assert.True(persistedTask.NextDueAtUtc > DateTime.UtcNow);
            }
        }
        finally { releaseCapture.TrySetResult(); }

        await fixture.WaitForAsync(firstId, r => r.Status == "Pending" && r.AttemptCount == 1);
        // A completed capture releases the claim even when publication failed.
        var nextId = await worker.RunNowAsync(task.Id, CancellationToken.None);
        await fixture.WaitForAsync(nextId, r => r.Status == "Pending");
        Assert.Equal(2, Volatile.Read(ref captureCount));
        Assert.True((await fixture.ReadRunAsync(nextId)).StartedAtUtc > (await fixture.ReadRunAsync(firstId)).StartedAtUtc);
        Assert.Equal(0, (await fixture.ReadRunAsync(nextId)).AttemptCount);
    }

    [Fact]
    public async Task BacklogPauseStopsCapturesButStillDrainsPendingPublications()
    {
        await using var fixture = await PollingFixture.CreateAsync();
        await fixture.UseLocalGitAsync();
        fixture.Configuration["SchemaPolling:MaxPendingRuns"] = "1";
        var task = await fixture.AddTaskAsync();
        var head = await fixture.AddPendingAsync(task.Id, Schema(1));
        using var worker = fixture.Worker();

        await worker.ProcessDueTasksAsync(CancellationToken.None);
        await using (var db = fixture.CreateDbContext())
        {
            Assert.False((await db.SchemaPollingTasks.SingleAsync()).Enabled);
            Assert.Single(await db.SchemaPollingRuns.ToListAsync());
        }
        await worker.ProcessRetriesAsync(CancellationToken.None);
        Assert.Equal("Published", (await fixture.ReadRunAsync(head.Id)).Status);
    }

    [Fact]
    public async Task MissingGitExecutableIsReportedClearlyAndTheCaptureStaysPending()
    {
        await using var fixture = await PollingFixture.CreateAsync();
        fixture.Configuration["SchemaPolling:GitExecutable"] = "git-executable-that-does-not-exist";
        var task = await fixture.AddTaskAsync();
        var run = await fixture.AddPendingAsync(task.Id, Schema(1));
        using var worker = fixture.Worker();

        await worker.ProcessRetriesAsync(CancellationToken.None);

        var failed = await fixture.ReadRunAsync(run.Id);
        Assert.Equal("Pending", failed.Status);
        Assert.NotNull(failed.CaptureJson);
        Assert.Contains("'git-executable-that-does-not-exist' was not found on the API host", failed.Error);
        Assert.Contains("SchemaPolling:GitExecutable", failed.Error);
        // The branch picker must report the same cause as a readable message, not a 500.
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new SchemaGitRemoteBrowser(fixture.Configuration).DiscoverBranchesAsync(PollingFixture.RemoteUrl, "test-pat", CancellationToken.None));
        Assert.Contains("was not found on the API host", ex.Message);
    }

    [Fact]
    public async Task RestartEndsBackoffSoAHostFixTakesEffectImmediately()
    {
        await using var fixture = await PollingFixture.CreateAsync();
        await fixture.UseLocalGitAsync();
        var task = await fixture.AddTaskAsync();
        var run = await fixture.AddPendingAsync(task.Id, Schema(1));
        await using (var db = fixture.CreateDbContext())
        {
            var backedOff = await db.SchemaPollingRuns.SingleAsync(r => r.Id == run.Id);
            backedOff.AttemptCount = 60; backedOff.RetryAtUtc = DateTime.UtcNow.AddMinutes(45); backedOff.Error = "Git executable 'git' was not found on the API host.";
            await db.SaveChangesAsync();
        }
        using var worker = fixture.Worker();

        await worker.ProcessRetriesAsync(CancellationToken.None);
        Assert.Equal(0, (await fixture.ReadRunAsync(run.Id)).AttemptCount - 60);

        await worker.RecoverAsync(CancellationToken.None);
        await worker.ProcessRetriesAsync(CancellationToken.None);

        var published = await fixture.ReadRunAsync(run.Id);
        Assert.Equal("Published", published.Status);
        Assert.Equal(61, published.AttemptCount);
        Assert.Null(published.CaptureJson);
    }

    [Fact]
    public async Task DiscoverBranchesListsRemoteHeadsSorted()
    {
        await using var fixture = await PollingFixture.CreateAsync();
        await fixture.UseLocalGitAsync();
        await fixture.GitAsync(fixture.RemotePath, "update-ref", "refs/heads/develop", "refs/heads/schema-history");

        var branches = await new SchemaGitRemoteBrowser(fixture.Configuration)
            .DiscoverBranchesAsync(PollingFixture.RemoteUrl, "test-pat", CancellationToken.None);

        Assert.Equal(new[] { "develop", "schema-history" }, branches);
    }

    [Fact]
    public async Task DiscoverBranchesRejectsNonHttpsUrl()
    {
        await using var fixture = await PollingFixture.CreateAsync();
        var browser = new SchemaGitRemoteBrowser(fixture.Configuration);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => browser.DiscoverBranchesAsync("git@example.com:org/repo.git", "test-pat", CancellationToken.None));
    }

    [Fact]
    public async Task NewTaskDiscoversBranchesUsingSavedPatWithoutReturningIt()
    {
        await using var fixture = await PollingFixture.CreateAsync();
        await fixture.UseLocalGitAsync();
        var source = await fixture.AddTaskAsync();
        await using var db = fixture.CreateDbContext();
        var controller = new SqlDeploy.Api.Controllers.SchemaPollingController(db, fixture.Crypto, null!, fixture.Configuration) {
            ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext {
                HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext()
            }
        };
        var result = Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(await controller.DiscoverBranches(
            new DiscoverSchemaPollingBranchesDto(source.RepositoryUrl, null, source.Id)));
        var view = Assert.IsType<SchemaPollingBranchesView>(result.Value);
        Assert.Equal(new[] { "schema-history" }, view.Branches);
        Assert.DoesNotContain("test-pat", JsonSerializer.Serialize(view));
        Assert.Single(await db.SchemaPollingTasks.ToListAsync());
    }

    [Fact]
    public async Task DiscoverBranchesStripsBareUsernameFromAzureDevOpsStyleUrl()
    {
        // Azure DevOps hands out clone URLs like https://org@dev.azure.com/...;
        // that username is not a secret and must not be rejected as one.
        await using var fixture = await PollingFixture.CreateAsync();
        await fixture.UseLocalGitAsync();
        var urlWithBareUsername = PollingFixture.RemoteUrl.Replace("https://", "https://someorg@");

        var branches = await new SchemaGitRemoteBrowser(fixture.Configuration)
            .DiscoverBranchesAsync(urlWithBareUsername, "test-pat", CancellationToken.None);

        Assert.Equal(new[] { "schema-history" }, branches);
    }

    [Fact]
    public async Task RunNowRefusesAScopedTaskWhoseExecutionAccountIsMissingOrDisabled()
    {
        await using var fixture = await PollingFixture.CreateAsync();
        var task = await fixture.AddTaskAsync();
        await fixture.ScopeToLegacyAsync(task.Id, null);
        using var worker = fixture.Worker();

        var missing = await Assert.ThrowsAsync<InvalidOperationException>(() => worker.RunNowAsync(task.Id, CancellationToken.None));
        Assert.Contains("execution account is unavailable", missing.Message);
        Assert.Contains("Edit this Git Sync task", missing.Message);
        Assert.DoesNotContain("reviewed request", missing.Message);

        await fixture.ScopeToLegacyAsync(task.Id, await fixture.AddUserAsync(disabled: true));
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.RunNowAsync(task.Id, CancellationToken.None));
        await using var db = fixture.CreateDbContext();
        Assert.Empty(await db.SchemaPollingRuns.ToListAsync());
    }

    [Fact]
    public async Task RunNowStillStartsWhenTheExecutionAccountIsEnabled()
    {
        await using var fixture = await PollingFixture.CreateAsync();
        var task = await fixture.AddTaskAsync();
        await fixture.ScopeToLegacyAsync(task.Id, await fixture.AddUserAsync(disabled: false));
        using var worker = fixture.Worker((_, _) => throw new TimeoutException("Stop before any SQL access."));

        var id = await worker.RunNowAsync(task.Id, CancellationToken.None);

        await fixture.WaitForAsync(id, run => run.Status == "CaptureRetry");
    }

    [Fact]
    public async Task ScheduledRunExplainsAnUnavailableExecutionAccountInGitSyncTerms()
    {
        await using var fixture = await PollingFixture.CreateAsync();
        var task = await fixture.AddTaskAsync();
        await fixture.ScopeToLegacyAsync(task.Id, null);
        using var worker = new SchemaPollingWorker(fixture, fixture.Crypto, fixture.Configuration, NullLogger<SchemaPollingWorker>.Instance);

        await worker.ProcessDueTasksAsync(CancellationToken.None);
        var id = (await fixture.ReadRunsAsync(task.Id)).Single().Id;
        await fixture.WaitForAsync(id, run => run.Status == "Failed");

        var failed = await fixture.ReadRunAsync(id);
        Assert.Contains("execution account is unavailable", failed.Error);
        Assert.Contains(SchemaPollingWorker.GitSyncRemedy, failed.Error);
        Assert.DoesNotContain("reviewed request", failed.Error);
    }

    [Fact]
    public void OnlyTheReviewedRequestSentenceIsRewrittenForGitSync()
    {
        Assert.Equal($"A connection or credential grant changed. {SchemaPollingWorker.GitSyncRemedy}",
            SchemaPollingWorker.ForGitSync($"A connection or credential grant changed. {ExecutionAccess.NewRequest}"));
        Assert.Equal("The execution grant was revoked.", SchemaPollingWorker.ForGitSync("The execution grant was revoked."));
    }

    [Fact]
    public async Task DiscoverBranchesRejectsUrlWithEmbeddedPassword()
    {
        await using var fixture = await PollingFixture.CreateAsync();
        var browser = new SchemaGitRemoteBrowser(fixture.Configuration);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => browser.DiscoverBranchesAsync("https://user:secret@schema-polling.invalid/schema.git", "test-pat", CancellationToken.None));
        Assert.Contains("embedded password", ex.Message);
    }

    private static SchemaSnapshotObject Schema(int version)
    {
        var script = $"CREATE TABLE [dbo].[Invoice] ([Id] int, [Version{version}] int);\n";
        return new("Table|dbo|Invoice", "dbo", "Invoice", "Table", script, script);
    }

    private sealed class PollingFixture : IDbContextFactory<AppDbContext>, IAsyncDisposable
    {
        private readonly DbContextOptions<AppDbContext> _options;
        private readonly Dictionary<string, string?> _gitEnvironment = new();
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "SqlDeploy.SchemaPollingTests", Guid.NewGuid().ToString("N"));
        public string RemotePath => Path.Combine(Root, "remote.git");
        public string CheckoutRoot => Path.Combine(Root, "checkouts");
        public const string RemoteUrl = "https://schema-polling.invalid/schema.git";
        public IConfigurationRoot Configuration { get; }
        public CryptoService Crypto { get; }

        private PollingFixture()
        {
            Directory.CreateDirectory(Root);
            _options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite($"Data Source={Path.Combine(Root, "app.db")};Pooling=False").Options;
            Configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SchemaPolling:CheckoutDirectory"] = CheckoutRoot,
                ["SchemaPolling:MaxConcurrentCaptures"] = "4"
            }).Build();
            var key = new byte[32]; RandomNumberGenerator.Fill(key);
            SetGitEnvironment("SQLDEPLOY_ENCRYPTION_KEY", Convert.ToBase64String(key));
            Crypto = new CryptoService(new ConfigurationBuilder().Build());
        }

        public static async Task<PollingFixture> CreateAsync()
        {
            var fixture = new PollingFixture();
            await using var db = fixture.CreateDbContext();
            await db.Database.MigrateAsync();
            return fixture;
        }

        public AppDbContext CreateDbContext() => new(_options);
        public Task<AppDbContext> CreateDbContextAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(CreateDbContext());
        }

        public SchemaPollingWorker Worker(Func<SchemaPollingTask, CancellationToken, Task<IReadOnlyCollection<SchemaSnapshotObject>>>? capture = null, INotificationService? notifications = null, WorkClaims? claims = null) =>
            new(this, Crypto, Configuration, NullLogger<SchemaPollingWorker>.Instance,
                capture ?? ((_, _) => throw new InvalidOperationException("This test must not access SQL Server.")), notifications, claims);

        public async Task<SchemaPollingTask> AddTaskAsync()
        {
            var task = new SchemaPollingTask
            {
                TargetId = Guid.NewGuid(), Enabled = true, NextDueAtUtc = DateTime.UtcNow.AddMinutes(-1),
                PollIntervalMinutes = 15, RepositoryUrl = RemoteUrl, Branch = "schema-history",
                EncryptedToken = Crypto.Encrypt("test-pat"), CreatedBy = "tester"
            };
            await using var db = CreateDbContext();
            db.Add(new Target { Id = task.TargetId, Name = "Sample DB", EncryptedConnectionString = Crypto.Encrypt("test-connection") });
            db.Add(task);
            await db.SaveChangesAsync();
            return task;
        }

        public async Task<SchemaPollingRun> AddPendingAsync(Guid taskId, params SchemaSnapshotObject[] schemas)
        {
            var run = new SchemaPollingRun
            {
                TaskId = taskId, ScheduledAtUtc = DateTime.UtcNow, StartedAtUtc = DateTime.UtcNow,
                Status = "Pending", RetryAtUtc = DateTime.UtcNow.AddMinutes(-1), ObjectCount = schemas.Length,
                CaptureJson = JsonSerializer.Serialize(schemas.Select(schema => new TrackedSchemaObject(schema.Key, SchemaPollingFiles.FileName(schema.Key),
                    Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(schema.CreateScript))).ToLowerInvariant(), schema.CreateScript)))
            };
            await using var db = CreateDbContext();
            var last = await db.SchemaPollingRuns.Where(r => r.TaskId == taskId).MaxAsync(r => (DateTime?)r.StartedAtUtc);
            if (last.HasValue && last >= run.StartedAtUtc) run.StartedAtUtc = last.Value.AddTicks(1);
            db.Add(run);
            await db.SaveChangesAsync();
            return run;
        }

        // Gives the task a workspace, like one created after workspaces existed; null leaves it without an execution account.
        public async Task ScopeToLegacyAsync(Guid taskId, Guid? actor)
        {
            await using var db = CreateDbContext();
            var task = await db.SchemaPollingTasks.SingleAsync(t => t.Id == taskId);
            task.WorkspaceId = "legacy"; task.ActorUserId = actor;
            await db.SaveChangesAsync();
        }

        public async Task<Guid> AddUserAsync(bool disabled)
        {
            await using var db = CreateDbContext();
            var user = new AppUser { IdentityKey = Guid.NewGuid().ToString("N"), DisplayName = "Git Sync owner", Disabled = disabled };
            db.Users.Add(user);
            await db.SaveChangesAsync();
            return user.Id;
        }

        public async Task<List<SchemaPollingRun>> ReadRunsAsync(Guid taskId)
        {
            await using var db = CreateDbContext();
            return await db.SchemaPollingRuns.AsNoTracking().Where(r => r.TaskId == taskId).ToListAsync();
        }

        public async Task<SchemaPollingRun> ReadRunAsync(Guid id)
        {
            await using var db = CreateDbContext();
            return await db.SchemaPollingRuns.AsNoTracking().SingleAsync(r => r.Id == id);
        }

        public async Task MakeDueAsync(Guid id)
        {
            await using var db = CreateDbContext();
            (await db.SchemaPollingRuns.SingleAsync(r => r.Id == id)).RetryAtUtc = DateTime.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync();
        }

        public async Task WaitForAsync(Guid id, Func<SchemaPollingRun, bool> condition, TimeSpan? timeout = null)
        {
            var timer = Stopwatch.StartNew();
            while (timer.Elapsed < (timeout ?? TimeSpan.FromSeconds(10)))
            {
                if (condition(await ReadRunAsync(id))) return;
                await Task.Delay(20);
            }
            var run = await ReadRunAsync(id);
            Assert.Fail($"Run {id} did not reach the expected state: {run.Status}, attempt {run.AttemptCount}, {run.Error}");
        }

        public async Task UseLocalGitAsync()
        {
            var globalConfig = Path.Combine(Root, "gitconfig");
            await File.WriteAllTextAsync(globalConfig, "");
            SetGitEnvironment("GIT_CONFIG_GLOBAL", globalConfig);
            SetGitEnvironment("GIT_CONFIG_NOSYSTEM", "1");
            SetGitEnvironment("GIT_CONFIG_COUNT", "0");
            SetGitEnvironment("GIT_CONFIG_PARAMETERS", null);
            var seed = Path.Combine(Root, "seed");
            await GitAsync(Root, "init", "--bare", RemotePath);
            await GitAsync(Root, "init", "--initial-branch=schema-history", seed);
            await GitAsync(seed, "-c", "user.name=Schema Polling Tests", "-c", "user.email=test@example.invalid", "commit", "--allow-empty", "-m", "seed");
            await GitAsync(seed, "push", RemotePath, "HEAD:refs/heads/schema-history");
            var fileUri = new Uri(RemotePath + Path.DirectorySeparatorChar).AbsoluteUri;
            await GitAsync(Root, "config", "--file", globalConfig, $"url.{fileUri}.insteadOf", RemoteUrl);
        }

        public async Task AdvanceRemoteAsync(int commits = 1)
        {
            var seed = Path.Combine(Root, "seed");
            await GitAsync(seed, "pull", "--ff-only", RemotePath, "schema-history");
            for (var i = 0; i < commits; i++)
                await GitAsync(seed, "-c", "user.name=Schema Polling Tests", "-c", "user.email=test@example.invalid", "commit", "--allow-empty", "-m", "unrelated change");
            await GitAsync(seed, "push", RemotePath, "HEAD:refs/heads/schema-history");
        }

        private void SetGitEnvironment(string name, string? value)
        {
            _gitEnvironment.TryAdd(name, Environment.GetEnvironmentVariable(name));
            Environment.SetEnvironmentVariable(name, value);
        }

        public async Task<string> GitAsync(string work, params string[] arguments)
        {
            var start = new ProcessStartInfo("git") { WorkingDirectory = work, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            foreach (var argument in arguments) start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            try { await process.WaitForExitAsync(timeout.Token); }
            catch { process.Kill(entireProcessTree: true); throw; }
            var output = await stdout;
            Assert.True(process.ExitCode == 0, $"git {string.Join(' ', arguments)} failed: {await stderr}");
            return output;
        }

        public ValueTask DisposeAsync()
        {
            foreach (var pair in _gitEnvironment) Environment.SetEnvironmentVariable(pair.Key, pair.Value);
            // Only remove this fixture's unique directory. Git marks object
            // files read-only on Windows, so clear that attribute first.
            var allowed = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "SqlDeploy.SchemaPollingTests")) + Path.DirectorySeparatorChar;
            if (!Path.GetFullPath(Root).StartsWith(allowed, StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException("Invalid fixture cleanup path.");
            foreach (var file in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(Root, recursive: true);
            return ValueTask.CompletedTask;
        }
    }
}
