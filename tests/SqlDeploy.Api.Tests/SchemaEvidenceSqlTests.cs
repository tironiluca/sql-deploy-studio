using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Controllers;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;
using SqlDatabase = SqlDeploy.Api.Tests.MigrationIntegritySqlTests.Database;

namespace SqlDeploy.Api.Tests;

// Drift, impact, reference data and clones read a live SQL Server catalog through
// the HTTP API; any change they lead to goes through a normal reviewed deployment.
public sealed class SchemaEvidenceSqlTests
{
    private static async Task<HttpStatusCode> StatusAsync(HttpClient client, string path, object? body) => (await client.PostAsJsonAsync(path, body)).StatusCode;

    private static async Task<string> DefinitionAsync(SqlDatabase database, string name)
    {
        await using var connection = new SqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand($"SELECT OBJECT_DEFINITION(OBJECT_ID(N'{name}'))", connection);
        return await command.ExecuteScalarAsync() as string ?? "";
    }

    // Approves and runs one saved migration file, or its Down.
    private static async Task RunAsync(ReviewedPipeline pipeline, Guid target, Guid release, DeployMode mode = DeployMode.Apply)
    {
        var plan = (await pipeline.PostAsync(pipeline.Admin, "/api/plans", new CreatePlanRequest(release, mode, [target], mode == DeployMode.Rollback ? "0000" : null))).GetProperty("id").GetGuid();
        var deployment = (await pipeline.PostAsync(pipeline.Admin, "/api/deployments", new DeploymentRequest(mode, [target], [], mode == DeployMode.Rollback ? "0000" : null, ReleaseId: release, PlanId: plan)))
            .GetProperty("deploymentId").GetGuid();
        Assert.Equal("PendingApproval", await pipeline.StatusAsync(deployment));
        await pipeline.ApproveAsync(deployment);
        Assert.Equal("Succeeded", await pipeline.FinishAsync(deployment));
    }

