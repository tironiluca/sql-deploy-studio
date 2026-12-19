namespace SqlDeploy.Api.Models;

public sealed record SchemaSnapshotColumn(string Name, string Definition, string? DefaultConstraintName = null);

public sealed record SchemaSnapshotObject(string Key, string Schema, string Name, string Type, string Definition, string CreateScript, IReadOnlyList<SchemaSnapshotColumn>? Columns = null,
    IReadOnlyList<string>? Keys = null, IReadOnlyList<string>? Checks = null, IReadOnlyList<string>? ForeignKeys = null, IReadOnlyList<string>? Indexes = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? Engine = null);
