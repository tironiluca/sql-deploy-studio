using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;
using Xunit;
using SqlDatabase = SqlDeploy.Api.Tests.MigrationIntegritySqlTests.Database;

namespace SqlDeploy.Api.Tests;

// The HTTP API, planner, deployment worker and scheduler running together on a
// file store, against disposable SQL Server databases. Requests are made as named
// test users. The worker starts only when a test asks for it, so a test can change
// something between approval and execution.
internal sealed class ReviewedPipeline : IAsyncDisposable
{
    private readonly WorkClaimTests.Store store;
    private readonly TempFolder content = new();
    private readonly CryptoService crypto = TestAppDb.NewCrypto();
    private readonly List<SqlDatabase> databases = [];
    private readonly Dictionary<string, HttpClient> clients = new(StringComparer.Ordinal);
    private WebApplication app = null!;
    private DeploymentWorker? worker;

    public string Workspace { get; private set; } = "";
    public Uri Address { get; private set; } = null!;
    public HttpClient Admin => As("Alice");

    private readonly IConfiguration? settings;

    private ReviewedPipeline(bool pooling, IConfiguration? settings) => (store, this.settings) = (new(pooling), settings);

    public static async Task<ReviewedPipeline> StartAsync(bool pooling = false, IConfiguration? settings = null)
    {
        var pipeline = new ReviewedPipeline(pooling, settings);
        await pipeline.StartHostAsync();
        var project = await pipeline.PostAsync(pipeline.Admin, "/api/workspace/projects", new { name = "Qualification" });
        pipeline.Workspace = project.GetProperty("workspaceId").GetString()!;
        foreach (var client in pipeline.clients.Values) client.Dispose();
        pipeline.clients.Clear();
        return pipeline;
    }

    private async Task StartHostAsync()
    {
        app = await WorkspaceHttpTests.StartApp(store, content, crypto, configure: services =>
        {
            services.AddSingleton<DeploymentPlanner>();
            if (settings is not null) services.AddSingleton(settings);
        });
        Address = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
    }

    // Stops the host and worker and starts new ones on the same store.
    public async Task RestartAsync()
    {
        await StopHostAsync();
        await StartHostAsync();
    }

    private async Task StopHostAsync()
    {
        await StopWorkerAsync();
        foreach (var client in clients.Values) client.Dispose();
        clients.Clear();
        await app.StopAsync();
        await app.DisposeAsync();
    }

    public HttpClient As(string user)
    {
        if (clients.TryGetValue(user, out var existing)) return existing;
        var client = new HttpClient { BaseAddress = Address };
        client.DefaultRequestHeaders.Add("X-Test-User", user);
        if (Workspace.Length > 0) client.DefaultRequestHeaders.Add("X-SqlDeploy-Workspace", Workspace);
        return clients[user] = client;
    }

    // A user must have signed in once before an administrator can add them.
    public async Task<HttpClient> MemberAsync(string user, string role)
    {
        using (var signIn = new HttpClient { BaseAddress = Address })
        {
            signIn.DefaultRequestHeaders.Add("X-Test-User", user);
            await signIn.GetAsync("/api/workspace/session");
        }
        var response = await Admin.PutAsJsonAsync("/api/workspace/members", new { userName = user, role });
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return As(user);
    }

    public Task StartWorkerAsync()
    {
        worker = new DeploymentWorker(app.Services.GetRequiredService<DeploymentWorkStore>(), app.Services.GetRequiredService<DeploymentWorkSignal>(),
            app.Services.GetRequiredService<DeploymentService>(), app.Services.GetRequiredService<IConfiguration>());
        return worker.StartAsync(default);
    }

    public async Task StopWorkerAsync()
    {
        if (worker is null) return;
        await worker.StopAsync(default);
        worker.Dispose();
        worker = null;
    }

    // One scheduler tick at a chosen time, so observation periods need no waiting.
    public async Task TickSchedulerAsync(DateTime utcNow)
    {
        using var scheduler = new DeploymentSchedulerWorker(store, app.Services.GetRequiredService<DeploymentService>(), new RecordingNotifier(),
            app.Services.GetRequiredService<IConfiguration>());
        await scheduler.RunDueAsync(utcNow, default);
    }

    // One pass of a new delivery worker, as after a restart of the process.
    public async Task<int> DeliverAsync(IScopedNotificationTransport transport, DateTime utcNow)
    {
        using var delivery = new NotificationDeliveryWorker(store, crypto, transport, NullLogger<NotificationDeliveryWorker>.Instance);
        return await delivery.RunOnceAsync(utcNow);
    }