    // ---- Drift policies (F25) ----

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task DriftIsFoundExceptedExactlyAndRemovedOnlyByAReviewedRelease()
    {
        await using var pipeline = await ReviewedPipeline.StartAsync();
        var (id, database) = await pipeline.TargetAsync("Observed", "Test");
        await database.ExecuteAsync("CREATE TABLE dbo.Items(Id int NOT NULL PRIMARY KEY, Name nvarchar(50) NULL)");
        await database.ExecuteAsync("CREATE VIEW dbo.Names AS SELECT Name FROM dbo.Items");
        var baseline = (await pipeline.PostAsync(pipeline.Admin, "/api/schema-snapshots", new CreateSchemaSnapshotDto(id, "Baseline", null, ["Table", "View"]))).GetProperty("id").GetGuid();
        var policy = await pipeline.PostAsync(pipeline.Admin, "/api/drift-policies", new SaveDriftPolicy("Policy", "Test", baseline, new DriftDefinition([id], ["Table", "View"])));
        var policyId = policy.GetProperty("id").GetGuid();

        async Task<JsonElement> CheckAsync() => (await pipeline.PostAsync(pipeline.Admin, $"/api/drift-policies/{policyId}/checks",
            new DriftPoliciesController.CheckRequest(policy.GetProperty("revision").GetString()!, [id]))).EnumerateArray().Single();
        static (string Key, string Status, string Fingerprint, bool Excepted)[] Findings(JsonElement check) => check.GetProperty("findings").EnumerateArray()
            .Select(f => (f.GetProperty("objectKey").GetString()!, f.GetProperty("status").GetString()!, f.GetProperty("fingerprint").GetString()!, f.GetProperty("excepted").GetBoolean())).OrderBy(f => f.Item1, StringComparer.Ordinal).ToArray();

        Assert.Equal("Clean", (await CheckAsync()).GetProperty("status").GetString());
        await database.ExecuteAsync("ALTER VIEW dbo.Names AS SELECT Name, Id FROM dbo.Items");
        await database.ExecuteAsync("CREATE VIEW dbo.Extra AS SELECT Id FROM dbo.Items");
        await database.ExecuteAsync("ALTER TABLE dbo.Items ADD Unplanned int NULL");
        await database.ExecuteAsync("CREATE PROCEDURE dbo.OutOfScope AS SELECT 1");

        // Unchanged objects give the same findings every time; procedures are outside the declared scope.
        var first = await CheckAsync();
        var findings = Findings(first);
        Assert.Equal(["Table|dbo|Items", "View|dbo|Extra", "View|dbo|Names"], findings.Select(f => f.Key));
        Assert.Equal(findings, Findings(await CheckAsync()));

        // An exception covers one exact finding, until that object changes again or the exception ends.
        var names = findings.Single(f => f.Key == "View|dbo|Names");
        var decision = new DriftPoliciesController.DecisionRequest(Guid.NewGuid(), names.Key, names.Fingerprint, "Exception", "Accepted for now.", DateTime.UtcNow.AddDays(1));
        await pipeline.PostAsync(pipeline.Admin, $"/api/drift-policies/observations/{first.GetProperty("id").GetGuid()}/decisions", decision);
        Assert.Equal(["View|dbo|Names"], Findings(await CheckAsync()).Where(f => f.Excepted).Select(f => f.Key));
        await pipeline.ChangeAsync(db => db.DriftDecisions.Where(d => d.Id == decision.Id).ExecuteUpdateAsync(s => s.SetProperty(d => d.ExpiresAtUtc, DateTime.UtcNow.AddSeconds(-1))));
        Assert.DoesNotContain(Findings(await CheckAsync()), f => f.Excepted);
        await pipeline.PostAsync(pipeline.Admin, $"/api/drift-policies/observations/{first.GetProperty("id").GetGuid()}/decisions", decision with { Id = Guid.NewGuid() });
        await database.ExecuteAsync("ALTER VIEW dbo.Names AS SELECT Name, Id, Unplanned FROM dbo.Items");
        var second = await CheckAsync();
        Assert.DoesNotContain(Findings(second), f => f.Excepted);

        // An older observation can no longer be turned into SQL; an extra object is dropped only on request.
        DriftPoliciesController.RemediationRequest Review(JsonElement check, params string[] keys) => new(check.GetProperty("fingerprint").GetString()!, keys);
        string Observation(JsonElement check, string action) => $"/api/drift-policies/observations/{check.GetProperty("id").GetGuid()}/{action}";
        Assert.Equal(HttpStatusCode.Conflict, await StatusAsync(pipeline.Admin, Observation(first, "migration"), Review(first, names.Key)));
        Assert.Equal(HttpStatusCode.BadRequest, await StatusAsync(pipeline.Admin, Observation(second, "migration"), Review(second, "View|dbo|Extra")));
        var table = await pipeline.PostAsync(pipeline.Admin, Observation(second, "migration"), Review(second, "Table|dbo|Items"));
        Assert.DoesNotContain("DROP COLUMN", string.Join('\n', table.GetProperty("content").GetString()!.Split("-- +migrate Down")[0].Split('\n').Where(line => !line.TrimStart().StartsWith("--"))));

        var review = Review(second, names.Key);
        var draft = await pipeline.PostAsync(pipeline.Admin, Observation(second, "migration"), review);
        var file = draft.GetProperty("fileName").GetString()!;
        await pipeline.PostAsync(pipeline.Admin, "/api/migrations", new SaveMigrationRequest(file, draft.GetProperty("content").GetString()!));
        var saved = (await pipeline.Admin.GetFromJsonAsync<JsonElement>("/api/migrations/" + file)).GetProperty("revision").GetString()!;
        var release = (await pipeline.PostAsync(pipeline.Admin, Observation(second, "release"), new DriftPoliciesController.FreezeRemediationRequest(review, file, saved))).GetProperty("id").GetGuid();

        // The frozen release expects the observed schema, so another change stops the plan.
        await database.ExecuteAsync("ALTER VIEW dbo.Names AS SELECT Id FROM dbo.Items");
        Assert.Equal(HttpStatusCode.BadRequest, await StatusAsync(pipeline.Admin, "/api/plans", new CreatePlanRequest(release, DeployMode.Apply, [id])));
        await database.ExecuteAsync("ALTER VIEW dbo.Names AS SELECT Name, Id, Unplanned FROM dbo.Items");
        Assert.Contains("Unplanned", await DefinitionAsync(database, "dbo.Names"));
        await pipeline.StartWorkerAsync();
        await RunAsync(pipeline, id, release);
        Assert.DoesNotContain("Unplanned", await DefinitionAsync(database, "dbo.Names"));
        Assert.Equal(["Table|dbo|Items", "View|dbo|Extra"], Findings(await CheckAsync()).Select(f => f.Key));
        Assert.Equal(1, await database.ScalarAsync("SELECT COUNT(*) FROM sys.views WHERE name = 'Extra'"));
    }

