using System.Text.Json;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class SchemaCompareRuleMatrixTests
{
    public sealed record RuleCase(string Name, string[]? RequiredFlags, string Source, string Destination);
    private static readonly string[] Flags = ["ignoreCase", "ignoreWhitespace", "ignoreComments", "ignoreIdentifierDelimiters", "ignoreDefaultSchemaQualifiers",
        "ignoreColumnCollation", "ignoreIdentitySeed", "ignoreIncrement", "ignoreWithNocheckOnCheckConstraints", "ignoreWithNocheckOnForeignKeys", "ignoreCheckConstraintValueOrder"];
    public static IEnumerable<object[]> Cases() => JsonSerializer.Deserialize<RuleCase[]>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "schema-compare-rules.json")),
        new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!.Select(item => new object[] { item.Name, item });

    [Theory]
    [MemberData(nameof(Cases))]
    public void EveryFlagCombinationAppliesOnlyItsSelectedRules(string name, RuleCase item)
    {
        var source = new SchemaSnapshotObject("View|dbo|Sample", "dbo", "Sample", "View", item.Source, item.Source);
        var destination = source with { Definition = item.Destination, CreateScript = item.Destination };
        var from = new Dictionary<string, SchemaSnapshotObject> { [source.Key] = source };
        var to = new Dictionary<string, SchemaSnapshotObject> { [destination.Key] = destination };
        for (var mask = 0; mask < 1 << Flags.Length; mask++)
        {
            var enabled = Flags.Where((_, index) => (mask & (1 << index)) != 0).ToHashSet();
            var options = new SchemaCompareOptions(enabled.Contains("ignoreCase"), enabled.Contains("ignoreWhitespace"), enabled.Contains("ignoreComments"),
                enabled.Contains("ignoreIdentifierDelimiters"), "dbo", enabled.Contains("ignoreDefaultSchemaQualifiers"), enabled.Contains("ignoreColumnCollation"),
                enabled.Contains("ignoreIdentitySeed"), enabled.Contains("ignoreIncrement"), enabled.Contains("ignoreWithNocheckOnCheckConstraints"), enabled.Contains("ignoreWithNocheckOnForeignKeys"), enabled.Contains("ignoreCheckConstraintValueOrder"));
            var identical = item.RequiredFlags is not null && item.RequiredFlags.All(enabled.Contains);
            var result = Assert.Single(SchemaCompareService.Compare(from, to, options));
            Assert.True(result.Status == (identical ? "Identical" : "Different"), $"{name}; enabled: {string.Join(", ", enabled)}; actual: {result.Status}");
            Assert.Equal(!identical, result.CanGenerateUpdate);
            var script = SchemaCompareService.BuildUpdateScript(from, to, null, false, options);
            Assert.Equal(!identical, script.Contains("-- View [dbo].[Sample]"));
        }
    }
}
