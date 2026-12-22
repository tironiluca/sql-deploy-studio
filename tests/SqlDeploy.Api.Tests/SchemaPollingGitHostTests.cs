using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;
using SqlDatabase = SqlDeploy.Api.Tests.MigrationIntegritySqlTests.Database;

namespace SqlDeploy.Api.Tests;

// Polling against a Git host that speaks HTTPS and checks tokens (issue #28).
public sealed partial class SchemaPollingTests
{
    private const string HistoryBranch = "schema-history";
    private const string PollToken = "azdo-synthetic-poll-token-0123456789";

    [Fact]
    public async Task ATokenIsNeverSentToTheHostARepositoryRedirectsTo()
    {
        await using var host = await TestGitHost.StartAsync(); await using var fixture = await PollingFixture.CreateAsync();
        host.Tokens[PollToken] = new(); await host.CommitAsync(HistoryBranch, "Seed");
        // The other host answers the first request, as a repository that really moved would.
        host.Before = context =>
        {
            if (GitDeliveryHttpTests.Redirect(context)) return Task.FromResult(true);
            context.Request.Headers.Authorization = "Bearer " + PollToken; return Task.FromResult(false);
        };
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => new SchemaGitRemoteBrowser(fixture.Configuration).DiscoverBranchesAsync(TestGitHost.GitHub, PollToken, default));
        Assert.Contains("302", refused.Message);