    // ---- Dependencies and impact (F26) ----

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task ImpactReportsNameWhatTheCatalogKnowsAndLabelWhatItDoesNot()
    {
        await using var pipeline = await ReviewedPipeline.StartAsync();
        var (id, database) = await pipeline.TargetAsync("Impact");
        await database.ExecuteAsync("""
            CREATE TABLE dbo.Parent(Id int NOT NULL PRIMARY KEY, Name nvarchar(200) NOT NULL);
            INSERT INTO dbo.Parent SELECT TOP (5000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), REPLICATE(N'x', 200) FROM sys.all_columns a CROSS JOIN sys.all_columns b;
            CREATE TABLE dbo.Child(Id int NOT NULL PRIMARY KEY, ParentId int NOT NULL REFERENCES dbo.Parent(Id));
            CREATE SYNONYM dbo.ParentAlias FOR dbo.Parent;
            """);
        await database.ExecuteAsync("CREATE VIEW dbo.ParentNames AS SELECT Name FROM dbo.Parent");
        await database.ExecuteAsync("CREATE PROCEDURE dbo.Elsewhere AS SELECT * FROM OtherDatabase.dbo.Remote; SELECT * FROM dbo.Missing;");
        await database.ExecuteAsync("CREATE PROCEDURE dbo.Dynamic AS EXEC (N'SELECT * FROM dbo.Parent')");
        await pipeline.MigrationAsync("0001_index.sql", "CREATE INDEX IX_Child ON dbo.Child(ParentId);");
        await pipeline.StartWorkerAsync();
        await RunAsync(pipeline, id, (await pipeline.ReleaseAsync("Index")).GetProperty("id").GetGuid());

        async Task<JsonElement> CaptureAsync(string[] roots, int depth = 1, string direction = "UsedBy", Guid? target = null, bool blocking = false) =>
            await pipeline.PostAsync(pipeline.Admin, "/api/impact", new ImpactController.CaptureRequest(target ?? id, roots, depth, direction, blocking));
        static string[] Nodes(JsonElement report) => report.GetProperty("document").GetProperty("graph").GetProperty("nodes").EnumerateArray().Select(n => n.GetProperty("key").GetString()!).Order(StringComparer.Ordinal).ToArray();

        var report = await CaptureAsync(["Table|dbo|Parent"]);
        Assert.Equal(["Synonym|dbo|ParentAlias", "Table|dbo|Child", "Table|dbo|Parent", "View|dbo|ParentNames"], Nodes(report));
        var document = report.GetProperty("document");
        // The dynamic reference is real but invisible, and the report says such gaps exist.
        Assert.Contains("Dynamic SQL", document.GetProperty("coverage").GetString());
        Assert.Equal("AvailableApproximate", document.GetProperty("sizeStatus").GetString());
        var parent = document.GetProperty("graph").GetProperty("nodes").EnumerateArray().Single(n => n.GetProperty("key").GetString() == "Table|dbo|Parent");
        Assert.Equal(5000, parent.GetProperty("approximateRows").GetInt64());
        Assert.InRange(parent.GetProperty("allocatedBytes").GetInt64(), 5000 * 400, 5000 * 400 * 3);
        Assert.Equal("NotRequested", document.GetProperty("blockingStatus").GetString());
        var duration = Assert.Single(document.GetProperty("durations").EnumerateArray());
        Assert.Equal(("0001", "Up"), (duration.GetProperty("version").GetString(), duration.GetProperty("direction").GetString()));

        var elsewhere = (await CaptureAsync(["StoredProcedure|dbo|Elsewhere", "Table|dbo|Absent"], direction: "DependsOn")).GetProperty("document").GetProperty("graph");
        Assert.Equal(["Table|dbo|Absent"], elsewhere.GetProperty("missingRoots").EnumerateArray().Select(r => r.GetString()));
        var unresolved = elsewhere.GetProperty("nodes").EnumerateArray().Where(n => n.GetProperty("unresolved").GetBoolean()).ToDictionary(n => n.GetProperty("name").GetString()!, n => n.GetProperty("external").GetBoolean());
        Assert.Equal([("Missing", false), ("Remote", true)], unresolved.OrderBy(n => n.Key).Select(n => (n.Key, n.Value)));

        // Reports are encrypted and stay with the person who asked, within their current access.
        var stored = await pipeline.ReadAsync(db => db.ImpactReports.AsNoTracking().FirstAsync());
        Assert.DoesNotContain("Parent", stored.EncryptedContent);
        var other = await pipeline.MemberAsync("Bob", "QueryUser");
        var path = $"/api/impact/{report.GetProperty("id").GetGuid()}";
        Assert.Equal(HttpStatusCode.OK, (await pipeline.Admin.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync(path)).StatusCode);
    }

