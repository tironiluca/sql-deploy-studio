using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed partial class WorkspaceHttpTests
{
    [Fact]
    public async Task McpAndQueuePollingDiagnosticsRespectWorkspaceAndEnvironmentGrants()
    {
        using var database = new TestAppDb();
        using var folder = new TempFolder();
        await using var app = await StartApp(database, folder, TestAppDb.NewCrypto());
        using var alice = McpClient(app.Services, "Alice");
        using var bob = McpClient(app.Services, "Bob");
        var owner = (await alice.GetFromJsonAsync<JsonElement>("/api/workspace/session")).GetProperty("userId").GetGuid();
        var bobId = (await bob.GetFromJsonAsync<JsonElement>("/api/workspace/session")).GetProperty("userId").GetGuid();
        using var create = await alice.PostAsJsonAsync("/api/workspace/projects", new { name = "Git Sync" });
        create.EnsureSuccessStatusCode();
        var scope = (await create.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("workspaceId").GetString()!;
        alice.DefaultRequestHeaders.Add("X-SqlDeploy-Workspace", scope);
        bob.DefaultRequestHeaders.Add("X-SqlDeploy-Workspace", scope);
        (await alice.PutAsJsonAsync("/api/workspace/members", new { userName = "Bob", role = "QueryUser" })).EnsureSuccessStatusCode();
        var rules = new PolicyRules(ActionGrants: [new(owner, null, WorkspacePermission.Query)]);
        (await alice.PutAsJsonAsync("/api/environment-policies", new { environment = "prod", rules })).EnsureSuccessStatusCode();

        var devTask = new SchemaPollingTask { WorkspaceId = scope, ActorUserId = owner, Enabled = true, EncryptedToken = "private-git-token" };
        var prodTask = new SchemaPollingTask { WorkspaceId = scope, Enabled = true };
        var otherTask = new SchemaPollingTask { WorkspaceId = "user:" + bobId, Enabled = true };
        var now = DateTime.UtcNow;
        const string commitHash = "1234567890123456789012345678901234567890";
        var pending = new SchemaPollingRun
        {
            TaskId = devTask.Id, SourceEnvironment = "dev", Status = "Pending", StartedAtUtc = now.AddDays(-2),
            AttemptCount = 2, RetryAtUtc = now.AddMinutes(5), CaptureJson = "private-sql-capture",
            Error = "Git fetch failed (1): private-upstream-error"
        };
        var publication = new SchemaPollingRun
        {
            TaskId = devTask.Id, SourceEnvironment = "dev", Status = "Published", FinishedAtUtc = now.AddMinutes(-1), CommitHash = commitHash
        };
        var prodCapture = new SchemaPollingRun { TaskId = devTask.Id, SourceEnvironment = "prod", Status = "Publishing" };
        var prodTarget = new SchemaPollingRun { TaskId = prodTask.Id, SourceEnvironment = "dev", Status = "Publishing" };
        var other = new SchemaPollingRun { TaskId = otherTask.Id, SourceEnvironment = "dev", Status = "Capturing" };
        var old = new SchemaPollingRun { TaskId = devTask.Id, SourceEnvironment = "dev", Status = "Failed", StartedAtUtc = now.AddDays(-2), FinishedAtUtc = now.AddDays(-2) };
        await using (var db = database.CreateDbContext())
        {
            foreach (var (task, environment) in new[] { (devTask, "dev"), (prodTask, "prod"), (otherTask, "dev") })
            {
                var target = new Target { WorkspaceId = task.WorkspaceId, Name = environment, Environment = environment };
                task.TargetId = target.Id;
                db.AddRange(target, task);
            }
            db.AddRange(pending, publication, prodCapture, prodTarget, other, old);
            await db.SaveChangesAsync();
        }

        var report = await McpResultAsync(bob, "tools/call", new { name = "operations.schema_polling", arguments = new { } });
        Assert.False(report.GetProperty("isError").GetBoolean());
        var data = McpDiagnosticData(report);
        Assert.Equal(scope, data.GetProperty("workspaceId").GetString());
        Assert.Equal(1, data.GetProperty("enabledTaskCount").GetInt32());
        Assert.Equal(new[] { "Pending", "Published" }, data.GetProperty("runCounts").EnumerateArray().Select(row => row.GetProperty("status").GetString()));
        Assert.Equal(commitHash, data.GetProperty("lastPublication").GetProperty("commitHash").GetString());
        var detail = Assert.Single(data.GetProperty("activeAndFailed").EnumerateArray());
        Assert.Equal(pending.Id, detail.GetProperty("id").GetGuid());
        Assert.Equal("git_fetch_failed", detail.GetProperty("issue").GetString());
        Assert.EndsWith("Z", detail.GetProperty("retryAtUtc").GetString()!);
        Assert.DoesNotContain("private-", data.GetRawText());

        var queue = Assert.Single((await bob.GetFromJsonAsync<SchemaPollingQueueItem[]>("/api/schema-polling/tasks/queue"))!);
        Assert.Equal(pending.Id, queue.Id);
        Assert.Equal("dev", queue.TaskName);
        Assert.Equal(DateTimeKind.Utc, queue.StartedAtUtc.Kind);
        Assert.Equal(HttpStatusCode.Forbidden, (await bob.PostAsJsonAsync("/api/schema-polling/tasks/run-now", new { taskIds = new[] { devTask.Id } })).StatusCode);

        var paused = new SchemaPollingTask { WorkspaceId = scope, ActorUserId = owner, TargetId = devTask.TargetId, Enabled = false };
        await using (var db = database.CreateDbContext())
        {
            db.SchemaPollingTasks.Add(paused);
            await db.SaveChangesAsync();
        }
        var request = new { taskIds = new[] { paused.Id, devTask.Id, prodTask.Id, otherTask.Id, paused.Id } };
        using var batch = await alice.PostAsJsonAsync("/api/schema-polling/tasks/run-now", request);
        Assert.Equal(HttpStatusCode.Accepted, batch.StatusCode);
        var results = (await batch.Content.ReadFromJsonAsync<SchemaPollingStartResult[]>())!;
        Assert.Equal(new[] { 202, 409, 403, 404 }, results.Select(result => result.StatusCode));
        Assert.NotNull(results[0].RunId);
        Assert.All(results.Skip(1), result => Assert.Null(result.RunId));
        Assert.Contains((await alice.GetFromJsonAsync<SchemaPollingRunView[]>($"/api/schema-polling/tasks/{paused.Id}/runs"))!, run => run.Id == results[0].RunId);

        bob.DefaultRequestHeaders.Add("X-Test-CanApprove", "false");
        Assert.DoesNotContain("operations.schema_polling", (await McpResultAsync(bob, "tools/list")).GetRawText());
        Assert.True((await McpResultAsync(bob, "tools/call", new { name = "operations.schema_polling" })).GetProperty("isError").GetBoolean());
        await app.StopAsync();
    }

    [Fact]
    public async Task McpCheckoutDiagnosticsRequirePlatformAdminAndInspectOnlyConfiguredCheckouts()
    {
        using var database = new TestAppDb();
        using var folder = new TempFolder();
        var root = Path.Combine(folder.Path, "checkouts");
        var legacy = Path.Combine(root, "poll-" + Guid.NewGuid().ToString("N"), ".git");
        Directory.CreateDirectory(legacy);
        await File.WriteAllTextAsync(Path.Combine(legacy, "object"), "1234567890");
        var managed = Path.Combine(root, "poll-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(managed);
        await File.WriteAllTextAsync(Path.Combine(managed, "active.lock"), "");
        var unrelated = Path.Combine(root, "unrelated");
        Directory.CreateDirectory(unrelated);
        await File.WriteAllTextAsync(Path.Combine(unrelated, "app.db"), "private-db");
        await using var app = await StartApp(database, folder, TestAppDb.NewCrypto());
        app.Configuration["SchemaPolling:CheckoutDirectory"] = root;
        using var alice = McpClient(app.Services, "Alice");
        using var bob = McpClient(app.Services, "Bob");

        using var anonymous = new HttpClient { BaseAddress = alice.BaseAddress };
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", id = 1, method = "tools/list" })).StatusCode);
        Assert.DoesNotContain("operations.checkout_storage", (await McpResultAsync(bob, "tools/list")).GetRawText());
        Assert.True((await McpResultAsync(bob, "tools/call", new { name = "operations.checkout_storage" })).GetProperty("isError").GetBoolean());
        var tools = (await McpResultAsync(alice, "tools/list")).GetProperty("tools").EnumerateArray();
        var tool = Assert.Single(tools, row => row.GetProperty("name").GetString() == "operations.checkout_storage");
        Assert.True(tool.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean());
        Assert.True((await McpResultAsync(alice, "tools/call", new { name = "operations.checkout_storage", arguments = new { path = folder.Path } })).GetProperty("isError").GetBoolean());

        var result = await McpResultAsync(alice, "tools/call", new { name = "operations.checkout_storage" });
        Assert.False(result.GetProperty("isError").GetBoolean());
        var report = McpDiagnosticData(result);
        Assert.True(report.GetProperty("available").GetBoolean());
        Assert.False(report.GetProperty("partial").GetBoolean());
        var counts = report.GetProperty("checkouts");
        Assert.Equal(1, counts.GetProperty("legacy").GetProperty("folders").GetInt32());
        Assert.Equal(10, counts.GetProperty("legacy").GetProperty("bytes").GetInt64());
        Assert.Equal(1, counts.GetProperty("managed").GetProperty("folders").GetInt32());
        Assert.DoesNotContain("private-db", report.GetRawText());
        Assert.True(File.Exists(Path.Combine(legacy, "object")));
        await app.StopAsync();
    }

    private static HttpClient McpClient(IServiceProvider services, string user)
    {
        var address = services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        var client = new HttpClient { BaseAddress = new Uri(address) };
        client.DefaultRequestHeaders.Add("X-Test-User", user);
        return client;
    }

    private static async Task<JsonElement> McpResultAsync(HttpClient client, string method, object? parameters = null)
    {
        using var response = await client.PostAsJsonAsync("/mcp", new { jsonrpc = "2.0", id = 1, method, @params = parameters });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("result");
    }

    private static JsonElement McpDiagnosticData(JsonElement result) => JsonSerializer.Deserialize<JsonElement>(
        result.GetProperty("content")[0].GetProperty("text").GetString()!);
}
