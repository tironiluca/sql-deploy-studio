using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;
using Xunit.Abstractions;

namespace SqlDeploy.Api.Tests;

// Real deployments to a disposable fleet, compared with what the operations report
// and a metric listener say about them. SQLDEPLOY_TEST_FLEET=40 gives the
// measurements in docs/qualification/sql-server-2022.md.
public sealed class OperationsLoadSqlTests(ITestOutputHelper output)
{
    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task TheReportAndTheMetricsDescribeWhatTheFleetDid()
    {
        var size = int.TryParse(Environment.GetEnvironmentVariable("SQLDEPLOY_TEST_FLEET"), out var configured) ? configured : 8;
        var measurements = new ConcurrentQueue<(string Name, double Value, KeyValuePair<string, object?>[] Tags)>();
        using var listener = new MeterListener { InstrumentPublished = (instrument, self) => { if (instrument.Meter.Name == OperationsTelemetry.MeterName) self.EnableMeasurementEvents(instrument); } };
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => measurements.Enqueue((instrument.Name, value, tags.ToArray())));
        listener.Start();

        var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Deployment:MaxConcurrentDeployments"] = "4" }).Build();
        await using var pipeline = await ReviewedPipeline.StartAsync(pooling: true, settings: settings);
        var targets = new List<Guid>();
        var names = new List<string>();
        for (var i = 0; i < size; i++)
        {
            var (id, database) = await pipeline.TargetAsync("Fleet " + i, "fleet");
            targets.Add(id);
            names.Add(new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(database.ConnectionString).InitialCatalog);
            // The first target fails its precheck, the second fails in its own migration.
            if (i == 0) await database.ExecuteAsync("CREATE TABLE dbo.Occupied(Id int);");
            if (i == 1) await database.ExecuteAsync("CREATE TABLE dbo.PrivateLoad(Id int);");
        }
        await pipeline.MigrationAsync("0100_load.sql", "CREATE TABLE dbo.PrivateLoad(Id int NOT NULL);\nGO\nWAITFOR DELAY '00:00:00.200';");
        var release = (await pipeline.ReleaseAsync("Load", assertions: [new("empty", "Pre", "SELECT CASE WHEN OBJECT_ID(N'dbo.Occupied') IS NULL THEN 1 ELSE 0 END", "Scalar", "Int", "Equal", "1")])).GetProperty("id").GetGuid();
        var runs = new List<Guid>();
        foreach (var target in targets) runs.Add(await pipeline.RequestAsync(release, (await pipeline.PlanAsync(release, target)).GetProperty("id").GetGuid(), target));
        foreach (var run in runs) await pipeline.ApproveAsync(run);
        // The last one is cancelled while it waits.
        await pipeline.PostAsync(pipeline.Admin, $"/api/deployments/{runs[^1]}/cancel", null);

        var clock = Stopwatch.StartNew();
        await pipeline.StartWorkerAsync();
        var outcomes = new Dictionary<Guid, string>();
        foreach (var run in runs) outcomes[run] = await pipeline.FinishAsync(run);
        var elapsed = clock.Elapsed;
        Assert.Equal(("Failed", "Failed", "Cancelled"), (outcomes[runs[0]], outcomes[runs[1]], outcomes[runs[^1]]));
        clock.Restart();
        var report = await pipeline.Admin.GetFromJsonAsync<JsonElement>("/api/operations?hours=1");
        output.WriteLine($"fleet {size}, 4 at a time: finished in {elapsed.TotalSeconds:0.0} s, report in {clock.Elapsed.TotalMilliseconds:0} ms");
        foreach (var part in new[] { "deployments", "queueWait", "approvalWait", "executionDuration", "validation", "validationDuration", "cancellation" }) output.WriteLine($"fleet {part}: {report.GetProperty(part).GetRawText()}");

        Assert.Equal("Cancelled", outcomes[runs[^1]]);
        Assert.Equal(size - 3, outcomes.Values.Count(o => o == "Succeeded"));
        foreach (var group in outcomes.Values.GroupBy(o => o)) Assert.Equal(group.Count(), report.GetProperty("deployments").GetProperty(group.Key).GetInt32());
        Assert.Equal(1, report.GetProperty("validation").GetProperty("Failed").GetInt32());
        Assert.Equal(1, report.GetProperty("cancellation").GetProperty("cancelled").GetInt32());
        Assert.False(report.GetProperty("truncated").EnumerateObject().Any(flag => flag.Value.GetBoolean()));

        // Every claimed run has one queue wait, stored and measured; a cancelled one has none.
        var attempts = await pipeline.ReadAsync(db => db.DeploymentAttempts.AsNoTracking().ToArrayAsync());
        Assert.Equal(size - 1, attempts.Length);
        Assert.All(attempts, attempt => Assert.True(attempt.QueueWaitMilliseconds >= 0));
        Assert.Equal(size - 1, report.GetProperty("queueWait").GetProperty("count").GetInt32());
        Assert.Equal(attempts.Select(a => a.CorrelationId).Order(), report.GetProperty("correlations").EnumerateArray().Select(c => c.GetProperty("correlationId").GetString()!).Order());
        // Other tests in this process may add measurements of their own.
        foreach (var attempt in attempts) Assert.Contains(measurements, m => m.Name == "sql_deploy.queue.wait" && m.Value == attempt.QueueWaitMilliseconds);
        Assert.True(measurements.Count(m => m.Name == "sql_deploy.execution.duration") >= attempts.Length);

        Assert.All(measurements.SelectMany(m => m.Tags), tag => Assert.Contains(tag.Key, new[] { "kind", "phase", "outcome" }));
        var text = report.GetRawText() + string.Join(' ', measurements.SelectMany(m => m.Tags).Select(tag => tag.Value));
        Assert.DoesNotContain("PrivateLoad", text);
        Assert.All(names, name => Assert.DoesNotContain(name, text));
    }
}