    [SqlServerLoginFact]
    [Trait("Qualification", "SqlServer")]
    public async Task ABlockingSampleIsNotReportedAsEmptyWhenTheLoginCannotSeeOtherSessions()
    {
        await using var pipeline = await ReviewedPipeline.StartAsync();
        var (id, database) = await pipeline.TargetAsync("Impact");
        await database.ExecuteAsync("CREATE TABLE dbo.Busy(Id int NOT NULL PRIMARY KEY); INSERT INTO dbo.Busy VALUES (1);");
        var login = "SqlDeploy_Impact_" + Guid.NewGuid().ToString("N");
        var password = "Aa1!" + Guid.NewGuid().ToString("N");
        await database.ExecuteAsync($"CREATE LOGIN [{login}] WITH PASSWORD = '{password}'; CREATE USER [{login}] FOR LOGIN [{login}];");
        try
        {
            var restricted = await pipeline.ConnectionAsync("Restricted", new SqlConnectionStringBuilder(database.ConnectionString) { UserID = login, Password = password, IntegratedSecurity = false, Pooling = false }.ConnectionString);
            var request = new ImpactController.CaptureRequest(id, ["Table|dbo|Busy"], 1, "Both", IncludeBlocking: true);

            // Without metadata visibility there is no report at all, and no server error text.
            var denied = await pipeline.Admin.PostAsJsonAsync("/api/impact", request with { TargetId = restricted });
            Assert.Equal(HttpStatusCode.UnprocessableEntity, denied.StatusCode);
            Assert.DoesNotContain(login, await denied.Content.ReadAsStringAsync());

            await using var holder = new SqlConnection(database.ConnectionString);
            await holder.OpenAsync();
            await using var transaction = (SqlTransaction)await holder.BeginTransactionAsync();
            await using (var hold = new SqlCommand("UPDATE dbo.Busy SET Id = 1", holder, transaction)) await hold.ExecuteNonQueryAsync();
            await using var waiter = new SqlConnection(database.ConnectionString);
            await waiter.OpenAsync();
            await using var wait = new SqlCommand("SELECT COUNT(*) FROM dbo.Busy WITH (READCOMMITTEDLOCK)", waiter);
            var waiting = wait.ExecuteScalarAsync();

            async Task<JsonElement> SampleAsync(Guid target) => (await pipeline.PostAsync(pipeline.Admin, "/api/impact", request with { TargetId = target })).GetProperty("document");
            JsonElement sampled;
            var tries = 0;
            do { await Task.Delay(100); sampled = await SampleAsync(id); } while (sampled.GetProperty("blocking").GetArrayLength() == 0 && ++tries < 50);
            Assert.Equal("Sampled", sampled.GetProperty("blockingStatus").GetString());
            var sample = Assert.Single(sampled.GetProperty("blocking").EnumerateArray());
            Assert.Equal((waiter.ServerProcessId, holder.ServerProcessId), (sample.GetProperty("sessionId").GetInt32(), sample.GetProperty("blockingSessionId").GetInt32()));
            Assert.StartsWith("LCK_", sample.GetProperty("waitType").GetString());

            await database.ExecuteAsync($"GRANT VIEW DEFINITION TO [{login}]");
            Assert.Equal(HttpStatusCode.UnprocessableEntity, await StatusAsync(pipeline.Admin, "/api/impact", request with { TargetId = restricted }));
            await database.ExecuteAsync($"GRANT SELECT ON sys.sql_expression_dependencies TO [{login}]");
            var hidden = await SampleAsync(restricted);
            Assert.Equal("PermissionUnavailable", hidden.GetProperty("blockingStatus").GetString());
            Assert.Empty(hidden.GetProperty("blocking").EnumerateArray());

            await transaction.RollbackAsync();
            await waiting;
        }
        finally { await database.ExecuteAsync($"DROP USER [{login}]; DROP LOGIN [{login}];"); }
    }

