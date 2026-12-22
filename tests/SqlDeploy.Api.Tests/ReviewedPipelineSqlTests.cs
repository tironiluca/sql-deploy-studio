using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Controllers;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;
using SqlDatabase = SqlDeploy.Api.Tests.MigrationIntegritySqlTests.Database;

namespace SqlDeploy.Api.Tests;

// Reviewed releases from request to result on SQL Server: what was approved is what
// runs, and nothing runs when the reviewed inputs, policy or gates say otherwise.
public sealed class ReviewedPipelineSqlTests
{
    private const string CreateReviewed = "CREATE TABLE dbo.Reviewed(Id int NOT NULL); INSERT INTO dbo.Reviewed VALUES (1);";
    private static readonly ReleaseAssertion Passes = new("reviewed-row", "Post", "SELECT COUNT(*) FROM dbo.Reviewed", "Scalar", "Int", "Equal", "1");

    private static async Task<bool> HasTableAsync(SqlDatabase database, string table) =>
        await database.ScalarAsync($"SELECT COUNT(*) FROM sys.tables WHERE name = '{table}'") == 1;
    // No migration SQL and no recorded history.
    private static async Task AssertUntouchedAsync(SqlDatabase database) =>
        Assert.Equal(0, await database.ScalarAsync("SELECT COUNT(*) FROM sys.tables WHERE name NOT LIKE '[_][_]%'")
            + (await HasTableAsync(database, "__schema_migrations") ? await database.ScalarAsync("SELECT COUNT(*) FROM dbo.__schema_migrations") : 0));

    // ---- Immutable releases (F12-F14, F23) ----

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task AnApprovedReleaseRunsItsFrozenSqlInEveryStageAfterTheDraftChangesAndDisappears()
    {
        await using var pipeline = await ReviewedPipeline.StartAsync();
        var (firstId, first) = await pipeline.TargetAsync("First");
        var (secondId, second) = await pipeline.TargetAsync("Second");
        await pipeline.MigrationAsync("0001_reviewed.sql", CreateReviewed, "DROP TABLE dbo.Reviewed;");
        var release = await pipeline.ReleaseAsync("Reviewed");
        var stages = (await pipeline.PostAsync(pipeline.Admin, "/api/pipelines", new CreatePipelineRequest("Two stages", DeployMode.Apply, null, null,
            [new("First", [firstId]), new("Second", [secondId])], ReleaseId: release.GetProperty("id").GetGuid())))
            .GetProperty("stageDeploymentIds").EnumerateArray().Select(id => id.GetGuid()).ToArray();

        await pipeline.ApproveAsync(stages[0]);
        var draft = await pipeline.Admin.GetFromJsonAsync<JsonElement>("/api/migrations/0001_reviewed.sql");
        var edited = await pipeline.Admin.PutAsJsonAsync("/api/migrations/0001_reviewed.sql",
            new UpdateMigrationRequest("-- +migrate Up\nCREATE TABLE dbo.Unreviewed(Id int);\n-- +migrate Down\nDROP TABLE dbo.Unreviewed;", draft.GetProperty("revision").GetString()!));
        edited.EnsureSuccessStatusCode();
        await pipeline.StartWorkerAsync();
        Assert.Equal("Succeeded", await pipeline.FinishAsync(stages[0]));

        // The draft disappears before the second stage is even approved.
        var changed = await pipeline.Admin.GetFromJsonAsync<JsonElement>("/api/migrations/0001_reviewed.sql");
        (await pipeline.Admin.DeleteAsync("/api/migrations/0001_reviewed.sql?revision=" + changed.GetProperty("revision").GetString())).EnsureSuccessStatusCode();
        var preview = await pipeline.Admin.GetFromJsonAsync<JsonElement>($"/api/deployments/{stages[1]}/preview");
        Assert.Contains("dbo.Reviewed", Assert.Single(preview.GetProperty("migrations").EnumerateArray()).GetProperty("sql").GetString());
        await pipeline.ApproveAsync(stages[1]);
        Assert.Equal("Succeeded", await pipeline.FinishAsync(stages[1]));

        foreach (var database in new[] { first, second })
        {
            Assert.Equal(1, await database.ScalarAsync("SELECT COUNT(*) FROM dbo.Reviewed"));
            Assert.False(await HasTableAsync(database, "Unreviewed"));
            Assert.Equal(1, await database.ScalarAsync("SELECT COUNT(*) FROM dbo.__schema_migration_steps WHERE state = 'Committed'"));
        }

        // Both stages, their receipts and their evidence name one artifact.
        var evidence = await Task.WhenAll(stages.Select(pipeline.EvidenceAsync));
        var hash = release.GetProperty("sha256").GetString();
        Assert.All(evidence, item =>
        {
            Assert.Equal(hash, item.GetProperty("deployment").GetProperty("releaseSha256").GetString());
            Assert.Equal(hash, item.GetProperty("release").GetProperty("sha256").GetString());
            Assert.Equal(hash, item.GetProperty("plan").GetProperty("document").GetProperty("releaseSha256").GetString());
            var step = Assert.Single(item.GetProperty("steps").EnumerateArray());
            Assert.Equal("Committed", step.GetProperty("state").GetString());
            Assert.Equal(Assert.Single(item.GetProperty("attempts").EnumerateArray()).GetProperty("id").GetGuid(), step.GetProperty("attemptId").GetGuid());
        });
        Assert.Single(evidence.Select(item => item.GetProperty("steps")[0].GetProperty("migrationHash").GetString()).Distinct());
    }

