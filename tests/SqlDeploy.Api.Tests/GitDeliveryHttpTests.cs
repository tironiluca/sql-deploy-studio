using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SqlDeploy.Api.Controllers;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

// Pinned imports and review branches through the HTTP API, against a Git host that
// speaks HTTPS, checks tokens and can fail at any step (issue #23).
[Collection("SchemaPollingEnvironment")]
public sealed class GitDeliveryHttpTests
{
    private const string Token = "ghp_syntheticDeliveryToken0123456789";
    private const string Sql = "-- +migrate Up\nCREATE TABLE dbo.Café (Id int NOT NULL);\n-- +migrate Down\nDROP TABLE dbo.Café;\n";

    [Theory]
    [InlineData(TestGitHost.GitHub)]
    [InlineData(TestGitHost.AzureDevOps)]
    public async Task AReviewIsPublishedOnceAsADraftAndNothingIsMerged(string repository)
    {
        await using var fixture = await Fixture.StartAsync(repository);
        var main = await fixture.Host.TipAsync(TestGitHost.Main);
        var delivery = await fixture.PrepareAsync();
        var published = await Ok(await fixture.PublishAsync(delivery));
        Assert.Equal("Published", published.GetProperty("status").GetString());

        // The same request again reports the same delivery.
        var again = await Ok(await fixture.PublishAsync(delivery));
        Assert.Equal(published.ToString(), again.ToString());
        await fixture.AssertPublishedAsync(delivery, published, main!);
        // Only looking for and creating the pull request. Nothing approves or merges it.
        Assert.Equal(["GET", "POST"], fixture.Host.Requests.Where(r => r.Path.Contains("/pull", StringComparison.Ordinal)).Select(r => r.Method));
    }

    public static TheoryData<string> Interruptions => ["fetch refused", "push refused", "push accepted, answer lost", "pull request refused",
        "pull request created, answer lost", "sign-in page instead of JSON", "JSON of another shape", "created without a link"];

    [Theory]
    [MemberData(nameof(Interruptions))]
    public async Task AnInterruptedDeliveryCanBeRetriedAndPublishesTheSameCommitOnce(string interruption)
    {
        await using var fixture = await Fixture.StartAsync();
        var main = await fixture.Host.TipAsync(TestGitHost.Main);
        var delivery = await fixture.PrepareAsync();
        fixture.Interrupt(interruption);

        var failed = await fixture.PublishAsync(delivery);
        Assert.Equal(HttpStatusCode.BadRequest, failed.StatusCode);
        Assert.DoesNotContain(Token, await failed.Content.ReadAsStringAsync());
        Assert.Equal("RetryRequired", await fixture.StatusAsync(delivery));

        fixture.Host.Before = null; fixture.Host.LoseAnswer = null;
        var published = await Ok(await fixture.PublishAsync(delivery));
        await fixture.AssertPublishedAsync(delivery, published, main!);
    }

    [Fact]
    public async Task OneOfTwoRequestsPublishesAndAnAbandonedAttemptCanBeTakenOver()
    {
        await using var fixture = await Fixture.StartAsync();
        var main = await fixture.Host.TipAsync(TestGitHost.Main);
        var delivery = await fixture.PrepareAsync();
        var fetching = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proceed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Only the first attempt is held, at its first request to the Git host.
        fixture.Host.Before = async _ => { if (fetching.TrySetResult()) await proceed.Task; return false; };
        var first = fixture.PublishAsync(delivery);
        await fetching.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(HttpStatusCode.Conflict, (await fixture.PublishAsync(delivery)).StatusCode);

        // The first process stops here. After five minutes another attempt takes the delivery over.
        // It finishes before the first one wakes up: an attempt ends after two minutes, so two never push at once.
        await using (var db = fixture.Database.CreateDbContext())
            await db.GitDeliveries.ExecuteUpdateAsync(s => s.SetProperty(d => d.UpdatedAtUtc, DateTime.UtcNow.AddMinutes(-6)));
        JsonElement published;
        try { published = await Ok(await fixture.PublishAsync(delivery)); }
        finally { proceed.SetResult(); }
        // The late first attempt pushes the same commit, but it no longer owns the record.
        await Refused(first, "delivery claim changed");
        await fixture.AssertPublishedAsync(delivery, published, main!);
    }