        var task = await AddProjectTaskAsync(fixture, "not used");
        using var worker = fixture.Worker((_, _) => Task.FromResult<IReadOnlyCollection<SchemaSnapshotObject>>([Schema(1)]));
        var run = await worker.RunNowAsync(task.Id, default);
        await fixture.WaitForAsync(run, r => r.Status == "Pending" && r.AttemptCount == 1);
        Assert.DoesNotContain(host.Requests, request => request.Host == "elsewhere.example");
    }

    [Fact]
    public async Task APendingExportIsPublishedUnchangedAfterTheTokenIsReplaced()
    {
        await using var host = await TestGitHost.StartAsync(); await using var fixture = await PollingFixture.CreateAsync();
        host.Tokens["replacement-token"] = new(); await host.CommitAsync(HistoryBranch, "Seed");
        var log = new RecordingLog(); var task = await AddProjectTaskAsync(fixture, "not used");
        var captures = 0;
        using var worker = new SchemaPollingWorker(fixture, fixture.Crypto, fixture.Configuration, log,
            (_, _) => Task.FromResult<IReadOnlyCollection<SchemaSnapshotObject>>([Schema(++captures)]));

        // The host no longer accepts the token.
        var run = await worker.RunNowAsync(task.Id, default);
        await fixture.WaitForAsync(run, r => r.Status == "Pending" && r.AttemptCount == 1);
        var pending = await fixture.ReadRunAsync(run);
        Assert.Contains("Git fetch failed", pending.Error);
        // The task is edited, then the token is replaced by one that may only read.
        await using (var db = fixture.CreateDbContext())
        {
            var edited = (await db.SchemaPollingTasks.FindAsync(task.Id))!;
            edited.Alias = "renamed"; edited.OptionsJson = JsonSerializer.Serialize(new SchemaPollingOptions(["View"]).Validate());
            (await db.RepositoryCredentials.SingleAsync()).EncryptedSecret = fixture.Crypto.Encrypt("replacement-token");
            await db.SaveChangesAsync();
        }
        host.Tokens["replacement-token"] = new(Write: false);
        await fixture.MakeDueAsync(run); await worker.ProcessRetriesAsync(default);
        pending = await fixture.ReadRunAsync(run);
        Assert.Equal(("Pending", 2), (pending.Status, pending.AttemptCount)); Assert.Contains("Git push failed", pending.Error);
        var (message, payload) = (pending.CommitMessage!, pending.CaptureJson!);

        // It may write now, but the answer to the push is lost while a colleague works on the branch.
        host.Tokens["replacement-token"] = new();
        host.LoseAnswer = context => context.Request.Path.Value!.EndsWith("/git-receive-pack", StringComparison.Ordinal);
        await fixture.MakeDueAsync(run); await worker.ProcessRetriesAsync(default);
        pending = await fixture.ReadRunAsync(run);
        Assert.Equal(("Pending", 3, message, payload), (pending.Status, pending.AttemptCount, pending.CommitMessage, pending.CaptureJson));
        host.LoseAnswer = null;
        var pushed = (await host.TipAsync(HistoryBranch))!;
        Assert.Equal(message.Trim(), (await host.ServerAsync("log", "-1", "--format=%B", pushed)).Trim());
        Assert.DoesNotContain("renamed", message);

        await fixture.MakeDueAsync(run); await worker.ProcessRetriesAsync(default);
        var published = await fixture.ReadRunAsync(run);
        Assert.Equal(("Published", pushed), (published.Status, published.CommitHash));
        Assert.Equal(pushed, await host.TipAsync(HistoryBranch));
        Assert.Equal(1, captures);
        Assert.Equal("Table", JsonSerializer.Deserialize<TrackedSchemaManifest>(await host.ServerAsync("show", HistoryBranch + ":schemas/Sample DB/manifest.json"))!.Scope);
        foreach (var secret in new[] { PollToken, "replacement-token" }) Assert.DoesNotContain(log.Lines, line => line.Contains(secret, StringComparison.Ordinal));
        Assert.DoesNotContain(PollToken, pending.Error!);
    }

    [Fact]
    public async Task APendingExportIsNotPushedAfterTheRepositoryGrantIsRevoked()
    {
        await using var host = await TestGitHost.StartAsync(); await using var fixture = await PollingFixture.CreateAsync();
        host.Tokens[PollToken] = new(Write: false); await host.CommitAsync(HistoryBranch, "Seed");
        var task = await AddProjectTaskAsync(fixture, "not used");
        using var worker = fixture.Worker((_, _) => Task.FromResult<IReadOnlyCollection<SchemaSnapshotObject>>([Schema(1)]));
        var run = await worker.RunNowAsync(task.Id, default);
        await fixture.WaitForAsync(run, r => r.Status == "Pending" && r.AttemptCount == 1);
        host.Tokens[PollToken] = new();
        await using (var db = fixture.CreateDbContext()) await db.RepositoryCredentials.ExecuteUpdateAsync(s => s.SetProperty(c => c.AllowBackgroundUse, false));
        var before = host.Requests.Count; var tip = await host.TipAsync(HistoryBranch);
        await fixture.MakeDueAsync(run); await worker.ProcessRetriesAsync(default);
        var refused = await fixture.ReadRunAsync(run);
        Assert.Equal("Pending", refused.Status); Assert.Contains("grant", refused.Error, StringComparison.OrdinalIgnoreCase);
        // The token is not even used.
        Assert.Equal((before, tip), (host.Requests.Count, await host.TipAsync(HistoryBranch)));
    }

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task AnUnattendedWorkerPublishesRepeatableExportsOfOneScope()
    {
        await using var database = await SqlDatabase.CreateAsync(SqlServerQualification.Connection);
        await database.ExecuteAsync("CREATE TABLE dbo.Product (Id int NOT NULL CONSTRAINT PK_Product PRIMARY KEY, Name nvarchar(50) NOT NULL CONSTRAINT DF_Name DEFAULT N'é');");
        await database.ExecuteAsync("CREATE VIEW dbo.ProductNames AS SELECT Name FROM dbo.Product;");
        await using var host = await TestGitHost.StartAsync(); await using var fixture = await PollingFixture.CreateAsync();
        host.Tokens[PollToken] = new(PullRequests: false); await host.CommitAsync(HistoryBranch, "Seed"); await host.CommitAsync("second-history", "Seed");
        var task = await AddProjectTaskAsync(fixture, database.ConnectionString); var log = new RecordingLog();
        // The hosted service itself, started and stopped as with the application. It polls what is due.
        async Task<SchemaPollingRun> PollAsync(string expected)
        {
            var known = (await fixture.ReadRunsAsync(task.Id)).Select(r => r.Id).ToHashSet();
            await using (var db = fixture.CreateDbContext()) await db.SchemaPollingTasks.ExecuteUpdateAsync(s => s.SetProperty(t => t.NextDueAtUtc, DateTime.UtcNow.AddMinutes(-1)));
            using var worker = new SchemaPollingWorker(fixture, fixture.Crypto, fixture.Configuration, log);
            await worker.StartAsync(default);
            SchemaPollingRun? run = null;
            for (var i = 0; i < 600 && (run = (await fixture.ReadRunsAsync(task.Id)).SingleOrDefault(r => !known.Contains(r.Id))) is null; i++) await Task.Delay(50);
            Assert.NotNull(run);
            await fixture.WaitForAsync(run.Id, r => r.Status == expected, TimeSpan.FromSeconds(45));
            await worker.StopAsync(default);
            return await fixture.ReadRunAsync(run.Id);
        }
        var first = await PollAsync("Published");
        Assert.Equal("Initial", first.BaselineRevision); Assert.Equal(first.CommitHash, await host.TipAsync(HistoryBranch));
        var files = await host.ServerAsync("ls-tree", "-r", "--name-only", HistoryBranch, "schemas");
        Assert.Contains("Table/dbo.Product.sql", files); Assert.DoesNotContain("ProductNames", files);
        // Data and out-of-scope objects are not schema changes of this scope.
        await database.ExecuteAsync("INSERT dbo.Product (Id) VALUES (1); EXEC(N'CREATE VIEW dbo.Unrelated AS SELECT 1 AS One');");
        await PollAsync("NoChange");
        Assert.Equal(first.CommitHash, await host.TipAsync(HistoryBranch));
        // The same database gives the same files byte for byte on another branch.
        await using (var db = fixture.CreateDbContext()) await db.SchemaPollingTasks.ExecuteUpdateAsync(s => s.SetProperty(t => t.Branch, "second-history"));
        await PollAsync("Published");
        Assert.Equal(await host.ServerAsync("rev-parse", HistoryBranch + ":schemas"), await host.ServerAsync("rev-parse", "second-history:schemas"));
        Assert.DoesNotContain(log.Lines, line => line.Contains(PollToken, StringComparison.Ordinal) || line.Contains(database.ConnectionString, StringComparison.Ordinal));
    }

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task AKilledCaptureIsRetriedWithItsOriginalScopeAndAnUnreachableServerIsGivenUp()
    {
        await using var database = await SqlDatabase.CreateAsync(SqlServerQualification.Connection);
        await database.ExecuteAsync("CREATE TABLE dbo.Product (Id int NOT NULL);");
        await using var host = await TestGitHost.StartAsync(); await using var fixture = await PollingFixture.CreateAsync();
        host.Tokens[PollToken] = new(); var seed = await host.CommitAsync(HistoryBranch, "Seed");
        var task = await AddProjectTaskAsync(fixture, database.ConnectionString);
        using var worker = new SchemaPollingWorker(fixture, fixture.Crypto, fixture.Configuration, new RecordingLog());
        Guid run;
        // An open schema change blocks the catalog read. Its session is then killed.
        await using (var blocker = new SqlConnection(database.ConnectionString))
        {
            await blocker.OpenAsync();
            await using var change = new SqlCommand("BEGIN TRANSACTION; ALTER TABLE dbo.Product ADD Quantity int NULL;", blocker); await change.ExecuteNonQueryAsync();
            run = await worker.RunNowAsync(task.Id, default);
            var blocked = 0;
            for (var i = 0; i < 400 && blocked == 0; i++)
            {
                await Task.Delay(50);
                blocked = await database.ScalarAsync($"SELECT ISNULL(MAX(session_id),0) FROM sys.dm_exec_requests WHERE blocking_session_id={blocker.ServerProcessId}");
            }
            Assert.NotEqual(0, blocked);
            await database.ExecuteAsync($"KILL {blocked}");
            await fixture.WaitForAsync(run, r => r.Status is "CaptureRetry" or "Failed", TimeSpan.FromSeconds(30));
        }
        var interrupted = await fixture.ReadRunAsync(run);
        Assert.True(interrupted.Status == "CaptureRetry", interrupted.Error); Assert.Null(interrupted.CaptureJson);
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.RunNowAsync(task.Id, default));
        await using (var db = fixture.CreateDbContext())
        {
            (await db.SchemaPollingTasks.FindAsync(task.Id))!.OptionsJson = JsonSerializer.Serialize(new SchemaPollingOptions(["View"]).Validate());
            await db.SaveChangesAsync();
        }
        await fixture.MakeDueAsync(run); await worker.ProcessRetriesAsync(default);
        await fixture.WaitForAsync(run, r => r.Status == "Published", TimeSpan.FromSeconds(45));
        Assert.Contains("Table/dbo.Product.sql", await host.ServerAsync("ls-tree", "-r", "--name-only", HistoryBranch, "schemas"));

        // Nothing listens on this port. Three attempts are made, then the run fails without touching Git.
        var tip = await host.TipAsync(HistoryBranch); Assert.NotEqual(seed, tip);
        var unreachable = new SqlConnectionStringBuilder(database.ConnectionString) { DataSource = "127.0.0.1,1", ConnectTimeout = 3, Pooling = false }.ConnectionString;
        await using (var db = fixture.CreateDbContext()) await db.ConnectionProfiles.ExecuteUpdateAsync(s => s.SetProperty(p => p.EncryptedSecret, fixture.Crypto.Encrypt(unreachable)));
        run = await worker.RunNowAsync(task.Id, default);
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            await fixture.WaitForAsync(run, r => r.CaptureAttemptCount == attempt && r.Status == (attempt < 3 ? "CaptureRetry" : "Failed"), TimeSpan.FromSeconds(30));
            if (attempt < 3) { await fixture.MakeDueAsync(run); await worker.ProcessRetriesAsync(default); }
        }
        Assert.Equal(tip, await host.TipAsync(HistoryBranch));
    }

    // Uses a SQL login, so it is not part of the LocalDB qualification.
    [SqlServerLoginFact]
    public async Task ALoginThatLosesItsPermissionsPublishesNothingInsteadOfDeletingTheExport()
    {
        await using var database = await SqlDatabase.CreateAsync(SqlServerQualification.Connection);
        await using var host = await TestGitHost.StartAsync(); await using var fixture = await PollingFixture.CreateAsync();
        host.Tokens[PollToken] = new(); await host.CommitAsync(HistoryBranch, "Seed");
        var login = "poll_" + Guid.NewGuid().ToString("N"); var password = "Aa1!" + Guid.NewGuid().ToString("N");
        await database.ExecuteAsync("CREATE TABLE dbo.Product (Id int NOT NULL); CREATE TABLE dbo.Stock (Id int NOT NULL);");
        await database.ExecuteAsync($"CREATE LOGIN [{login}] WITH PASSWORD = '{password}'; CREATE USER [{login}] FOR LOGIN [{login}]; GRANT VIEW DEFINITION TO [{login}];");
        try
        {
            var task = await AddProjectTaskAsync(fixture, new SqlConnectionStringBuilder(database.ConnectionString) { UserID = login, Password = password }.ConnectionString);
            using var worker = new SchemaPollingWorker(fixture, fixture.Crypto, fixture.Configuration, new RecordingLog());
            var first = await worker.RunNowAsync(task.Id, default);
            await fixture.WaitForAsync(first, r => r.Status == "Published", TimeSpan.FromSeconds(45));
            var tip = await host.TipAsync(HistoryBranch);

            // SQL Server now returns an empty catalog, or part of it, without an error.
            foreach (var change in new[] { "REVOKE VIEW DEFINITION TO", "GRANT SELECT ON dbo.Product TO" })
            {
                await database.ExecuteAsync($"{change} [{login}]");
                var hidden = await worker.RunNowAsync(task.Id, default);
                await fixture.WaitForAsync(hidden, r => r.Status == "Failed", TimeSpan.FromSeconds(45));
                var failed = await fixture.ReadRunAsync(hidden);
                Assert.Equal(1, failed.CaptureAttemptCount); Assert.Contains("VIEW DEFINITION", failed.Error); Assert.False(failed.OutOfBand);
                Assert.Equal(tip, await host.TipAsync(HistoryBranch));
            }
            await database.ExecuteAsync($"GRANT VIEW DEFINITION TO [{login}]");
            var restored = await worker.RunNowAsync(task.Id, default);
            await fixture.WaitForAsync(restored, r => r.Status == "NoChange", TimeSpan.FromSeconds(45));
        }
        finally { await database.ExecuteAsync($"DROP LOGIN [{login}]"); }
    }

    // A task of a project member, with its own database profile and repository credential.
    private static async Task<SchemaPollingTask> AddProjectTaskAsync(PollingFixture fixture, string connectionString)
    {
        var actor = new AppUser { IdentityKey = "test:poll-owner", DisplayName = "Poll owner" }; var project = new Project { Name = "Polling" };
        var scope = "project:" + project.Id;
        var target = new Target { WorkspaceId = scope, Name = "Sample DB", EncryptedConnectionString = "" };
        var profile = new ConnectionProfile { WorkspaceId = scope, TargetId = target.Id, OwnerUserId = actor.Id, Name = "Polling", EncryptedSecret = fixture.Crypto.Encrypt(connectionString), AllowBackgroundUse = true };
        var credential = new RepositoryCredential { WorkspaceId = scope, OwnerUserId = actor.Id, RepositoryUrl = TestGitHost.GitHub, EncryptedSecret = fixture.Crypto.Encrypt(PollToken), AllowBackgroundUse = true };
        var task = new SchemaPollingTask { WorkspaceId = scope, ActorUserId = actor.Id, TargetId = target.Id, Enabled = true, NextDueAtUtc = DateTime.UtcNow.AddHours(1), PollIntervalMinutes = 15,
            RepositoryUrl = TestGitHost.GitHub, Branch = HistoryBranch, RepositoryCredentialId = credential.Id, CreatedBy = "Poll owner",
            ProfileBindingsJson = JsonSerializer.Serialize(new[] { new ProfileBinding(target.Id, profile.Id, profile.Revision, target.Revision) }),
            OptionsJson = JsonSerializer.Serialize(new SchemaPollingOptions(["Table"]).Validate()) };
        await using var db = fixture.CreateDbContext();
        db.AddRange(actor, project, new ProjectMembership { ProjectId = project.Id, UserId = actor.Id, Permissions = WorkspacePermission.All }, target, profile, credential, task);
        await db.SaveChangesAsync();
        return task;
    }

    private sealed class RecordingLog : ILogger<SchemaPollingWorker>
    {
        public ConcurrentQueue<string> Lines { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Lines.Enqueue(formatter(state, exception) + exception);
    }
}
