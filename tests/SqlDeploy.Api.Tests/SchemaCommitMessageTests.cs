using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class SchemaCommitMessageTests
{
    private static readonly SchemaPollingTask Task = new() { Alias = "customer-db" };
    private static readonly SchemaPollingRun Run = new() { StartedAtUtc = new DateTime(2026, 9, 28, 9, 30, 0, DateTimeKind.Utc) };

    [Fact]
    public void BaselineAndExporterRevisionAreLabeledSeparately()
    {
        var current = Current("Table|sales|Invoice");
        var baseline = Build(0, new Dictionary<string, ManifestEntry>(), current, ["Table|sales|Invoice"], [], []);
        Assert.StartsWith("schema(customer-db): record baseline: 1 objects", baseline);
        Assert.Contains("Initial inventory: 1 objects", baseline);
        Assert.DoesNotContain("Add table", baseline);

        var legacy = new Dictionary<string, ManifestEntry> { ["Table|sales|Invoice"] = new("Table|sales|Invoice", "invoice.sql", "old") };
        var revision = Build(1, legacy, current, [], ["Table|sales|Invoice"], []);
        Assert.StartsWith("schema(customer-db): revise exporter baseline: 1 objects", revision);
        Assert.Contains("Exporter baseline revision", revision);
        var scopeRevision = SchemaCommitMessageBuilder.Build(Task, Run, 2, true, legacy, current, [], ["Table|sales|Invoice"], []);
        Assert.StartsWith("schema(customer-db): revise scope baseline: 1 objects", scopeRevision);
    }

    [Fact]
    public void StructuralDetailsUseMetadataAndPrioritizeRemovals()
    {
        const string key = "Table|sales|Invoice";
        var before = new SchemaStructure(1,
            [new("Amount", "[Amount] decimal(10,2) NOT NULL"), new("Old", "[Old] int NULL")],
            [], [], [], ["NONCLUSTERED INDEX [IX_Old] ([Old] ASC)"]);
        var after = new SchemaStructure(1,
            [new("Amount", "[Amount] decimal(18,2) NOT NULL"), new("Status", "[Status] nvarchar(20) NULL")],
            [], [], [], []);
        var prior = new Dictionary<string, ManifestEntry> { [key] = new(key, "file", "old", before) };
        var current = Current(key, after);
        var message = Build(2, prior, current, [], [key], []);
        Assert.Contains("remove column Old", message);
        Assert.Contains("remove index IX_Old", message);
        Assert.Contains("change column Amount: decimal(10,2), not null -> decimal(18,2), not null", message);
        Assert.Contains("add column Status (nvarchar(20), nullable)", message);
        Assert.True(message.IndexOf("Removed:", StringComparison.Ordinal) < message.IndexOf("Potentially incompatible:", StringComparison.Ordinal));
        Assert.True(message.IndexOf("Potentially incompatible:", StringComparison.Ordinal) < message.IndexOf("Added:", StringComparison.Ordinal));
        Assert.Equal(message, Build(2, prior, current, [], [key], []));
    }

    [Fact]
    public void SingleStructuralChangeNamesColumnAndOldMetadataFallsBack()
    {
        const string key = "Table|sales|Invoice";
        var before = new SchemaStructure(1, [new("Id", "[Id] int NOT NULL")], [], [], [], []);
        var after = new SchemaStructure(1, [new("Id", "[Id] int NOT NULL"), new("Status", "[Status] nvarchar(20) NULL")], [], [], [], []);
        var current = Current(key, after);
        var prior = new Dictionary<string, ManifestEntry> { [key] = new(key, "file", "old", before) };
        Assert.StartsWith("schema(customer-db): add column sales.Invoice.Status", Build(2, prior, current, [], [key], []));
        prior[key] = prior[key] with { Structure = null };
        var fallback = Build(2, prior, current, [], [key], []);
        Assert.Contains("table sales.Invoice: changed", fallback);
        Assert.DoesNotContain("add column", fallback);
    }

    [Fact]
    public void LargeChangesRetainCountsAndTrailersAndReportOmissions()
    {
        var task = new SchemaPollingTask { Alias = new string('a', 48) };
        var keys = Enumerable.Range(0, 200).Select(i => $"Table|dbo|{i:D3}{new string('Z', 200)}").ToArray();
        var current = keys.ToDictionary(k => k, k => new TrackedSchemaObject(k, "file", "hash", "script"));
        var message = SchemaCommitMessageBuilder.Build(task, Run, 2, false, new Dictionary<string, ManifestEntry>(), current, keys, [], []);
        Assert.True(message.Split('\n')[0].Length <= 72);
        Assert.True(message.Length <= 4096);
        Assert.Contains("Objects: +200 ~0 -0", message);
        Assert.Contains("Capture-Task: " + task.Id.ToString("D"), message);
        Assert.Contains("Capture-Run: " + Run.Id.ToString("D"), message);
        var shown = message.Split('\n').Count(line => line.StartsWith("- Add ", StringComparison.Ordinal));
        Assert.Contains($"and {200 - shown} more entries omitted", message);
    }

    private static Dictionary<string, TrackedSchemaObject> Current(string key, SchemaStructure? structure = null) =>
        new() { [key] = new(key, "file", "new", "CREATE TABLE [sales].[Invoice] (...)", structure) };

    private static string Build(int version, IReadOnlyDictionary<string, ManifestEntry> prior, IReadOnlyDictionary<string, TrackedSchemaObject> current,
        IReadOnlyList<string> added, IReadOnlyList<string> changed, IReadOnlyList<string> removed) =>
        SchemaCommitMessageBuilder.Build(Task, Run, version, false, prior, current, added, changed, removed);
}
