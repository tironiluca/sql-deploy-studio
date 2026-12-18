using System.Text.Json;
using SqlDeploy.Api.Services;

namespace SqlDeploy.Api.Models;

public sealed record SchemaPollingOptions(string[]? ObjectTypes = null, SchemaCompareOptions? Comparison = null, bool IgnoreDefaultConstraintNames = true)
{
    public static SchemaCompareOptions DefaultComparison => new(false, false, false, true, "dbo", false, true);

    public SchemaPollingOptions Validate()
    {
        var types = ObjectTypes ?? SchemaCompareService.SupportedObjectTypes;
        if (types.Length == 0 || types.Any(type => !SchemaCompareService.SupportedObjectTypes.Contains(type, StringComparer.Ordinal)))
            throw new InvalidOperationException("Choose at least one supported schema object type.");
        var comparison = Comparison ?? DefaultComparison;
        if (comparison.IgnoreDefaultSchemaQualifiers && string.IsNullOrWhiteSpace(comparison.DefaultSchema))
            throw new InvalidOperationException("Enter the default schema name to ignore its qualifiers.");
        return this with { ObjectTypes = types.Distinct(StringComparer.Ordinal).ToArray(), Comparison = comparison };
    }

    public static SchemaPollingOptions Read(string? json) => (json is null ? new() : JsonSerializer.Deserialize<SchemaPollingOptions>(json) ?? new()).Validate();
}