    // ---- Reference data (F18) ----

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task ReferenceDataChangesAreComparedSelectedDeployedAndReversedThroughReview()
    {
        await using var pipeline = await ReviewedPipeline.StartAsync();
        var (sourceId, source) = await pipeline.TargetAsync("Source");
        var (id, destination) = await pipeline.TargetAsync("Destination");
        foreach (var database in new[] { source, destination })
            await database.ExecuteAsync("CREATE TABLE dbo.Lookup(Id int IDENTITY NOT NULL PRIMARY KEY, Code nvarchar(50) NULL, Price decimal(18,4) NOT NULL, ChangedAt datetime2 NOT NULL DEFAULT SYSUTCDATETIME())");
        await source.ExecuteAsync("SET IDENTITY_INSERT dbo.Lookup ON; INSERT INTO dbo.Lookup(Id, Code, Price) VALUES (1, N'', 1.5), (2, N'O''Brien', 2.25), (5, N'private-value', 5)");
        await destination.ExecuteAsync("SET IDENTITY_INSERT dbo.Lookup ON; INSERT INTO dbo.Lookup(Id, Code, Price) VALUES (1, NULL, 1.5), (2, N'O''Brien', 2.25), (8, N'keep', 8), (9, N'remove', 9)");
        var comparison = new ReferenceCompareRequest(sourceId, id, new ReferenceTableSpec("dbo", "Lookup", ["Id"], ["ChangedAt"], IdentityMode: "Preserve"));

        // NULL and an empty string differ; the ignored column and equal rows do not.
        var preview = await pipeline.PostAsync(pipeline.Admin, "/api/reference-data/compare", comparison);
        var changes = preview.GetProperty("changes").EnumerateArray().Select(c => (Id: c.GetProperty("id").GetString()!, Kind: c.GetProperty("kind").GetString()!, Key: c.GetProperty("key").GetString()!)).ToArray();
        Assert.Equal(["Delete", "Delete", "Insert", "Update"], changes.Select(c => c.Kind).Order());
        var selected = changes.Where(c => c.Kind != "Delete" || c.Key.Contains('9')).Select(c => c.Id).ToArray();
        string Generate(JsonElement of) => $"/api/reference-data/{of.GetProperty("id").GetGuid()}/migration";
        ReferenceDataController.GenerateRequest Request(JsonElement of, bool deletes = true) => new(of.GetProperty("fingerprint").GetString()!, selected, deletes);

        // The preview is private and encrypted, deletes are opt-in, and changed rows make it stale.
        Assert.DoesNotContain("private-value", await pipeline.ReadAsync(db => db.ReferenceDataPreviews.Select(p => p.EncryptedCapture).SingleAsync()));
        var other = await pipeline.MemberAsync("Bob", "Deployer");
        Assert.Equal(HttpStatusCode.NotFound, await StatusAsync(other, Generate(preview), Request(preview)));
        Assert.Equal(HttpStatusCode.BadRequest, await StatusAsync(pipeline.Admin, Generate(preview), Request(preview, deletes: false)));
        await source.ExecuteAsync("UPDATE dbo.Lookup SET Price = 6 WHERE Id = 5");
        Assert.Equal(HttpStatusCode.Conflict, await StatusAsync(pipeline.Admin, Generate(preview), Request(preview)));

        preview = await pipeline.PostAsync(pipeline.Admin, "/api/reference-data/compare", comparison);
        selected = preview.GetProperty("changes").EnumerateArray().Where(c => c.GetProperty("kind").GetString() != "Delete" || c.GetProperty("key").GetString()!.Contains('9')).Select(c => c.GetProperty("id").GetString()!).ToArray();
        var draft = await pipeline.PostAsync(pipeline.Admin, Generate(preview), Request(preview));
        await pipeline.PostAsync(pipeline.Admin, "/api/migrations", new SaveMigrationRequest(draft.GetProperty("fileName").GetString()!, draft.GetProperty("content").GetString()!));
        var release = (await pipeline.ReleaseAsync("Lookup")).GetProperty("id").GetGuid();
        Task<int> MatchAsync(string rows) => destination.ScalarAsync($"SELECT CASE WHEN (SELECT STRING_AGG(CONCAT(Id, ':', ISNULL(Code, 'NULL'), ':', Price), '|') WITHIN GROUP (ORDER BY Id) FROM dbo.Lookup) = N'{rows}' THEN 1 ELSE 0 END");
        const string before = "1:NULL:1.5000|2:O''Brien:2.2500|8:keep:8.0000|9:remove:9.0000";
        Assert.Equal(1, await MatchAsync(before));

        await pipeline.StartWorkerAsync();
        await RunAsync(pipeline, id, release);
        Assert.Equal(1, await MatchAsync("1::1.5000|2:O''Brien:2.2500|5:private-value:6.0000|8:keep:8.0000"));
        var logs = await pipeline.ReadAsync(db => db.DeploymentLogs.Select(l => l.Message).ToArrayAsync());
        Assert.NotEmpty(logs);
        Assert.DoesNotContain(logs, line => line.Contains("private-value"));
        await RunAsync(pipeline, id, release, DeployMode.Rollback);
        Assert.Equal(1, await MatchAsync(before));
    }

