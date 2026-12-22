using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;
using Xunit;
using Xunit.Abstractions;

namespace SqlDeploy.Api.Tests;

// Reviewed retention on a large synthetic history. The default size keeps the
// suite fast; SQLDEPLOY_TEST_RETENTION_RUNS=5000 gives the measurements in
// docs/qualification/sql-server-2022.md.
public sealed class RetentionScaleTests(ITestOutputHelper output)
{
    private const string Captured = "UPDATE dbo.Orders SET Note = N'captured by a finished run' WHERE Id = 1;\n";
    private const int Kinds = 20;

    private sealed class History
    {
        public Guid Alice, Bob;
        public readonly List<Guid> ClearedRuns = [], KeptRuns = [];
        public readonly HashSet<Guid> KeptReleases = [], KeptSnapshots = [], KeptPlans = [];
        public Guid SomeClearedRun => ClearedRuns[^1];
    }

    [Fact]
    public async Task BatchesFinishQuicklyAndKeepEverythingThatIsProtected()
    {
        var runs = int.TryParse(Environment.GetEnvironmentVariable("SQLDEPLOY_TEST_RETENTION_RUNS"), out var configured) ? configured : 300;
        await using var pipeline = await ReviewedPipeline.StartAsync(pooling: true);
        await pipeline.MemberAsync("Bob", "QueryUser");
        var history = await SeedAsync(pipeline, runs);
        output.WriteLine($"{runs} runs, store {await PagesAsync(pipeline)}");
        var saved = await pipeline.Admin.PutAsJsonAsync("/api/retention", new { rules = new RetentionRules(30, 30, 30, 30, 30) });
        saved.EnsureSuccessStatusCode();
        var revision = (await saved.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("revision").GetString()!;

        // A review that no longer matches is refused and removes nothing.
        var stale = await PreviewAsync(pipeline, revision);
        await pipeline.ChangeAsync(async db => (await db.Deployments.SingleAsync(d => d.Id == history.ClearedRuns[0])).Status = "Failed");
        using (var refused = await ApplyAsync(pipeline, stale)) Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal(0, await pipeline.ReadAsync(db => db.DeploymentScripts.CountAsync(s => s.Sql == "")));
        await pipeline.ChangeAsync(async db => (await db.Deployments.SingleAsync(d => d.Id == history.ClearedRuns[0])).Status = "Succeeded");
        var protectedBefore = await ProtectedAsync(pipeline, history);

        var batches = 0;
        TimeSpan preview = default, apply = default, waited = default;
        bool more;
        do
        {
            var clock = Stopwatch.StartNew();
            var review = await PreviewAsync(pipeline, revision);
            preview = Max(preview, clock.Elapsed);
            clock.Restart();
            var applying = ApplyAsync(pipeline, review);
            // Someone else keeps saving while the batch is applied, like a running deployment.
            do
            {
                var other = Stopwatch.StartNew();
                await pipeline.ChangeAsync(db => { db.AuditEvents.Add(new() { Action = "OtherWriter", ResourceType = "Test", ResourceId = "1" }); return Task.CompletedTask; });
                waited = Max(waited, other.Elapsed);
                await Task.Delay(20);
            } while (!applying.IsCompleted);
            using var applied = await applying;
            Assert.True(applied.IsSuccessStatusCode, await applied.Content.ReadAsStringAsync());
            apply = Max(apply, clock.Elapsed);
            batches++;
            more = review.GetProperty("counts").GetProperty("truncated").GetBoolean();
        } while (more);
        output.WriteLine($"{batches} batches; slowest preview {preview.TotalSeconds:0.00} s, apply {apply.TotalSeconds:0.00} s, other writer waited {waited.TotalSeconds:0.00} s; store {await PagesAsync(pipeline)}");
        // A deployment renews its lease every few seconds and SQLite gives up after 30.
        Assert.True(waited < TimeSpan.FromSeconds(5), $"Another writer was blocked for {waited}.");

        Assert.Equal(protectedBefore, await ProtectedAsync(pipeline, history));
        await pipeline.ReadAsync(async db =>
        {
            Assert.Equal(0, await db.DeploymentScripts.CountAsync(s => history.ClearedRuns.Contains(s.DeploymentId) && s.Sql != ""));
            Assert.Equal(history.ClearedRuns.Count * 3, await db.DeploymentScripts.CountAsync(s => history.ClearedRuns.Contains(s.DeploymentId)));
            Assert.Equal(0, await db.DeploymentLogs.CountAsync(l => history.ClearedRuns.Contains(l.DeploymentId)));
            Assert.Equal(runs, await db.Deployments.CountAsync());
            Assert.Equal(history.KeptSnapshots.Order(), (await db.SchemaSnapshots.Select(s => s.Id).ToArrayAsync()).Order());
            Assert.Equal(history.KeptReleases.Order(), (await db.ReleaseBundles.Select(r => r.Id).ToArrayAsync()).Order());
            Assert.Equal(history.KeptPlans.Order(), (await db.DeploymentPlans.Select(p => p.Id).ToArrayAsync()).Order());
            Assert.Equal(0, await db.QueryHistory.CountAsync(h => h.OwnerUserId == history.Alice));
            Assert.Equal(runs, await db.QueryHistory.CountAsync(h => h.OwnerUserId == history.Bob));
            return true;
        });
    }


    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;
    private static Task<JsonElement> PreviewAsync(ReviewedPipeline pipeline, string revision) => pipeline.PostAsync(pipeline.Admin, "/api/retention/preview", new { revision });
    private static Task<HttpResponseMessage> ApplyAsync(ReviewedPipeline pipeline, JsonElement review) =>
        pipeline.Admin.PostAsJsonAsync($"/api/retention/{review.GetProperty("id").GetGuid()}/apply", new { candidateSha256 = review.GetProperty("candidateSha256").GetString() });

    private static Task<string> PagesAsync(ReviewedPipeline pipeline) => pipeline.ReadAsync(async db =>
    {
        var size = await db.Database.SqlQueryRaw<long>("SELECT page_size AS Value FROM pragma_page_size()").SingleAsync();
        var pages = await db.Database.SqlQueryRaw<long>("SELECT page_count AS Value FROM pragma_page_count()").SingleAsync();
        var free = await db.Database.SqlQueryRaw<long>("SELECT freelist_count AS Value FROM pragma_freelist_count()").SingleAsync();
        return $"{pages * size / 1048576.0:0.0} MiB ({free * size / 1048576.0:0.0} MiB unused)";
    });

    // Everything retention promises to keep, as one comparable value.
    private static Task<string> ProtectedAsync(ReviewedPipeline pipeline, History history) => pipeline.ReadAsync(async db =>
    {
        var text = new StringBuilder();
        foreach (var script in await db.DeploymentScripts.AsNoTracking().Where(s => history.KeptRuns.Contains(s.DeploymentId)).OrderBy(s => s.Id).ToArrayAsync()) text.Append(script.Id).Append(script.Sql);
        text.Append(await db.DeploymentLogs.CountAsync(l => history.KeptRuns.Contains(l.DeploymentId)));
        text.Append('|').Append(await db.ApiSubmissions.CountAsync()).Append('|').Append(await db.GitDeliveries.CountAsync()).Append('|').Append(await db.ValidationEvidence.CountAsync());
        text.Append('|').Append(await db.ReleaseReviewEntries.CountAsync()).Append('|').Append(await db.DeploymentAttempts.CountAsync()).Append('|').Append(await db.DeploymentSteps.CountAsync());
        text.Append('|').Append(await db.DeploymentTargetStatuses.CountAsync()).Append('|').Append(await db.AuditEvents.CountAsync(a => a.Action == "Seeded"));
        return ReleaseService.Hash(text.ToString());
    });

    private static string NewHash() => ReleaseService.Hash(Guid.NewGuid().ToString());

    // One repeating group of runs, releases, plans and snapshots, each with a
    // different reason to be kept, plus ordinary ones that may be removed.
    private static async Task<History> SeedAsync(ReviewedPipeline pipeline, int runs)
    {
        var workspace = pipeline.Workspace;
        var old = DateTime.UtcNow.AddDays(-90);
        var sql = string.Concat(Enumerable.Repeat(Captured, 20));
        var history = new History();
        DriftPolicy policy = null!;
        var targets = Enumerable.Range(0, Kinds).Select(n => new Target { WorkspaceId = workspace, Name = "Target " + n, Environment = n % 2 == 0 ? "dev" : "test" }).ToArray();
        var restricted = new Target { WorkspaceId = workspace, Name = "Restricted", Environment = "prod" };
        await pipeline.ChangeAsync(async db =>
        {
            history.Alice = await db.Users.Where(u => u.DisplayName.Contains("Alice")).Select(u => u.Id).SingleAsync();
            history.Bob = await db.Users.Where(u => u.DisplayName.Contains("Bob")).Select(u => u.Id).SingleAsync();
            db.AddRange(targets); db.Add(restricted);
            // Only Bob may act on prod, so an administrator's batch must leave its history alone.
            var rules = JsonSerializer.Serialize(new PolicyRules(ActionGrants: [new(history.Bob, null, WorkspacePermission.All)]));
            db.Add(new EnvironmentPolicy { WorkspaceId = workspace, Environment = "prod", ContentJson = rules, Revision = ReleaseService.Hash(rules) });
            db.Add(new AuditEvent { WorkspaceId = workspace, Action = "Seeded", ResourceType = "Test", ResourceId = "1" });
        });
        for (var start = 0; start < runs; start += 500)
        {
            var from = start;
            await pipeline.ChangeAsync(db =>
            {
                db.ChangeTracker.AutoDetectChangesEnabled = false;
                for (var n = from; n < Math.Min(from + 500, runs); n++) Add(db, n);
                return Task.CompletedTask;
            });
        }
        return history;

        void Add(AppDbContext db, int n)
        {
            var kind = n % Kinds; var at = old.AddMinutes(n); var target = targets[kind];
            ReleaseBundle Release(string content = "{}", Guid? parent = null) { var release = new ReleaseBundle { WorkspaceId = workspace, CreatedAtUtc = at, Name = "Release", Sha256 = NewHash(), ContentJson = content, ParentReleaseId = parent }; db.Add(release); return release; }
            DeploymentPlan Plan(ReleaseBundle release, string environment)
            {
                var content = JsonSerializer.Serialize(new PlanDocument(1, release.Id, release.Sha256, DeployMode.Apply, null, ["0001"], [], [new(target.Id, new("server", "database"), [], "", [], Environment: environment)], [], []));
                var plan = new DeploymentPlan { WorkspaceId = workspace, CreatedAtUtc = at, ReleaseId = release.Id, ContentJson = content, Sha256 = ReleaseService.Hash(content) };
                db.Add(plan); return plan;
            }

            var used = Release(JsonSerializer.Serialize(new { sql = sql[..800] })); history.KeptReleases.Add(used.Id);
            var reviewed = Plan(used, kind == 7 ? "prod" : target.Environment); history.KeptPlans.Add(reviewed.Id);
            var run = new Deployment { WorkspaceId = workspace, CreatedAt = at, ReleaseId = used.Id, PlanId = kind == 9 ? null : reviewed.Id, TargetIds = kind == 6 ? [target.Id, Guid.NewGuid()] : [target.Id],
                Status = kind switch { 0 => "Failed", 1 => "NeedsReconciliation", 2 => "PendingApproval", 3 => "RolledBack", 10 => "Rejected", 11 => "Cancelled", _ => "Succeeded" } };
            db.Add(run);
            // Without its run the plan of kind 9 is unused and goes; its release stays in use by the run.
            if (kind == 9) history.KeptPlans.Remove(reviewed.Id);
            // 4 and 5 look finished but still have running or unreconciled work, 6 lost a target, 7 was
            // reviewed for a restricted environment and 8 also reached a restricted target.
            (kind is 0 or 1 or 2 or 4 or 5 or 6 or 7 or 8 ? history.KeptRuns : history.ClearedRuns).Add(run.Id);
            if (kind == 4) db.Add(new DeploymentAttempt { DeploymentId = run.Id, State = "Running", StartedAtUtc = at });
            if (kind == 5) db.Add(new DeploymentStep { DeploymentId = run.Id, TargetId = target.Id, State = "NeedsReconciliation", StartedAtUtc = at });
            db.Add(new DeploymentTargetStatus { DeploymentId = run.Id, TargetId = target.Id, Status = "Succeeded" });
            if (kind == 8) db.Add(new DeploymentTargetStatus { DeploymentId = run.Id, TargetId = restricted.Id, Status = "Succeeded" });
            for (var i = 0; i < 3; i++) db.Add(new DeploymentScript { DeploymentId = run.Id, TargetId = target.Id, Version = "000" + i, Sql = sql, CapturedAt = at });
            for (var i = 0; i < 10; i++) db.Add(new DeploymentLog { DeploymentId = run.Id, TargetId = target.Id, Timestamp = at.AddSeconds(i), Message = $"Applied batch {i} of the synthetic migration." });
            foreach (var owner in new[] { history.Alice, history.Bob }) db.Add(new QueryHistoryEntry { WorkspaceId = workspace, OwnerUserId = owner, Sql = "SELECT 1", ExecutedAtUtc = at });

            var release = Release();
            switch (kind)
            {
                case 0: db.Add(new ApiSubmission { WorkspaceId = workspace, ActorUserId = history.Bob, Operation = "release", Key = "key-" + n, ResourceId = release.Id }); break;
                case 1: Prefer(history.Bob, "child-", Release(parent: release.Id).Id.ToString("N").ToUpperInvariant()); break;
                case 2: db.Add(new RolloutTemplate { WorkspaceId = workspace, Name = "Template " + n, DefinitionJson = $"{{\"hash\":\"{release.Sha256.ToUpperInvariant()}\"}}" }); break;
                case 3: db.Add(new ValidationEvidence { DeploymentId = run.Id, ReleaseId = release.Id, PlanId = reviewed.Id, TargetId = target.Id }); break;
                case 4: db.Add(new ReleaseReviewEntry { WorkspaceId = workspace, DeploymentId = run.Id, ReleaseId = release.Id, ClientMutationId = Guid.NewGuid(), AuthorUserId = history.Bob }); break;
                case 5: Prefer(history.Alice, "base-", Release($"{{\"base\":\"{release.Id}\"}}").Id.ToString()); break;
                case 6: db.Add(new ReleaseReviewEntry { WorkspaceId = workspace, DeploymentId = run.Id, ClientMutationId = Guid.NewGuid(), AuthorUserId = history.Bob }); break;
                case 7: db.Add(new GitDelivery { WorkspaceId = workspace, ActorUserId = history.Bob, EncryptedFilesJson = "pending", CreatedAtUtc = at }); break;
            }
            if (kind <= 5) history.KeptReleases.Add(release.Id);
            if (kind == 12) history.KeptPlans.Add(Submitted(Plan(used, "dev")).Id);
            // A release that only a personal preference names.
            void Prefer(Guid user, string key, string id) { history.KeptReleases.Add(Guid.Parse(id)); db.Add(new UserPreference { UserId = user, Key = key + n, Json = $"{{\"release\":\"{id}\"}}" }); }
            DeploymentPlan Submitted(DeploymentPlan plan) { db.Add(new ApiSubmission { WorkspaceId = workspace, ActorUserId = history.Alice, Operation = "plan", Key = "plan-" + n, ResourceId = plan.Id }); return plan; }

            if (n % 2 != 0) return;
            var snapshot = new SchemaSnapshot { WorkspaceId = workspace, SourceTargetId = kind == 6 ? restricted.Id : target.Id, SourceEnvironment = kind switch { 4 => "prod", 6 => null, _ => target.Environment }, CreatedAt = at, Content = new string('x', 20000) };
            db.Add(snapshot);
            switch (kind)
            {
                case 0: db.Add(policy = new DriftPolicy { WorkspaceId = workspace, Name = "Policy " + n, BaselineSnapshotId = snapshot.Id }); break;
                case 2: db.Add(new DriftObservation { WorkspaceId = workspace, PolicyId = policy.Id, BaselineSnapshotId = snapshot.Id, TargetId = target.Id, CreatedAtUtc = at }); break;
                case 8: db.Add(new UserPreference { UserId = history.Bob, Key = "compare-" + n, Json = $"{{\"left\":\"{snapshot.Id:N}\"}}" }); break;
            }
            if (kind <= 8) history.KeptSnapshots.Add(snapshot.Id);
        }
    }

    [Fact]
    public void ReferencesAreFoundInEveryFormAndOnlyWhenComplete()
    {
        Guid dashed = Guid.NewGuid(), plain = Guid.NewGuid(), upper = Guid.NewGuid(), embedded = Guid.NewGuid(), cut = Guid.NewGuid();
        string used = NewHash(), unused = NewHash();
        string[] references = [$"{{\"a\":\"{dashed}\"}}", plain.ToString("N"), $"x{upper.ToString().ToUpperInvariant()}y", $"abc{embedded:N}def", cut.ToString()[..35], $"sha256:{used.ToUpperInvariant()}", unused[..63], ""];

        var found = RetentionService.Mentioned(references, [dashed, plain, upper, embedded, cut], [used, unused, ""]);

        Assert.Equal(new[] { dashed, plain, upper, embedded }.Select(id => id.ToString()).Append(used).Order(), found.Order());
    }
}