    public async Task<(Guid Id, SqlDatabase Database)> TargetAsync(string name, string environment = "")
    {
        var database = await SqlDatabase.CreateAsync(SqlServerQualification.Connection);
        databases.Add(database);
        var target = await PostAsync(Admin, "/api/targets", new CreateTargetDto(name, database.ConnectionString, [], Environment: environment, AllowBackgroundUse: true));
        return (target.GetProperty("id").GetGuid(), database);
    }

    // A second connection to a database that already exists, for example with a restricted login.
    public async Task<Guid> ConnectionAsync(string name, string connectionString) =>
        (await PostAsync(Admin, "/api/targets", new CreateTargetDto(name, connectionString, [], AllowBackgroundUse: true))).GetProperty("id").GetGuid();

    // Runs every clone or cleanup job that is due, then returns.
    public async Task RunCloneJobsAsync()
    {
        using var clones = new CloneJobWorker(store, crypto, app.Services.GetRequiredService<DatabaseCloneService>(), NullLogger<CloneJobWorker>.Instance);
        while (true)
        {
            await using var db = store.CreateDbContext();
            if (await CloneJobWorker.ClaimAsync(db, DateTime.UtcNow) is not { } job) return;
            await clones.ExecuteJobAsync(job, default);
        }
    }

    public async Task MigrationAsync(string file, string up, string down = "") =>
        await PostAsync(Admin, "/api/migrations", new SaveMigrationRequest(file, $"-- +migrate Up\n{up}\n-- +migrate Down\n{down}\n"));

    public Task<JsonElement> ReleaseAsync(string name, string[]? versions = null, ReleaseAssertion[]? assertions = null, string[]? schemaKeys = null) =>
        PostAsync(Admin, "/api/releases", new FreezeReleaseRequest(name, versions, Assertions: assertions, SchemaPreconditionKeys: schemaKeys));

    public Task<JsonElement> PlanAsync(Guid release, params Guid[] targets) =>
        PostAsync(Admin, "/api/plans", new CreatePlanRequest(release, DeployMode.Apply, targets));

    public async Task<Guid> RequestAsync(Guid release, Guid plan, params Guid[] targets) =>
        (await PostAsync(Admin, "/api/deployments", new DeploymentRequest(DeployMode.Apply, targets, [], null, ReleaseId: release, PlanId: plan)))
        .GetProperty("deploymentId").GetGuid();

    // Freezes, plans and requests an Apply in one step.
    public async Task<Guid> SubmitAsync(string name, ReleaseAssertion[]? assertions, params Guid[] targets)
    {
        var release = (await ReleaseAsync(name, assertions: assertions)).GetProperty("id").GetGuid();
        return await RequestAsync(release, (await PlanAsync(release, targets)).GetProperty("id").GetGuid(), targets);
    }

    public Task ApproveAsync(Guid deployment, HttpClient? reviewer = null) => PostAsync(reviewer ?? Admin, $"/api/deployments/{deployment}/approve", null);

    public async Task<string> StatusAsync(Guid deployment) =>
        (await Admin.GetFromJsonAsync<JsonElement>($"/api/deployments/{deployment}/status")).GetProperty("status").GetString()!;

    public async Task<string> FinishAsync(Guid deployment)
    {
        var elapsed = Stopwatch.StartNew();
        while (true)
        {
            var status = await Admin.GetFromJsonAsync<JsonElement>($"/api/deployments/{deployment}/status");
            if (status.GetProperty("terminal").GetBoolean()) return status.GetProperty("status").GetString()!;
            if (elapsed.Elapsed > TimeSpan.FromSeconds(60)) throw new TimeoutException($"Deployment stayed {status.GetProperty("status").GetString()}.");
            await Task.Delay(100);
        }
    }

    public async Task<JsonElement> EvidenceAsync(Guid deployment) => await Admin.GetFromJsonAsync<JsonElement>($"/api/deployments/{deployment}/evidence");

    public async Task<T> ReadAsync<T>(Func<AppDbContext, Task<T>> read) { await using var db = store.CreateDbContext(); return await read(db); }
    public async Task ChangeAsync(Func<AppDbContext, Task> change) { await using var db = store.CreateDbContext(); await change(db); await db.SaveChangesAsync(); }

    public async Task<JsonElement> PostAsync(HttpClient client, string path, object? body)
    {
        var response = await client.PostAsJsonAsync(path, body);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{path}: {(int)response.StatusCode} {text}");
        return text.Length == 0 ? default : JsonSerializer.Deserialize<JsonElement>(text);
    }

    public async ValueTask DisposeAsync()
    {
        await StopHostAsync();
        foreach (var database in databases) await database.DisposeAsync();
        store.Dispose();
        content.Dispose();
    }
}