    // ---- Clone jobs (F22) ----

    private const string People = """
        CREATE TABLE dbo.People(Id int NOT NULL PRIMARY KEY, Email nvarchar(100) NOT NULL, Phone nvarchar(100) NULL, Salary decimal(18,2) NOT NULL);
        INSERT INTO dbo.People VALUES (1, N'one@private.invalid', N'private-1', 100), (2, N'two@private.invalid', NULL, 200), (3, N'three@private.invalid', N'private-3', 300);
        CREATE TABLE dbo.Orders(Id int NOT NULL PRIMARY KEY, PersonId int NOT NULL REFERENCES dbo.People(Id), Contact nvarchar(100) NOT NULL);
        INSERT INTO dbo.Orders VALUES (10, 1, N'one@private.invalid'), (30, 3, N'three@private.invalid');
        """;
    private static CreateCloneJobRequest Clone(Guid source, Guid destination, int people) => new(source, destination, [new("dbo", "People"), new("dbo", "Orders")],
        [new("dbo", "People", "Id", "Less", "Int", JsonSerializer.SerializeToElement(people + 1)), new("dbo", "Orders", "Id", "Less", "Int", JsonSerializer.SerializeToElement(31))],
        [new("dbo", "People", "Email", "Hash"), new("dbo", "People", "Phone", "Redact"), new("dbo", "People", "Salary", "Zero"), new("dbo", "Orders", "Contact", "Hash")],
        DateTime.UtcNow.AddHours(1), true, UseReadCommitted: true);

    private static async Task<JsonElement> JobAsync(ReviewedPipeline pipeline, Guid job) => await pipeline.Admin.GetFromJsonAsync<JsonElement>($"/api/clone-jobs/{job}");
    private static async Task<int> TablesAsync(SqlDatabase database, string name) => await database.ScalarAsync($"SELECT COUNT(*) FROM sys.tables WHERE name = '{name}'");
    private static async Task<int> PrivateValuesAsync(SqlDatabase database) =>
        (await TablesAsync(database, "People") == 0 ? 0 : await database.ScalarAsync("SELECT COUNT(*) FROM dbo.People WHERE Email LIKE '%private%' OR Phone LIKE '%private%' OR Salary <> 0"))
        + (await TablesAsync(database, "Orders") == 0 ? 0 : await database.ScalarAsync("SELECT COUNT(*) FROM dbo.Orders WHERE Contact LIKE '%private%'"));
    private static async Task AssertQuarantinedAsync(ReviewedPipeline pipeline, Guid job, Guid target)
    {
        var state = await JobAsync(pipeline, job);
        Assert.Equal(("Quarantined", true), (state.GetProperty("status").GetString(), state.GetProperty("quarantined").GetBoolean()));
        Assert.Equal(HttpStatusCode.Forbidden, await StatusAsync(pipeline.Admin, "/api/impact", new ImpactController.CaptureRequest(target, ["Table|dbo|People"])));
    }

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task AMaskedSubsetBecomesAvailableOnlyAfterValidationAndIsRemovedWhenItExpires()
    {
        await using var pipeline = await ReviewedPipeline.StartAsync();
        var (sourceId, source) = await pipeline.TargetAsync("Source");
        var (id, destination) = await pipeline.TargetAsync("Sandbox");
        await source.ExecuteAsync(People);
        var job = (await pipeline.PostAsync(pipeline.Admin, "/api/clone-jobs", Clone(sourceId, id, 3))).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Forbidden, await StatusAsync(pipeline.Admin, "/api/impact", new ImpactController.CaptureRequest(id, ["Table|dbo|People"])));