    // An interrupted attempt can be retried at once, while the Git host is still handling its last request.
    // The retry has then seen no branch, or no pull request, when the host creates the earlier one.
    [Theory]
    [InlineData("/git-receive-pack")]
    [InlineData("/pulls")]
    public async Task ARetryUsesWhatTheHostStillCreatesForTheInterruptedAttempt(string step)
    {
        await using var fixture = await Fixture.StartAsync();
        var main = await fixture.Host.TipAsync(TestGitHost.Main);
        var delivery = await fixture.PrepareAsync();
        static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource[] reached = [Signal(), Signal()], proceed = [Signal(), Signal()];
        var created = Signal(); var arrivals = 0;
        bool Creates(HttpContext context) => context.Request.Method == "POST" && context.Request.Path.Value!.EndsWith(step, StringComparison.Ordinal);
        fixture.Host.Before = async context =>
        {
            if (!Creates(context)) return false;
            var attempt = Interlocked.Increment(ref arrivals) - 1;
            if (attempt < 2) { reached[attempt].SetResult(); await proceed[attempt].Task; }
            return false;
        };
        fixture.Host.LoseAnswer = context => Creates(context) && created.TrySetResult();
        var wait = TimeSpan.FromSeconds(30);

        using var interrupt = new CancellationTokenSource();
        var first = fixture.Admin.PostAsJsonAsync($"/api/git-releases/reviews/{delivery.GetProperty("id").GetGuid()}/publish", new { fingerprint = delivery.GetProperty("fingerprint").GetString() }, interrupt.Token);
        await reached[0].Task.WaitAsync(wait);
        await interrupt.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first);
        for (var started = DateTime.UtcNow; await fixture.StatusAsync(delivery) != "RetryRequired"; await Task.Delay(50)) Assert.True(DateTime.UtcNow - started < wait, "The interrupted attempt did not end.");