    [SqlServerTheory]
    [Trait("Qualification", "SqlServer")]
    [InlineData("profile")]
    [InlineData("policy")]
    [InlineData("history")]
    [InlineData("schema")]
    public async Task AChangeAfterApprovalStopsThePlanBeforeAnyMigrationRuns(string change)
    {
        await using var pipeline = await ReviewedPipeline.StartAsync();
        var (id, database) = await pipeline.TargetAsync("Target", "Test");
        await database.ExecuteAsync("CREATE TABLE dbo.Existing(Id int NOT NULL)");
        await pipeline.MigrationAsync("0001_reviewed.sql", CreateReviewed);
        var release = (await pipeline.ReleaseAsync("Reviewed", schemaKeys: ["Table|dbo|Existing"])).GetProperty("id").GetGuid();
        var deployment = await pipeline.RequestAsync(release, (await pipeline.PlanAsync(release, id)).GetProperty("id").GetGuid(), id);
        await pipeline.ApproveAsync(deployment);

        switch (change)
        {
            case "profile":
                var profile = Assert.Single((await pipeline.Admin.GetFromJsonAsync<JsonElement>($"/api/workspace/profiles/{id}")).EnumerateArray());
                (await pipeline.Admin.PutAsJsonAsync($"/api/workspace/profiles/{id}", new WorkspaceController.ProfileRequest("Rotated", "ReadWrite", database.ConnectionString,
                    false, true, false, profile.GetProperty("revision").GetString(), profile.GetProperty("id").GetGuid()))).EnsureSuccessStatusCode();
                break;
            case "policy":
                (await pipeline.Admin.PutAsJsonAsync("/api/environment-policies", new EnvironmentPoliciesController.SavePolicy("Test", new PolicyRules(ApprovalExpiryMinutes: 60)))).EnsureSuccessStatusCode();
                break;
            case "history":
                await database.ExecuteAsync(MigrationHistorySql);
                break;
            case "schema":
                await database.ExecuteAsync("ALTER TABLE dbo.Existing ADD Added int NULL");
                break;
        }

        await pipeline.StartWorkerAsync();
        Assert.Equal("Failed", await pipeline.FinishAsync(deployment));
        Assert.False(await HasTableAsync(database, "Reviewed"));
        Assert.Empty(await pipeline.ReadAsync(db => db.DeploymentSteps.Where(s => s.DeploymentId == deployment && s.State == "Committed").ToListAsync()));

        // The old plan cannot be submitted again either; the new state needs a new review.
        if (change is "profile")
        {
            var plan = await pipeline.ReadAsync(db => db.Deployments.Where(d => d.Id == deployment).Select(d => d.PlanId).SingleAsync());
            var again = await pipeline.Admin.PostAsJsonAsync("/api/deployments", new DeploymentRequest(DeployMode.Apply, [id], [], null, ReleaseId: release, PlanId: plan));
            Assert.Equal(HttpStatusCode.BadRequest, again.StatusCode);
        }
    }

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task ChangedTargetsOrValidationDefinitionsNeedTheirOwnPlan()
    {
        await using var pipeline = await ReviewedPipeline.StartAsync();
        var (id, database) = await pipeline.TargetAsync("Planned");
        var (otherId, other) = await pipeline.TargetAsync("Other");
        await pipeline.MigrationAsync("0001_reviewed.sql", CreateReviewed);
        var release = (await pipeline.ReleaseAsync("Checked", assertions: [Passes])).GetProperty("id").GetGuid();
        var weaker = (await pipeline.ReleaseAsync("Unchecked")).GetProperty("id").GetGuid();
        var plan = (await pipeline.PlanAsync(release, id)).GetProperty("id").GetGuid();

        foreach (var request in new[]
        {
            new DeploymentRequest(DeployMode.Apply, [id, otherId], [], null, ReleaseId: release, PlanId: plan),
            new DeploymentRequest(DeployMode.Apply, [otherId], [], null, ReleaseId: release, PlanId: plan),
            new DeploymentRequest(DeployMode.Apply, [id], [], null, ReleaseId: weaker, PlanId: plan),
        })
            Assert.Equal(HttpStatusCode.BadRequest, (await pipeline.Admin.PostAsJsonAsync("/api/deployments", request)).StatusCode);

        Assert.Empty(await pipeline.ReadAsync(db => db.Deployments.ToListAsync()));
        await AssertUntouchedAsync(database);
        await AssertUntouchedAsync(other);
    }

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task AnEmptySelectionFreezesConcreteVersionsAndIgnoresUnrelatedCatalogChanges()
    {
        await using var pipeline = await ReviewedPipeline.StartAsync();
        var (id, database) = await pipeline.TargetAsync("Target");
        await database.ExecuteAsync("CREATE TABLE dbo.Existing(Id int NOT NULL)");
        await pipeline.MigrationAsync("0001_reviewed.sql", CreateReviewed);
        await pipeline.MigrationAsync("0002_more.sql", "CREATE TABLE dbo.More(Id int NOT NULL);");
        var release = (await pipeline.ReleaseAsync("Everything", schemaKeys: ["Table|dbo|Existing"])).GetProperty("id").GetGuid();
        var plan = await pipeline.PlanAsync(release, id);
        Assert.Equal(["0001", "0002"], plan.GetProperty("document").GetProperty("versions").EnumerateArray().Select(v => v.GetString()));

        // Neither a later draft nor a table outside the declared scope is part of the review.
        await pipeline.MigrationAsync("0003_later.sql", "CREATE TABLE dbo.Later(Id int NOT NULL);");
        await database.ExecuteAsync("CREATE TABLE dbo.Unrelated(Id int NOT NULL)");
        var deployment = await pipeline.RequestAsync(release, plan.GetProperty("id").GetGuid(), id);
        await pipeline.ApproveAsync(deployment);
        await pipeline.StartWorkerAsync();

        Assert.Equal("Succeeded", await pipeline.FinishAsync(deployment));
        Assert.True(await HasTableAsync(database, "Reviewed") && await HasTableAsync(database, "More"));
        Assert.False(await HasTableAsync(database, "Later"));
    }

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task ReviewRecordsApprovalChecksAndAttemptCorrespondAndAdviceDoesNotApprove()
    {
        await using var pipeline = await ReviewedPipeline.StartAsync();
        var reviewer = await pipeline.MemberAsync("Bob", "Approver");
        var viewer = await pipeline.MemberAsync("Dave", "Viewer");
        var (id, database) = await pipeline.TargetAsync("Target");
        await pipeline.MigrationAsync("0001_reviewed.sql", CreateReviewed);
        var deployment = await pipeline.SubmitAsync("Reviewed", [Passes], id);
        var hashes = await pipeline.ReadAsync(db => db.Deployments.Where(d => d.Id == deployment).Select(d => new { d.ReleaseSha256, d.PlanSha256 }).SingleAsync());

        AddReleaseReview Entry(string kind, string body, string? decision = null, string? release = null) =>
            new(Guid.NewGuid(), kind, body, release ?? hashes.ReleaseSha256, hashes.PlanSha256, decision);
        var reviews = $"/api/deployments/{deployment}/reviews";
        await pipeline.PostAsync(reviewer, reviews, Entry("Comment", "Checked the row count."));
        await pipeline.PostAsync(reviewer, reviews, Entry("Decision", "Ready to run.", "Ready"));
        Assert.Equal(HttpStatusCode.Conflict, (await reviewer.PostAsJsonAsync(reviews, Entry("Comment", "Another artifact.", release: new string('0', 64)))).StatusCode);
        foreach (var method in new[] { HttpMethod.Put, HttpMethod.Delete })
            Assert.False((await reviewer.SendAsync(new HttpRequestMessage(method, reviews))).IsSuccessStatusCode);

        // An advisory "Ready" starts nothing.
        await pipeline.StartWorkerAsync();
        await Task.Delay(500);
        Assert.Equal("PendingApproval", await pipeline.StatusAsync(deployment));
        await AssertUntouchedAsync(database);

        await pipeline.ApproveAsync(deployment, reviewer);
        Assert.Equal("Succeeded", await pipeline.FinishAsync(deployment));
        var evidence = await pipeline.EvidenceAsync(deployment);
        Assert.All(evidence.GetProperty("reviewRecords").EnumerateArray(), entry =>
        {
            Assert.Equal(hashes.ReleaseSha256, entry.GetProperty("releaseSha256").GetString());
            Assert.Equal(hashes.PlanSha256, entry.GetProperty("planSha256").GetString());
        });
        Assert.Equal(2, evidence.GetProperty("reviewRecords").GetArrayLength());
        Assert.Equal(hashes.PlanSha256, Assert.Single(evidence.GetProperty("approvals").EnumerateArray()).GetProperty("planSha256").GetString());
        var attempt = Assert.Single(evidence.GetProperty("attempts").EnumerateArray()).GetProperty("id").GetGuid();
        var check = Assert.Single(evidence.GetProperty("checks").EnumerateArray());
        Assert.Equal((attempt, id, "reviewed-row", "Passed"), (check.GetProperty("attemptId").GetGuid(), check.GetProperty("targetId").GetGuid(),
            check.GetProperty("assertionId").GetString(), check.GetProperty("status").GetString()));
        Assert.All(evidence.GetProperty("truncated").EnumerateObject(), property => Assert.False(property.Value.GetBoolean()));
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync($"/api/deployments/{deployment}/evidence")).StatusCode);
    }

    // ---- Validation gates (F15) ----

    [SqlServerTheory]
    [Trait("Qualification", "SqlServer")]
    [InlineData("SELECT COUNT(*) FROM sys.tables WHERE name = 'Missing'", "Scalar", "Failed")]
    [InlineData("SELECT name FROM sys.tables", "ZeroRows", "Failed")]
    [InlineData("SELECT 1 WHERE 1 = 0", "Scalar", "UnexpectedShape")]
    [InlineData("SELECT 1, 2", "Scalar", "UnexpectedShape")]
    [InlineData("SELECT N'text'", "Scalar", "UnexpectedType")]
    [InlineData("SELECT 1 / 0", "Scalar", "SqlError")]
    [InlineData("SELECT COUNT_BIG(*) FROM sys.all_columns a CROSS JOIN sys.all_columns b CROSS JOIN sys.all_columns c", "Scalar", "Timeout")]
    public async Task AFailedPrecheckRecordsItsOutcomeAndRunsNoMigration(string sql, string kind, string outcome)
    {
        await using var pipeline = await ReviewedPipeline.StartAsync();
        var (id, database) = await pipeline.TargetAsync("First");
        var (nextId, next) = await pipeline.TargetAsync("Next");
        foreach (var each in new[] { database, next }) await each.ExecuteAsync("CREATE TABLE dbo.Existing(Id int NOT NULL)");
        await pipeline.MigrationAsync("0001_reviewed.sql", CreateReviewed);
        var release = (await pipeline.ReleaseAsync("Gated", assertions: [new("gate", "Pre", sql, kind, "Int", "Equal", "1", TimeoutSeconds: 2)])).GetProperty("id").GetGuid();
        var stages = await StagesAsync(pipeline, release, [id], [nextId]);
        await pipeline.ApproveAsync(stages[0]);
        await pipeline.StartWorkerAsync();

        Assert.Equal("Failed", await pipeline.FinishAsync(stages[0]));
        Assert.Equal("Cancelled", await pipeline.StatusAsync(stages[1]));
        Assert.False(await HasTableAsync(database, "Reviewed") || await HasTableAsync(next, "Reviewed"));
        var check = Assert.Single((await pipeline.EvidenceAsync(stages[0])).GetProperty("checks").EnumerateArray());
        Assert.Equal(("gate", "Pre", outcome, id), (check.GetProperty("assertionId").GetString(), check.GetProperty("phase").GetString(),
            check.GetProperty("status").GetString(), check.GetProperty("targetId").GetGuid()));
        Assert.DoesNotContain("sys.", check.GetProperty("evidence").GetString());
    }

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task AFailedPostcheckBlocksTheNextStageAndOnlyAReviewedRollbackUndoesTheChange()
    {
        await using var pipeline = await ReviewedPipeline.StartAsync();
        var (id, database) = await pipeline.TargetAsync("First");
        var (nextId, next) = await pipeline.TargetAsync("Next");
        await pipeline.MigrationAsync("0001_reviewed.sql", CreateReviewed, "DROP TABLE dbo.Reviewed;");
        var release = (await pipeline.ReleaseAsync("Gated", assertions: [Passes with { Expected = "2" }])).GetProperty("id").GetGuid();
        var stages = await StagesAsync(pipeline, release, [id], [nextId]);
        await pipeline.ApproveAsync(stages[0]);
        await pipeline.StartWorkerAsync();

        // The migration committed before the check, so it stays until someone decides.
        Assert.Equal("PartiallyApplied", await pipeline.FinishAsync(stages[0]));
        Assert.Equal("Cancelled", await pipeline.StatusAsync(stages[1]));
        Assert.True(await HasTableAsync(database, "Reviewed"));
        await AssertUntouchedAsync(next);

        // Nothing else is planned for that database until the result is reconciled.
        var recovery = (await pipeline.ReleaseAsync("Recovery")).GetProperty("id").GetGuid();
        var undo = new CreatePlanRequest(recovery, DeployMode.Rollback, [id], "0000");
        Assert.Equal(HttpStatusCode.BadRequest, (await pipeline.Admin.PostAsJsonAsync("/api/plans", undo)).StatusCode);
        await pipeline.PostAsync(pipeline.Admin, $"/api/deployments/{stages[0]}/reconcile", new DeploymentRecoveryController.ReconcileRequest("Checked the failed postcheck."));
        var plan = (await pipeline.PostAsync(pipeline.Admin, "/api/plans", undo)).GetProperty("id").GetGuid();
        var rollback = (await pipeline.PostAsync(pipeline.Admin, "/api/deployments", new DeploymentRequest(DeployMode.Rollback, [id], [], "0000", ReleaseId: recovery, PlanId: plan)))
            .GetProperty("deploymentId").GetGuid();
        await Task.Delay(500);
        Assert.Equal("PendingApproval", await pipeline.StatusAsync(rollback));
        Assert.True(await HasTableAsync(database, "Reviewed"));
        await pipeline.ApproveAsync(rollback);
        Assert.Equal("Succeeded", await pipeline.FinishAsync(rollback));
        await AssertUntouchedAsync(database);
    }

    private static async Task<Guid[]> StagesAsync(ReviewedPipeline pipeline, Guid release, params Guid[][] targets) =>
        (await pipeline.PostAsync(pipeline.Admin, "/api/pipelines", new CreatePipelineRequest("Stages", DeployMode.Apply, null, null,
            targets.Select((ids, index) => new CreatePipelineStageDto($"Stage {index + 1}", ids)).ToArray(), ReleaseId: release)))
        .GetProperty("stageDeploymentIds").EnumerateArray().Select(id => id.GetGuid()).ToArray();

    // ---- Environment policy (F16) ----

    private static async Task SavePolicyAsync(ReviewedPipeline pipeline, PolicyRules rules)
    {
        var existing = (await pipeline.Admin.GetFromJsonAsync<JsonElement>("/api/environment-policies")).EnumerateArray()
            .Where(p => p.GetProperty("environment").GetString() == "test").Select(p => p.GetProperty("revision").GetString()).SingleOrDefault();
        var response = await pipeline.Admin.PutAsJsonAsync("/api/environment-policies", new EnvironmentPoliciesController.SavePolicy("Test", rules, existing));
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
    }

    private static async Task WaitUntilAsync(DateTimeOffset time)
    {
        var wait = time - DateTimeOffset.UtcNow;
        if (wait > TimeSpan.Zero) await Task.Delay(wait);
    }

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task TwoDistinctIndependentApproversAreNeededAndTheirDecisionNamesThePolicyAndPlan()
    {
        await using var pipeline = await ReviewedPipeline.StartAsync();
        var bob = await pipeline.MemberAsync("Bob", "Approver");
        var carol = await pipeline.MemberAsync("Carol", "Approver");
        var viewer = await pipeline.MemberAsync("Dave", "Viewer");
        await SavePolicyAsync(pipeline, new PolicyRules(ApprovalsRequired: 2, IndependentApprover: true));
        var (id, database) = await pipeline.TargetAsync("Target", "Test");
        await pipeline.MigrationAsync("0001_reviewed.sql", CreateReviewed);
        var deployment = await pipeline.SubmitAsync("Reviewed", [Passes], id);
        await pipeline.StartWorkerAsync();
        var approve = $"/api/deployments/{deployment}/approve";

        Assert.Equal(HttpStatusCode.Forbidden, (await pipeline.Admin.PostAsync(approve, null)).StatusCode); // the requester
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsync(approve, null)).StatusCode);
        await pipeline.ApproveAsync(deployment, bob);
        Assert.Equal(HttpStatusCode.Conflict, (await bob.PostAsync(approve, null)).StatusCode);
        await Task.Delay(500);
        Assert.Equal("PendingApproval", await pipeline.StatusAsync(deployment));
        await AssertUntouchedAsync(database);

        await pipeline.ApproveAsync(deployment, carol);
        Assert.Equal("Succeeded", await pipeline.FinishAsync(deployment));
        var evidence = await pipeline.EvidenceAsync(deployment);
        var plan = evidence.GetProperty("plan");
        var approvals = evidence.GetProperty("approvals").EnumerateArray().ToArray();
        Assert.Equal(["Bob", "Carol"], approvals.Select(a => a.GetProperty("userName").GetString()).Order());
        Assert.All(approvals, a => Assert.Equal((plan.GetProperty("sha256").GetString(), plan.GetProperty("document").GetProperty("policyVersion").GetString()),
            (a.GetProperty("planSha256").GetString(), a.GetProperty("policyVersion").GetString())));
    }

    [SqlServerTheory]
    [Trait("Qualification", "SqlServer")]
    [InlineData("expired")]
    [InlineData("revoked")]
    [InlineData("tightened")]
    public async Task ApprovalsAreCheckedAgainWhenTheWorkerStarts(string change)
    {
        await using var pipeline = await ReviewedPipeline.StartAsync();
        var bob = await pipeline.MemberAsync("Bob", "Approver");
        await SavePolicyAsync(pipeline, new PolicyRules(IndependentApprover: true));
        var (id, database) = await pipeline.TargetAsync("Target", "Test");
        await pipeline.MigrationAsync("0001_reviewed.sql", CreateReviewed);
        var deployment = await pipeline.SubmitAsync("Reviewed", [Passes], id);
        await pipeline.ApproveAsync(deployment, bob);
        Assert.Equal("Queued", await pipeline.StatusAsync(deployment));

        if (change == "expired") await pipeline.ChangeAsync(db => db.DeploymentApprovals.ExecuteUpdateAsync(s => s.SetProperty(a => a.ExpiresAtUtc, DateTime.UtcNow.AddSeconds(-1))));
        else if (change == "revoked") await pipeline.MemberAsync("Bob", "Viewer");
        else await SavePolicyAsync(pipeline, new PolicyRules(ApprovalsRequired: 2, IndependentApprover: true));
        await pipeline.StartWorkerAsync();

        Assert.Equal("Failed", await pipeline.FinishAsync(deployment));
        await AssertUntouchedAsync(database);
    }

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task AFreezeIsWaivedOnlyForTheReleaseNamedByAnUnexpiredException()
    {
        await using var pipeline = await ReviewedPipeline.StartAsync();
        var (id, database) = await pipeline.TargetAsync("Target", "Test");
        await pipeline.MigrationAsync("0001_reviewed.sql", CreateReviewed);
        var excepted = (await pipeline.ReleaseAsync("Excepted", assertions: [Passes])).GetProperty("id").GetGuid();
        var ordinary = (await pipeline.ReleaseAsync("Ordinary", assertions: [Passes with { Id = "other" }])).GetProperty("id").GetGuid();

        async Task<Guid> SubmitAsync(Guid release) => await pipeline.RequestAsync(release, (await pipeline.PlanAsync(release, id)).GetProperty("id").GetGuid(), id);
        async Task<HttpStatusCode> ApproveAsync(Guid deployment) => (await pipeline.Admin.PostAsync($"/api/deployments/{deployment}/approve", null)).StatusCode;

        var now = DateTimeOffset.UtcNow;
        PolicyInterval[] freeze = [new(now.AddHours(-1), now.AddHours(1))];
        await SavePolicyAsync(pipeline, new PolicyRules(Freezes: freeze, Exceptions: [new("urgent", excepted, now.AddSeconds(8), "Urgent fix.", ["Freeze"])]));
        await pipeline.StartWorkerAsync();
        Assert.Equal(HttpStatusCode.Conflict, await ApproveAsync(await SubmitAsync(ordinary)));

        // An exception that lapses between the plan and its approval is no longer valid.
        var lapsed = await SubmitAsync(excepted);
        await WaitUntilAsync(now.AddSeconds(8.5));
        Assert.Equal(HttpStatusCode.Conflict, await ApproveAsync(lapsed));
        await AssertUntouchedAsync(database);

        await SavePolicyAsync(pipeline, new PolicyRules(Freezes: freeze, Exceptions: [new("urgent-2", excepted, now.AddHours(1), "Still urgent.", ["Freeze"])]));
        var allowed = await SubmitAsync(excepted);
        Assert.Equal(HttpStatusCode.OK, await ApproveAsync(allowed));
        Assert.Equal("Succeeded", await pipeline.FinishAsync(allowed));
        var policy = Assert.Single((await pipeline.EvidenceAsync(allowed)).GetProperty("plan").GetProperty("document").GetProperty("policies").EnumerateArray());
        Assert.Equal("urgent-2", policy.GetProperty("exception").GetProperty("id").GetString());
    }

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task AMaintenanceWindowThatClosesBeforeTheWorkerStartsStopsTheRun()
    {
        await using var pipeline = await ReviewedPipeline.StartAsync();
        var (id, database) = await pipeline.TargetAsync("Target", "Test");
        await pipeline.MigrationAsync("0001_reviewed.sql", CreateReviewed);
        var now = DateTimeOffset.UtcNow;
        await SavePolicyAsync(pipeline, new PolicyRules(MaintenanceWindows: [new(now.AddHours(-1), now.AddSeconds(8))]));
        var deployment = await pipeline.SubmitAsync("Reviewed", [Passes], id);
        await pipeline.ApproveAsync(deployment);

        await WaitUntilAsync(now.AddSeconds(8.5));
        await pipeline.StartWorkerAsync();
        Assert.Equal("Failed", await pipeline.FinishAsync(deployment));
        await AssertUntouchedAsync(database);
    }

    // ---- Progressive rollout (F17) ----

    private static async Task<(Guid Pipeline, Guid[] Stages)> RolloutAsync(ReviewedPipeline pipeline, Guid release, Guid[] targets, Guid canary, RolloutSettings settings)
    {
        var created = await pipeline.PostAsync(pipeline.Admin, "/api/pipelines/progressive", new ProgressivePipelineRequest("Rollout", release, targets, [canary], settings));
        return (created.GetProperty("pipelineId").GetGuid(), created.GetProperty("stageDeploymentIds").EnumerateArray().Select(id => id.GetGuid()).ToArray());
    }

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task ACanaryIsObservedAcrossARestartAndEachLaterBatchNeedsReleaseAndApproval()
    {
        await using var pipeline = await ReviewedPipeline.StartAsync();
        var targets = new List<(Guid Id, SqlDatabase Database)>();
        foreach (var name in new[] { "Canary", "A", "B", "C" }) targets.Add(await pipeline.TargetAsync(name));
        await pipeline.MigrationAsync("0001_reviewed.sql", CreateReviewed);
        var release = (await pipeline.ReleaseAsync("Rollout", assertions: [Passes])).GetProperty("id").GetGuid();
        var (id, stages) = await RolloutAsync(pipeline, release, targets.Select(t => t.Id).ToArray(), targets[0].Id, new RolloutSettings(BatchSize: 2, ObservationSeconds: 600, PauseBetweenBatches: true));
        Assert.Equal(3, stages.Length);
        async Task<int> AppliedAsync()
        {
            var count = 0;
            foreach (var target in targets) if (await HasTableAsync(target.Database, "Reviewed")) count++;
            return count;
        }
        async Task<HttpStatusCode> ReleaseStageAsync(Guid stage) => (await pipeline.Admin.PostAsync($"/api/pipelines/{id}/stages/{stage}/release", null)).StatusCode;

        await pipeline.ApproveAsync(stages[0]);
        await pipeline.StartWorkerAsync();
        Assert.Equal("Succeeded", await pipeline.FinishAsync(stages[0]));
        Assert.Equal("Observing", await pipeline.StatusAsync(stages[1]));
        var until = await pipeline.ReadAsync(db => db.Deployments.Where(d => d.Id == stages[1]).Select(d => d.ObservationUntilUtc).SingleAsync());

        // The observation survives a restart and cannot be cut short.
        await pipeline.RestartAsync();
        await pipeline.StartWorkerAsync();
        Assert.Equal(until, await pipeline.ReadAsync(db => db.Deployments.Where(d => d.Id == stages[1]).Select(d => d.ObservationUntilUtc).SingleAsync()));
        await pipeline.TickSchedulerAsync(until!.Value.AddSeconds(-1));
        Assert.Equal("Observing", await pipeline.StatusAsync(stages[1]));
        Assert.Equal(HttpStatusCode.Conflict, await ReleaseStageAsync(stages[1]));
        Assert.Equal(HttpStatusCode.Conflict, (await pipeline.Admin.PostAsync($"/api/deployments/{stages[1]}/approve", null)).StatusCode);
        Assert.Equal(1, await AppliedAsync());

        // The end of the observation asks for a release; a release asks for an approval.
        await pipeline.ChangeAsync(db => db.Deployments.Where(d => d.Id == stages[1]).ExecuteUpdateAsync(s => s.SetProperty(d => d.ObservationUntilUtc, DateTime.UtcNow.AddSeconds(-1))));
        await pipeline.TickSchedulerAsync(DateTime.UtcNow);
        Assert.Equal("AwaitingRelease", await pipeline.StatusAsync(stages[1]));
        Assert.Equal(HttpStatusCode.OK, await ReleaseStageAsync(stages[1]));
        Assert.Equal("PendingApproval", await pipeline.StatusAsync(stages[1]));
        Assert.Equal(1, await AppliedAsync());
        await pipeline.ApproveAsync(stages[1]);
        Assert.Equal("Succeeded", await pipeline.FinishAsync(stages[1]));
        Assert.Equal(3, await AppliedAsync());
        Assert.Equal("Observing", await pipeline.StatusAsync(stages[2]));

        var rows = await pipeline.ReadAsync(db => db.Deployments.Where(d => d.PipelineId == id).Select(d => d.ReleaseSha256).Distinct().ToListAsync());
        Assert.Single(rows);
    }

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task AFailedCanaryCheckStopsEveryWiderBatch()
    {
        await using var pipeline = await ReviewedPipeline.StartAsync();
        var canary = await pipeline.TargetAsync("Canary");
        var wider = new[] { await pipeline.TargetAsync("A"), await pipeline.TargetAsync("B") };
        await pipeline.MigrationAsync("0001_reviewed.sql", CreateReviewed);
        var release = (await pipeline.ReleaseAsync("Rollout", assertions: [Passes with { Expected = "2" }])).GetProperty("id").GetGuid();
        var (id, stages) = await RolloutAsync(pipeline, release, [canary.Id, .. wider.Select(t => t.Id)], canary.Id, new RolloutSettings(BatchSize: 1));
        await pipeline.ApproveAsync(stages[0]);
        await pipeline.StartWorkerAsync();

        Assert.Equal("PartiallyApplied", await pipeline.FinishAsync(stages[0]));
        foreach (var stage in stages[1..])
        {
            Assert.Equal("Cancelled", await pipeline.StatusAsync(stage));
            Assert.Equal(HttpStatusCode.Conflict, (await pipeline.Admin.PostAsync($"/api/pipelines/{id}/stages/{stage}/release", null)).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await pipeline.Admin.PostAsync($"/api/deployments/{stage}/approve", null)).StatusCode);
        }
        foreach (var target in wider) await AssertUntouchedAsync(target.Database);
    }

    // ---- Templates and backfill (F21) ----

    [SqlServerTheory]
    [Trait("Qualification", "SqlServer")]
    [InlineData("cancelled")]
    [InlineData("connection lost")]
    public async Task AnInterruptedBackfillResumesFromItsCheckpointWithoutSkippingOrRepeatingARow(string interruption)
    {
        const int rows = 60;
        await using var pipeline = await ReviewedPipeline.StartAsync();
        var (id, database) = await pipeline.TargetAsync("Target");
        await database.ExecuteAsync($"""
            CREATE TABLE dbo.Items(Id int NOT NULL PRIMARY KEY, OldValue nvarchar(200) NULL);
            INSERT INTO dbo.Items SELECT n, CONCAT(N'v', n) FROM (SELECT TOP ({rows}) ROW_NUMBER() OVER (ORDER BY object_id, column_id) n FROM sys.all_columns) numbers;
            CREATE TABLE dbo.Writes(Id int NOT NULL);
            """);
        await pipeline.StartWorkerAsync();

        async Task<Guid> RequestAsync(string name, string version, params ReleaseAssertion[] assertions)
        {
            var release = (await pipeline.ReleaseAsync(name, [version], assertions)).GetProperty("id").GetGuid();
            return await pipeline.RequestAsync(release, (await pipeline.PlanAsync(release, id)).GetProperty("id").GetGuid(), id);
        }
        async Task DraftAsync(MigrationTemplateRequest request)
        {
            var draft = await pipeline.PostAsync(pipeline.Admin, "/api/templates/migration", request);
            await pipeline.PostAsync(pipeline.Admin, "/api/migrations", new SaveMigrationRequest(draft.GetProperty("fileName").GetString()!, draft.GetProperty("content").GetString()!));
        }
        Task<int> CopiedAsync() => database.ScalarAsync("SELECT COUNT(*) FROM dbo.Items WHERE NewValue = OldValue");

        await DraftAsync(new MigrationTemplateRequest("Expand", "0001", "dbo", "Items", "NewValue"));
        var expand = await RequestAsync("Expand", "0001");
        await pipeline.ApproveAsync(expand);
        Assert.Equal("Succeeded", await pipeline.FinishAsync(expand));
        // Records each row the backfill writes, and slows it enough to interrupt.
        await database.ExecuteAsync("CREATE TRIGGER dbo.RecordWrites ON dbo.Items AFTER UPDATE AS BEGIN SET NOCOUNT ON; INSERT INTO dbo.Writes SELECT Id FROM inserted; WAITFOR DELAY '00:00:00.100'; END");

        await DraftAsync(new MigrationTemplateRequest("Backfill", "0002", "dbo", "Items", "NewValue", KeyColumn: "Id", SourceColumn: "OldValue", BackfillId: Guid.NewGuid(), BatchSize: 2));
        ReleaseAssertion complete = new("copied", "Post", "SELECT COUNT(*) FROM dbo.Items WHERE NewValue IS NULL AND OldValue IS NOT NULL", "Scalar", "Int", "Equal", "0");
        var backfill = await RequestAsync("Backfill", "0002", complete);
        await pipeline.ApproveAsync(backfill);
        // NOLOCK: an ordinary read would wait behind the running chunks and see progress too late.
        for (var tries = 0; tries < 300 && await database.ScalarAsync("SELECT COUNT(*) FROM dbo.Items WITH (NOLOCK) WHERE NewValue IS NOT NULL") < 12; tries++) await Task.Delay(50);
        if (interruption == "cancelled") Assert.True((await pipeline.Admin.PostAsJsonAsync($"/api/deployments/{backfill}/cancel", new { reason = "Interrupted on purpose." })).IsSuccessStatusCode);
        else await database.ExecuteAsync("""
            DECLARE @session int = (SELECT TOP (1) session_id FROM sys.dm_exec_requests WHERE database_id = DB_ID() AND session_id <> @@SPID AND blocking_session_id = 0);
            DECLARE @kill nvarchar(30) = CONCAT(N'KILL ', @session);
            EXEC (@kill);
            """);
        Assert.Equal("NeedsReconciliation", await pipeline.FinishAsync(backfill));

        // Committed chunks and the checkpoint agree at the point of interruption.
        var copied = await CopiedAsync();
        Assert.InRange(copied, 10, rows - 1);
        Assert.Equal(copied, await database.ScalarAsync("SELECT rows_changed FROM dbo.__sql_deploy_backfills"));
        Assert.Equal(copied, await database.ScalarAsync("SELECT last_key FROM dbo.__sql_deploy_backfills"));

        // The same script needs a reconciliation and a new review before it resumes.
        var releaseAgain = (await pipeline.ReleaseAsync("Backfill again", ["0002"], [complete])).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.BadRequest, (await pipeline.Admin.PostAsJsonAsync("/api/plans", new CreatePlanRequest(releaseAgain, DeployMode.Apply, [id]))).StatusCode);
        await pipeline.PostAsync(pipeline.Admin, $"/api/deployments/{backfill}/reconcile", new DeploymentRecoveryController.ReconcileRequest("Checked the backfill checkpoint.", AcknowledgeUnknown: true));
        var resumed = await RequestAsync("Backfill again", "0002", complete);
        Assert.Equal(copied, await CopiedAsync());
        await pipeline.ApproveAsync(resumed);
        Assert.Equal("Succeeded", await pipeline.FinishAsync(resumed));
        Assert.Equal(rows, await CopiedAsync());
        Assert.Equal(rows, await database.ScalarAsync("SELECT COUNT(*) FROM dbo.Writes"));
        Assert.Equal(rows, await database.ScalarAsync("SELECT COUNT(DISTINCT Id) FROM dbo.Writes"));

        await database.ExecuteAsync("DROP TRIGGER dbo.RecordWrites");
        await DraftAsync(new MigrationTemplateRequest("Contract", "0003", "dbo", "Items", "OldValue"));
        var contract = await RequestAsync("Contract", "0003");
        await pipeline.ApproveAsync(contract);
        Assert.Equal("Succeeded", await pipeline.FinishAsync(contract));
        Assert.Equal(0, await database.ScalarAsync("SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID('dbo.Items') AND name = 'OldValue'"));
    }

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task ATemplateRunFreezesTypedValuesAndAFailedStageBlocksTheNext()
    {
        await using var pipeline = await ReviewedPipeline.StartAsync();
        var (firstId, first) = await pipeline.TargetAsync("First");
        var (secondId, second) = await pipeline.TargetAsync("Second");
        await pipeline.MigrationAsync("0001_reviewed.sql", CreateReviewed);
        await pipeline.MigrationAsync("0002_dependent.sql", "ALTER TABLE dbo.Reviewed ADD Added int NULL;");
        var definition = new RolloutDefinition(new FreezeReleaseRequest("Template", ["0001", "0002"], Parameters: [new("Minimum", "Int")], Dependencies: [new("0002", ["0001"])],
            Assertions: [new("minimum", "Post", "SELECT CASE WHEN COUNT(*) >= @Minimum THEN 1 ELSE 0 END FROM dbo.Reviewed", "Scalar", "Int", "Equal", "1")]),
            DeployMode.Apply, [new("First", [firstId]), new("Second", [secondId])]);
        var template = await pipeline.PostAsync(pipeline.Admin, "/api/templates", new SaveRolloutTemplate("Template", definition));
        var runs = $"/api/templates/{template.GetProperty("id").GetGuid()}/runs";
        Dictionary<string, JsonElement> Values(object minimum) => new() { ["Minimum"] = JsonSerializer.SerializeToElement(minimum) };

        // A value of another type is refused before anything is planned.
        var revision = template.GetProperty("revision").GetString()!;
        Assert.Equal(HttpStatusCode.BadRequest, (await pipeline.Admin.PostAsJsonAsync(runs, new StartRolloutTemplate(revision, Values("1; DROP TABLE dbo.Reviewed")))).StatusCode);
        var stages = (await pipeline.PostAsync(pipeline.Admin, runs, new StartRolloutTemplate(revision, Values(5)))).GetProperty("stageDeploymentIds").EnumerateArray().Select(id => id.GetGuid()).ToArray();
        await pipeline.ApproveAsync(stages[0]);
        await pipeline.StartWorkerAsync();

        Assert.Equal("PartiallyApplied", await pipeline.FinishAsync(stages[0]));
        Assert.Equal("Cancelled", await pipeline.StatusAsync(stages[1]));
        await AssertUntouchedAsync(second);
        var value = Assert.Single((await pipeline.EvidenceAsync(stages[0])).GetProperty("plan").GetProperty("document").GetProperty("parameters").EnumerateArray());
        Assert.Equal(("Minimum", "Int", 5), (value.GetProperty("name").GetString(), value.GetProperty("type").GetString(), value.GetProperty("value").GetInt32()));
        Assert.Equal(1, await first.ScalarAsync("SELECT COUNT(*) FROM dbo.Reviewed"));
    }

    // History written outside the tool, with the layout the tool creates.
    private const string MigrationHistorySql = """
        CREATE TABLE dbo.__schema_migrations (version nvarchar(50) NOT NULL PRIMARY KEY, hash varbinary(32) NOT NULL, applied_at datetime2 NOT NULL DEFAULT SYSUTCDATETIME(), applied_by nvarchar(100) NULL);
        INSERT INTO dbo.__schema_migrations (version, hash) VALUES ('0000', 0x01);
        """;
}