        await pipeline.RunCloneJobsAsync();
        Assert.Equal("Ready", (await JobAsync(pipeline, job)).GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.OK, await StatusAsync(pipeline.Admin, "/api/impact", new ImpactController.CaptureRequest(id, ["Table|dbo|People"])));
        Assert.Equal(3, await destination.ScalarAsync("SELECT COUNT(*) FROM dbo.People"));
        Assert.Equal(1, await destination.ScalarAsync("SELECT COUNT(*) FROM dbo.People WHERE Phone IS NULL"));
        Assert.Equal(0, await PrivateValuesAsync(destination));
        // The same value keeps the same hash within a job, so the relationship survives.
        Assert.Equal(2, await destination.ScalarAsync("SELECT COUNT(*) FROM dbo.Orders o JOIN dbo.People p ON p.Id = o.PersonId AND p.Email = o.Contact"));
        Assert.Equal(0, await destination.ScalarAsync("SELECT COUNT(*) FROM sys.foreign_keys WHERE is_disabled = 1 OR is_not_trusted = 1"));
        Assert.Equal(3, await source.ScalarAsync("SELECT COUNT(*) FROM dbo.People WHERE Email LIKE '%private%'"));

        await pipeline.ChangeAsync(db => db.CloneJobs.ExecuteUpdateAsync(s => s.SetProperty(j => j.ExpiresAtUtc, DateTime.UtcNow.AddSeconds(-1))));
        Assert.Equal(HttpStatusCode.Forbidden, await StatusAsync(pipeline.Admin, "/api/impact", new ImpactController.CaptureRequest(id, ["Table|dbo|People"])));
        await pipeline.RunCloneJobsAsync();
        Assert.Equal("Cleaned", (await JobAsync(pipeline, job)).GetProperty("status").GetString());
        var name = new SqlConnectionStringBuilder(destination.ConnectionString).InitialCatalog;
        Assert.Equal(0, await source.ScalarAsync($"SELECT COUNT(*) FROM sys.databases WHERE name = '{name}'"));
        Assert.Equal(3, await source.ScalarAsync("SELECT COUNT(*) FROM dbo.People"));
    }

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task ABrokenSubsetStaysQuarantinedAndCleanupNeedsTheOwnershipMarker()
    {
        await using var pipeline = await ReviewedPipeline.StartAsync();
        var (sourceId, source) = await pipeline.TargetAsync("Source");
        var (id, destination) = await pipeline.TargetAsync("Sandbox");
        await source.ExecuteAsync(People);
        // The order of person 3 has no parent in this subset, so its foreign key fails.
        var job = (await pipeline.PostAsync(pipeline.Admin, "/api/clone-jobs", Clone(sourceId, id, 2))).GetProperty("id").GetGuid();
        await pipeline.RunCloneJobsAsync();
        await AssertQuarantinedAsync(pipeline, job, id);
        Assert.Equal(0, await PrivateValuesAsync(destination));

        await destination.ExecuteAsync("""
            IF OBJECT_ID('dbo.__sql_deploy_sandbox') IS NULL CREATE TABLE dbo.__sql_deploy_sandbox(job_id uniqueidentifier NOT NULL);
            DELETE FROM dbo.__sql_deploy_sandbox;
            IF OBJECT_ID('dbo.SomeoneElses') IS NULL CREATE TABLE dbo.SomeoneElses(Id int NOT NULL);
            """);
        await pipeline.PostAsync(pipeline.Admin, $"/api/clone-jobs/{job}/cleanup", new CloneJobsController.CleanupRequest());
        await pipeline.RunCloneJobsAsync();
        var blocked = await JobAsync(pipeline, job);
        Assert.Equal(("CleanupBlocked", true), (blocked.GetProperty("status").GetString(), blocked.GetProperty("quarantined").GetBoolean()));
        Assert.Equal(1, await TablesAsync(destination, "SomeoneElses"));
    }

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task ACloneCancelledDuringItsCopyExposesNoRowsAndItsDatabaseCanBeCleanedAndRetried()
    {
        await using var pipeline = await ReviewedPipeline.StartAsync();
        var (sourceId, source) = await pipeline.TargetAsync("Source");
        var (id, destination) = await pipeline.TargetAsync("Sandbox");
        await source.ExecuteAsync(People);
        await using var holder = new SqlConnection(source.ConnectionString);
        await holder.OpenAsync();
        await using var transaction = (SqlTransaction)await holder.BeginTransactionAsync();
        await using (var hold = new SqlCommand("UPDATE dbo.People SET Salary = 1", holder, transaction)) await hold.ExecuteNonQueryAsync();

        var job = (await pipeline.PostAsync(pipeline.Admin, "/api/clone-jobs", Clone(sourceId, id, 3))).GetProperty("id").GetGuid();
        var running = pipeline.RunCloneJobsAsync();
        await Task.Delay(1500);
        Assert.Equal("Running", (await JobAsync(pipeline, job)).GetProperty("status").GetString());
        await pipeline.PostAsync(pipeline.Admin, $"/api/clone-jobs/{job}/cancel", null);
        await running.WaitAsync(TimeSpan.FromSeconds(30));
        await AssertQuarantinedAsync(pipeline, job, id);
        Assert.Equal(0, await PrivateValuesAsync(destination));
        await transaction.RollbackAsync();
        Assert.Equal(HttpStatusCode.Forbidden, await StatusAsync(pipeline.Admin, "/api/clone-jobs", Clone(sourceId, id, 3)));
        await pipeline.PostAsync(pipeline.Admin, $"/api/clone-jobs/{job}/cleanup", new CloneJobsController.CleanupRequest());
        await pipeline.RunCloneJobsAsync();
        Assert.Equal("Cleaned", (await JobAsync(pipeline, job)).GetProperty("status").GetString());

        var (freshId, fresh) = await pipeline.TargetAsync("Fresh");
        var retry = (await pipeline.PostAsync(pipeline.Admin, "/api/clone-jobs", Clone(sourceId, freshId, 3))).GetProperty("id").GetGuid();
        await pipeline.RunCloneJobsAsync();
        Assert.Equal("Ready", (await JobAsync(pipeline, retry)).GetProperty("status").GetString());
        Assert.Equal(3, await fresh.ScalarAsync("SELECT COUNT(*) FROM dbo.People"));
    }

    [SqlServerTheory]
    [Trait("Qualification", "SqlServer")]
    [InlineData("CREATE VIEW dbo.Remote AS SELECT name FROM master.sys.objects")]
    [InlineData("CREATE PROCEDURE dbo.Dynamic AS EXEC (N'SELECT Email FROM dbo.People')")]
    [InlineData("CREATE SYNONYM dbo.Remote FOR master.sys.objects")]
    public async Task ACloneWithAReferenceItCannotCheckIsRefusedWithoutRows(string sql)
    {
        await using var pipeline = await ReviewedPipeline.StartAsync();
        var (sourceId, source) = await pipeline.TargetAsync("Source");
        var (id, destination) = await pipeline.TargetAsync("Sandbox");
        await source.ExecuteAsync(People);
        await source.ExecuteAsync(sql);
        var job = (await pipeline.PostAsync(pipeline.Admin, "/api/clone-jobs", Clone(sourceId, id, 3))).GetProperty("id").GetGuid();
        await pipeline.RunCloneJobsAsync();
        await AssertQuarantinedAsync(pipeline, job, id);
        Assert.Equal(0, await PrivateValuesAsync(destination));
        Assert.Equal(0, await TablesAsync(destination, "People"));
    }
}