        var retry = fixture.PublishAsync(delivery);
        await reached[1].Task.WaitAsync(wait);
        proceed[0].SetResult();
        await created.Task.WaitAsync(wait);
        proceed[1].SetResult();
        await fixture.AssertPublishedAsync(delivery, await Ok(await retry), main!);
    }

    [Fact]
    public async Task ARetryKeepsTheFrozenSqlAndBaseAfterEverythingElseChanged()
    {
        await using var fixture = await Fixture.StartAsync();
        var main = await fixture.Host.TipAsync(TestGitHost.Main);
        var delivery = await fixture.PrepareAsync();
        // Pushed, but the answer was lost. Then a colleague advances main and the draft changes here.
        fixture.Interrupt("push accepted, answer lost");
        Assert.Equal(HttpStatusCode.BadRequest, (await fixture.PublishAsync(delivery)).StatusCode);
        var pushed = await fixture.Host.TipAsync(delivery.GetProperty("reviewBranch").GetString()!);
        fixture.Host.LoseAnswer = null;
        var advanced = await fixture.Host.CommitAsync("Unrelated work", ("other.txt", "later"));
        await Ok(await fixture.Admin.PutAsJsonAsync("/api/migrations/0001_cafe.sql", new UpdateMigrationRequest(Sql + "-- edited\n", await fixture.RevisionAsync("0001_cafe.sql"))));

        var published = await Ok(await fixture.PublishAsync(delivery));
        Assert.Equal(pushed, published.GetProperty("commitSha").GetString());
        await fixture.AssertPublishedAsync(delivery, published, main!);
        Assert.Equal(advanced, await fixture.Host.TipAsync(TestGitHost.Main));
    }

    [Fact]
    public async Task ConflictingBranchesAndOutdatedReviewsAreRefusedWithoutChangingTheRepository()
    {
        await using var fixture = await Fixture.StartAsync();
        var delivery = await fixture.PrepareAsync();
        var review = delivery.GetProperty("reviewBranch").GetString()!;

        // Someone else's commit is on the review branch.
        var foreign = await fixture.Host.CommitAsync(review, "Not ours", ("note.txt", "keep"));
        await Refused(fixture.PublishAsync(delivery), "will not be overwritten");
        Assert.Equal(foreign, await fixture.Host.TipAsync(review));
        await fixture.Host.ServerAsync("update-ref", "-d", "refs/heads/" + review);

        // The target branch moved before the first push.
        await fixture.Host.CommitAsync("Moved", ("other.txt", "later"));
        await Refused(fixture.PublishAsync(delivery), "target branch moved");
        Assert.Null(await fixture.Host.TipAsync(review));

        // The reviewer's fingerprint does not match, or the file changed since it was chosen.
        Assert.Equal(HttpStatusCode.Conflict, (await fixture.Admin.PostAsJsonAsync($"/api/git-releases/reviews/{delivery.GetProperty("id").GetGuid()}/publish", new { fingerprint = new string('0', 64) })).StatusCode);
        var outdated = await fixture.Admin.PostAsJsonAsync("/api/git-releases/reviews", new GitReleasesController.PrepareRequest(fixture.Credential,
            (await fixture.Host.TipAsync(TestGitHost.Main))!, TestGitHost.Main, "Outdated", [new("0001_cafe.sql", "older-revision")]));
        Assert.Equal(HttpStatusCode.Conflict, outdated.StatusCode);
        Assert.Empty(fixture.Host.PullRequests);
    }

    [Fact]
    public async Task OnlyAnAuthorizedPersonWithAnUnchangedCredentialCanPublish()
    {
        await using var fixture = await Fixture.StartAsync();
        var delivery = await fixture.PrepareAsync();
        var review = delivery.GetProperty("reviewBranch").GetString()!;

        // Bob can deploy but may not manage connections. As an administrator he can, but Alice's delivery is hers.
        var bob = await fixture.MemberAsync("Bob", "Deployer");
        Assert.Equal(HttpStatusCode.Forbidden, (await fixture.PublishAsync(delivery, bob)).StatusCode);
        await fixture.MemberAsync("Bob", "Administrator");
        Assert.Equal(HttpStatusCode.NotFound, (await fixture.PublishAsync(delivery, bob)).StatusCode);
        Assert.Empty((await Ok(await bob.GetAsync("/api/git-releases/reviews"))).EnumerateArray());
        var borrowed = await bob.PostAsJsonAsync("/api/git-releases/import", new { credentialId = fixture.Credential, commit = await fixture.Host.TipAsync(TestGitHost.Main) });
        Assert.Equal(HttpStatusCode.Forbidden, borrowed.StatusCode);

        // The token can read but not push, then push but not open a pull request.
        fixture.Host.Tokens[Token] = new(Write: false);
        await Refused(fixture.PublishAsync(delivery), "403");
        Assert.Null(await fixture.Host.TipAsync(review));
        fixture.Host.Tokens[Token] = new(PullRequests: false);
        await Refused(fixture.PublishAsync(delivery), "HTTP 403");
        Assert.NotNull(await fixture.Host.TipAsync(review));
        await fixture.Host.ServerAsync("update-ref", "-d", "refs/heads/" + review);
        fixture.Host.Tokens[Token] = new();

        // The credential is disabled while the base commit is being fetched, so the push does not happen.
        fixture.Host.Before = async context =>
        {
            if (!context.Request.Path.Value!.EndsWith("/git-upload-pack", StringComparison.Ordinal)) return false;
            await using var db = fixture.Database.CreateDbContext();
            await db.RepositoryCredentials.ExecuteUpdateAsync(s => s.SetProperty(c => c.Disabled, true));
            return false;
        };
        Assert.Equal(HttpStatusCode.Forbidden, (await fixture.PublishAsync(delivery)).StatusCode);
        Assert.Equal("RetryRequired", await fixture.StatusAsync(delivery));
        Assert.Null(await fixture.Host.TipAsync(review));
        fixture.Host.Before = null;
        Assert.Equal(HttpStatusCode.Forbidden, (await fixture.PublishAsync(delivery)).StatusCode);

        // A replaced token needs a new review.
        await Ok(await fixture.Admin.PutAsJsonAsync("/api/workspace/repository-credentials", new { id = fixture.Credential, repositoryUrl = fixture.Repository, personalAccessToken = "another-token", isService = false, revision = await fixture.CredentialRevisionAsync() }));
        await Refused(fixture.PublishAsync(delivery), "Prepare a new reviewed delivery");
        Assert.Empty(fixture.Host.PullRequests);
    }

    [Fact]
    public async Task APinnedImportIsFrozenWhateverHappensToTheBranch()
    {
        await using var fixture = await Fixture.StartAsync();
        fixture.Host.Tokens[Token] = new(Write: false, PullRequests: false);
        var pinned = await fixture.Host.CommitAsync("Release 1", ("migrations/0001_cafe.sql", Sql), ("release.json", Manifest(Sql)));
        var release = await Ok(await fixture.ImportAsync(pinned));
        Assert.Equal($"git:{TestGitHost.GitHub}@{pinned}#release.json", release.GetProperty("sourceRevision").GetString());

        // The branch is rewritten, then removed. The commit still gives the same artifact.
        const string other = "-- +migrate Up\nDROP TABLE dbo.Everything;\n-- +migrate Down\n";
        var later = await fixture.Host.CommitAsync("Release 2", ("migrations/0001_cafe.sql", other), ("release.json", Manifest(other)));
        await fixture.Host.CommitAsync("other", "Elsewhere");
        await fixture.Host.ServerAsync("update-ref", "-d", "refs/heads/" + TestGitHost.Main);
        var again = await Ok(await fixture.ImportAsync(pinned));
        Assert.Equal(release.GetProperty("sha256").GetString(), again.GetProperty("sha256").GetString());
        Assert.NotEqual(release.GetProperty("sha256").GetString(), (await Ok(await fixture.ImportAsync(later))).GetProperty("sha256").GetString());

        await using var db = fixture.Database.CreateDbContext();
        var stored = await db.ReleaseBundles.AsNoTracking().SingleAsync(r => r.Id == release.GetProperty("id").GetGuid());
        Assert.Equal(Sql.Split("-- +migrate Up\n")[1].Split("-- +migrate Down")[0].Trim(), Assert.Single(ReleaseService.Read(stored).Migrations).Migration.UpSql.Trim());
        // An import starts nothing and leaves the workspace scripts alone.
        Assert.Empty(await db.Deployments.ToListAsync());
        Assert.Empty((await Ok(await fixture.Admin.GetAsync("/api/migrations"))).EnumerateArray());
        Assert.DoesNotContain(fixture.Host.Requests, r => r.Path.Contains("receive-pack", StringComparison.Ordinal) || r.Path.Contains("/pull", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RefusedImportsSayWhyAndTheTokenNeverLeavesTheRequest()
    {
        await using var fixture = await Fixture.StartAsync();
        var pinned = await fixture.Host.CommitAsync("Release", ("migrations/0001_cafe.sql", Sql + "-- changed after hashing\n"), ("release.json", Manifest(Sql)));
        await Refused(fixture.ImportAsync(pinned), "hash does not match");
        await Refused(fixture.ImportAsync(TestGitHost.Main), "Pin a full");
        await Refused(fixture.ImportAsync(pinned[..12]), "Pin a full");
        await Refused(fixture.ImportAsync(new string('a', 40)), "Git fetch failed");
        await Refused(fixture.ImportAsync(pinned, "missing.json"), "regular Git blobs");

        // A redirect is refused, so the token is never sent to another host.
        fixture.Host.Before = context => Task.FromResult(Redirect(context));
        await Refused(fixture.ImportAsync(pinned), "Git fetch failed");
        Assert.DoesNotContain(fixture.Host.Requests, r => r.Host == "elsewhere.example");
        fixture.Host.Before = null;

        // The host revoked the token and repeats the header it received.
        fixture.Host.Tokens.Clear();
        await Refused(fixture.ImportAsync(pinned), "Git fetch failed");
        var delivery = await fixture.PrepareAsync("0002_other.sql");
        await Refused(fixture.PublishAsync(delivery), "Git fetch failed");
        await fixture.AssertNoTokenStoredAsync();
    }

    // Looks at every column of every table, as text.
    internal static async Task<string[]> TablesContainingAsync(AppDbContext db, string value)
    {
        var connection = db.Database.GetDbConnection(); await connection.OpenAsync();
        var tables = new List<string>(); var found = new List<string>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT name FROM sqlite_master WHERE type='table'";
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) tables.Add(reader.GetString(0));
        }
        foreach (var table in tables)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"SELECT * FROM \"{table}\"";
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                if (Enumerable.Range(0, reader.FieldCount).Any(i => (reader.GetValue(i) is byte[] bytes ? Encoding.UTF8.GetString(bytes) : reader.GetValue(i).ToString()!).Contains(value, StringComparison.Ordinal))) { found.Add(table); break; }
        }
        return [.. found];
    }

    internal static bool Redirect(HttpContext context)
    {
        if (context.Request.Host.Host == "elsewhere.example") return false;
        context.Response.Redirect("https://elsewhere.example" + context.Request.Path + context.Request.QueryString);
        return true;
    }

    private static string Manifest(string sql) => JsonSerializer.Serialize(new GitReleaseManifest(1, [new("migrations/0001_cafe.sql", ReleaseService.Hash(sql))], new("Café release")));

    private static async Task Refused(Task<HttpResponseMessage> request, string reason)
    {
        var response = await request; var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{(int)response.StatusCode}: {body[..Math.Min(body.Length, 800)]}");
        Assert.Contains(reason, body, StringComparison.OrdinalIgnoreCase);
        AssertNoToken(body);
    }

    private static void AssertNoToken(string text)
    {
        Assert.DoesNotContain(Token, text);
        Assert.DoesNotContain(Convert.ToBase64String(Encoding.UTF8.GetBytes(":" + Token)), text);
    }

    private static async Task<JsonElement> Ok(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {body[..Math.Min(body.Length, 1500)]}");
        return body.Length == 0 ? default : JsonSerializer.Deserialize<JsonElement>(body);
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly WorkClaimTests.Store database = new();
        private readonly TempFolder content = new();
        private WebApplication app = null!;
        private readonly Dictionary<string, HttpClient> clients = new(StringComparer.Ordinal);
        private Uri address = null!;
        private string workspace = "";

        public TestGitHost Host { get; private set; } = null!;
        public WorkClaimTests.Store Database => database;
        public string Repository { get; private init; } = "";
        public Guid Credential { get; private set; }
        public HttpClient Admin => As("Alice");

        public static async Task<Fixture> StartAsync(string repository = TestGitHost.GitHub)
        {
            var fixture = new Fixture { Repository = repository, Host = await TestGitHost.StartAsync() };
            fixture.Host.Tokens[Token] = new();
            fixture.app = await WorkspaceHttpTests.StartApp(fixture.database, fixture.content, TestAppDb.NewCrypto(),
                configure: services => services.AddSingleton<IHttpClientFactory>(fixture.Host));
            fixture.address = new Uri(fixture.app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
            var project = await Ok(await fixture.Admin.PostAsJsonAsync("/api/workspace/projects", new { name = "Delivery" }));
            fixture.workspace = project.GetProperty("workspaceId").GetString()!;
            foreach (var client in fixture.clients.Values) client.Dispose();
            fixture.clients.Clear();
            fixture.Credential = await fixture.CredentialAsync(fixture.Admin, Token);
            return fixture;
        }

        public HttpClient As(string user)
        {
            if (clients.TryGetValue(user, out var existing)) return existing;
            var client = new HttpClient { BaseAddress = address };
            client.DefaultRequestHeaders.Add("X-Test-User", user);
            if (workspace.Length > 0) client.DefaultRequestHeaders.Add("X-SqlDeploy-Workspace", workspace);
            return clients[user] = client;
        }

        public async Task<Guid> CredentialAsync(HttpClient owner, string token, bool service = false) =>
            (await Ok(await owner.PutAsJsonAsync("/api/workspace/repository-credentials",
                new { repositoryUrl = Repository, personalAccessToken = token, isService = service }))).GetProperty("id").GetGuid();

        public async Task<string> CredentialRevisionAsync() =>
            (await Ok(await Admin.GetAsync("/api/workspace/repository-credentials"))).EnumerateArray().Single(c => c.GetProperty("id").GetGuid() == Credential).GetProperty("revision").GetString()!;

        public async Task<JsonElement> PrepareAsync(string file = "0001_cafe.sql", string? commit = null)
        {
            await Ok(await Admin.PostAsJsonAsync("/api/migrations", new SaveMigrationRequest(file, Sql)));
            return await Ok(await Admin.PostAsJsonAsync("/api/git-releases/reviews", new GitReleasesController.PrepareRequest(Credential,
                commit ?? (await Host.TipAsync(TestGitHost.Main))!, TestGitHost.Main, "Add the café table", [new(file, await RevisionAsync(file))])));
        }

        public async Task<string> RevisionAsync(string file)
        {
            return (await Ok(await Admin.GetAsync("/api/migrations/" + file))).GetProperty("revision").GetString()!;
        }

        public Task<HttpResponseMessage> ImportAsync(string commit, string manifest = "release.json") =>
            Admin.PostAsJsonAsync("/api/git-releases/import", new GitReleasesController.ImportRequest(Credential, commit, manifest));

        public async Task<HttpClient> MemberAsync(string user, string role)
        {
            using (var signIn = new HttpClient { BaseAddress = address })
            {
                signIn.DefaultRequestHeaders.Add("X-Test-User", user);
                await signIn.GetAsync("/api/workspace/session");
            }
            await Ok(await Admin.PutAsJsonAsync("/api/workspace/members", new { userName = user, role }));
            return As(user);
        }

        public async Task AssertNoTokenStoredAsync()
        {
            await using var db = database.CreateDbContext();
            Assert.Contains("GitDeliveries", await TablesContainingAsync(db, ""));
            foreach (var token in new[] { Token, Convert.ToBase64String(Encoding.UTF8.GetBytes(":" + Token)) }) Assert.Empty(await TablesContainingAsync(db, token));
        }

        public Task<HttpResponseMessage> PublishAsync(JsonElement delivery, HttpClient? client = null) =>
            (client ?? Admin).PostAsJsonAsync($"/api/git-releases/reviews/{delivery.GetProperty("id").GetGuid()}/publish", new { fingerprint = delivery.GetProperty("fingerprint").GetString() });

        public async Task<string> StatusAsync(JsonElement delivery)
        {
            var reviews = await Ok(await Admin.GetAsync("/api/git-releases/reviews"));
            return reviews.EnumerateArray().Single(r => r.GetProperty("id").GetGuid() == delivery.GetProperty("id").GetGuid()).GetProperty("status").GetString()!;
        }

        public void Interrupt(string interruption)
        {
            bool Pull(HttpContext context, string method) => context.Request.Method == method && context.Request.Path.Value!.Contains("/pull", StringComparison.Ordinal);
            bool Git(HttpContext context, string service) => context.Request.Path.Value!.EndsWith(service, StringComparison.Ordinal);
            Func<HttpContext, Task<bool>> Answer(Func<HttpContext, bool> when, int status, string type = "text/plain", string body = "") => async context =>
            {
                if (!when(context)) return false;
                context.Response.StatusCode = status; context.Response.ContentType = type; await context.Response.WriteAsync(body); return true;
            };
            switch (interruption)
            {
                case "fetch refused": Host.Before = Answer(c => Git(c, "/git-upload-pack"), 503); break;
                case "push refused": Host.Before = Answer(c => Git(c, "/git-receive-pack"), 503); break;
                case "push accepted, answer lost": Host.LoseAnswer = c => Git(c, "/git-receive-pack"); break;
                case "pull request refused": Host.Before = Answer(c => Pull(c, "POST"), 500, body: "Refused for " + Token); break;
                case "pull request created, answer lost": Host.LoseAnswer = c => Pull(c, "POST"); break;
                // Azure DevOps answers a token it does not accept with 203 and its sign-in page.
                case "sign-in page instead of JSON": Host.Before = Answer(c => Pull(c, "GET"), 203, "text/html; charset=utf-8", "<html>Sign in</html>"); break;
                case "JSON of another shape": Host.Before = Answer(c => Pull(c, "GET"), 200, "application/json", "{\"message\":\"Maintenance\"}"); break;
                case "created without a link": Host.Before = Answer(c => Pull(c, "POST"), 201, "application/json", "{\"id\":1}"); break;
                default: throw new ArgumentOutOfRangeException(nameof(interruption));
            }
        }

        public async Task AssertPublishedAsync(JsonElement delivery, JsonElement published, string baseCommit)
        {
            var branch = delivery.GetProperty("reviewBranch").GetString()!; var commit = published.GetProperty("commitSha").GetString()!;
            Assert.Equal("Published", await StatusAsync(delivery));
            Assert.Equal(commit, await Host.TipAsync(branch));
            Assert.Equal(baseCommit, (await Host.ServerAsync("rev-parse", commit + "^")).Trim());
            Assert.Equal(Sql, await Host.ServerAsync("show", commit + ":migrations/0001_cafe.sql"));
            Assert.Equal([TestGitHost.Main, branch], (await Host.ServerAsync("for-each-ref", "--format=%(refname:lstrip=2)", "refs/heads")).Split('\n', StringSplitOptions.RemoveEmptyEntries));
            var pull = Assert.Single(Host.PullRequests);
            Assert.Equal((branch, TestGitHost.Main, "Add the café table", true), (pull.Head, pull.Base, pull.Title, pull.Draft));
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var client in clients.Values) client.Dispose();
            await app.StopAsync(); await app.DisposeAsync(); await Host.DisposeAsync(); content.Dispose(); database.Dispose();
        }
    }
}
