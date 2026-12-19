using System.Text.Json;
using System.Text.Json.Nodes;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

// Everything needed to understand or reproduce a schema compare without access
// to the databases: both captured schemas, how they compare, the update script
// and what is wrong with it, and - for a live database - what its system views
// say next to what the compare captured. Connection strings are never included.
public static class SchemaCompareExport
{
    public const string Format = "sql-deploy-schema-compare-export";

    // One side of the compare. Live is only read for a connection, never for a stored snapshot.
    public sealed record Side(string Label, string Kind, IReadOnlyDictionary<string, SchemaSnapshotObject> Objects, LiveCatalog? Live = null, string? LiveError = null, string Engine = DatabaseEngines.SqlServer);

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    public static byte[] Build(Side source, Side destination, IEnumerable<string>? objectKeys, bool includeDrops, IEnumerable<string>? objectTypes,
        SchemaCompareOptions? options, SchemaCompareService.ConstraintNameOverrides? overrides, string user, DateTime nowUtc)
    {
        var keys = objectKeys?.ToArray();
        var comparison = SchemaCompareService.Compare(source.Objects, destination.Objects, options, overrides);
        var counts = comparison.GroupBy(item => item.Status).ToDictionary(group => group.Key, group => group.Count());

        // The script is the part most likely to be what is being reported, but a failure to build it is a finding too.
        UpdateScriptResult? script = null; string? scriptError = null;
        try { script = SchemaCompareService.BuildUpdateScriptWithIssues(source.Objects, destination.Objects, keys, includeDrops, options, overrides); }
        catch (Exception exception) { scriptError = exception.Message; }

        var diagnostics = new JsonObject();
        if (destination.Live is { } live && destination.Objects.Values.Any(item => item.Type == "Table"))
        {
            var missing = SchemaCompareService.ForeignKeysMissingFromSnapshot(destination.Objects, live);
            diagnostics["destinationForeignKeysNotCaptured"] = Node(missing);
            diagnostics["destinationForeignKeysNotCapturedNote"] = missing.Length == 0
                ? "Every foreign key in the destination database was captured by the compare."
                : "These foreign keys exist in the destination database but were not in the schema the compare captured, so the update script does not know about them.";
        }
        if (source.Live is { } sourceLive && source.Objects.Values.Any(item => item.Type == "Table"))
            diagnostics["sourceForeignKeysNotCaptured"] = Node(SchemaCompareService.ForeignKeysMissingFromSnapshot(source.Objects, sourceLive));

        var document = new JsonObject
        {
            ["format"] = Format,
            ["version"] = 1,
            ["generatedAtUtc"] = nowUtc.ToString("O"),
            ["generatedBy"] = user,
            ["application"] = Node(new { name = "SQL Deploy", version = typeof(SchemaCompareService).Assembly.GetName().Version?.ToString() }),
            ["notice"] = "This file holds the definitions of the compared objects (tables, views, procedures, functions...) from both sides, but no connection strings or table data. Share it only where those definitions may be seen.",
            ["request"] = Node(new
            {
                source = new { label = source.Label, kind = source.Kind },
                destination = new { label = destination.Label, kind = destination.Kind },
                objectTypes = objectTypes?.ToArray(),
                objectKeys = keys,
                includeDrops,
                options
            }),
            ["summary"] = Node(new
            {
                objects = comparison.Count,
                identical = counts.GetValueOrDefault("Identical"),
                different = counts.GetValueOrDefault("Different"),
                sourceOnly = counts.GetValueOrDefault("SourceOnly"),
                destinationOnly = counts.GetValueOrDefault("DestinationOnly"),
                blocked = script?.Issues.Count(issue => issue.Severity == "Blocked") ?? 0,
                warnings = script?.Issues.Count(issue => issue.Severity == "Warning") ?? 0
            }),
            ["updateScript"] = Node(new
            {
                text = script?.Script,
                error = scriptError,
                issues = script?.Issues,
                createOrder = script?.CreateOrder,
                dropOrder = script?.DropOrder
            }),
            ["diagnostics"] = diagnostics,
            ["comparison"] = Node(comparison.Select(item => new
            {
                item.Key, item.Type, item.Status, item.CanGenerateUpdate, item.NameMismatches, item.RenameMismatches, item.ColumnOrderMismatch
            })),
            ["liveCatalog"] = Node(new
            {
                source = source.Live is null && source.LiveError is null ? null : new { catalog = source.Live, error = source.LiveError },
                destination = destination.Live is null && destination.LiveError is null ? null : new { catalog = destination.Live, error = destination.LiveError }
            }),
            // Same shape as a stored schema snapshot (default property casing), so each list loads back as one.
            ["source"] = SideNode(source),
            ["destination"] = SideNode(destination)
        };
        return JsonSerializer.SerializeToUtf8Bytes(document, Indented);
    }

    private static JsonNode? Node<T>(T value) => JsonSerializer.SerializeToNode(value, Web);

    private static JsonObject SideNode(Side side) => new()
    {
        ["label"] = side.Label,
        ["kind"] = side.Kind,
        ["engine"] = side.Engine,
        ["objects"] = JsonSerializer.SerializeToNode(side.Objects.Values.OrderBy(item => item.Key, StringComparer.OrdinalIgnoreCase).ToList())
    };
}
