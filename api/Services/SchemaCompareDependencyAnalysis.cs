using System.Text.RegularExpressions;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

// Something to know before running an update script. "Blocked" means the script
// will fail at that point (SQL Server refuses the DROP), "Warning" that it will
// run but leave something broken or needs a look, "Info" what the script already
// handles for you. Subject is the object the issue is about, for grouping.
public sealed record ScriptIssue(string Severity, string Code, string Subject, string Message);

// CreateOrder and DropOrder are the keys of the objects the script creates or changes, and drops, in the order it runs them.
public sealed record UpdateScriptResult(string Script, IReadOnlyList<ScriptIssue> Issues, IReadOnlyList<string> CreateOrder, IReadOnlyList<string> DropOrder)
{
    internal IReadOnlyDictionary<string, SchemaSnapshotObject> ProjectedConstraints { get; init; } = new Dictionary<string, SchemaSnapshotObject>();
}

// The order a script drops objects in only helps when every dependency is
// visible to it. This looks at what is left in the destination once the script
// has run its changes and tells the reader what still points at an object the
// script drops, instead of letting the DROP fail halfway through a deployment.
public sealed partial class SchemaCompareService
{
    private static readonly Regex TriggerTable = new(@"\bON\s+(?:(\[(?:[^\]]|\]\])+\]|\w+)\s*\.\s*)?(\[(?:[^\]]|\]\])+\]|\w+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Every [schema].[name] pair the object's SQL mentions. Qualified names only:
    // a bare name could be a column or an alias, and anything bound to an object
    // (SCHEMABINDING, constraints, defaults) has to qualify it.
    private static HashSet<string> QualifiedReferences(SchemaSnapshotObject item)
    {
        var pairs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var chain in ReferencedNames(item, includeForeignKeys: true))
            for (var index = 0; index + 1 < chain.Length; index++) pairs.Add($"{chain[index]}|{chain[index + 1]}");
        return pairs;
    }

    private static bool Mentions(IEnumerable<string[]> chains, string pair) =>
        chains.Any(chain => Enumerable.Range(0, Math.Max(0, chain.Length - 1)).Any(index => string.Equals($"{chain[index]}|{chain[index + 1]}", pair, StringComparison.OrdinalIgnoreCase)));

    // The table a trigger is on. A trigger goes when its table does, so it is not a dependency of that table.
    private static (string Schema, string Name)? TriggerParent(SchemaSnapshotObject trigger)
    {
        var match = TriggerTable.Match(trigger.CreateScript[SchemaCompareSql.SkipLeadingTrivia(trigger.CreateScript)..]);
        if (!match.Success) return null;
        static string Clean(string value) => value.StartsWith('[') ? value[1..^1].Replace("]]", "]", StringComparison.Ordinal) : value;
        return (match.Groups[1].Success ? Clean(match.Groups[1].Value) : trigger.Schema, Clean(match.Groups[2].Value));
    }

    // Reports what each dropped object still has depending on it. `scripted` are
    // the objects the script creates or changes first; `dropOrder` the drops in
    // the order they run, so an object dropped earlier no longer counts.
    private static List<ScriptIssue> AnalyzeDropDependencies(IReadOnlyDictionary<string, SchemaSnapshotObject> source, IReadOnlyDictionary<string, SchemaSnapshotObject> destination,
        IReadOnlyCollection<SchemaSnapshotObject> scripted, IReadOnlyList<SchemaSnapshotObject> dropOrder)
    {
        var issues = new List<ScriptIssue>();
        if (dropOrder.Count == 0) return issues;
        // These are rewritten to the source version before any drop, which cannot mention an object only the destination has.
        var updated = scripted.Where(item => destination.ContainsKey(item.Key)).Select(item => item.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var references = destination.Values.ToDictionary(item => item.Key, QualifiedReferences, StringComparer.OrdinalIgnoreCase);
        var gone = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string severity, string code, SchemaSnapshotObject subject, string message) => issues.Add(new(severity, code, $"{subject.Type} {Qualified(subject)}", message));

        foreach (var target in dropOrder)
        {
            var pair = $"{target.Schema}|{target.Name}";
            var label = $"{target.Type} {Qualified(target)}";
            foreach (var other in destination.Values.OrderBy(item => item.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (gone.Contains(other.Key) || string.Equals(other.Key, target.Key, StringComparison.OrdinalIgnoreCase)) continue;
                var named =$"{other.Type} {Qualified(other)}";
                if (target.Type == "Schema")
                {
                    if (other.Type != "Schema" && string.Equals(other.Schema, target.Name, StringComparison.OrdinalIgnoreCase))
                        Add("Blocked", "schema-not-empty", target, $"{named} is still in schema {Qualified(target)}, which this script drops, so DROP SCHEMA will fail. Include it in the script or move it first.");
                    continue;
                }
                if (other.Type == "Table")
                {
                    AnalyzeTable(target, other, label, pair);
                    continue;
                }
                if (!references[other.Key].Contains(pair) || updated.Contains(other.Key)) continue;
                if (other.Type == "Trigger" && target.Type == "Table" && TriggerParent(other) is { } parent
                    && string.Equals(parent.Schema, target.Schema, StringComparison.OrdinalIgnoreCase) && string.Equals(parent.Name, target.Name, StringComparison.OrdinalIgnoreCase)) continue;
                if (other.Type is "View" or "Function" or "StoredProcedure" && SchemaCompareSql.HasKeyword(other.CreateScript, "SCHEMABINDING"))
                    Add("Blocked", "schema-bound-dependent", other, $"{named} is bound to {label} with SCHEMABINDING and is not changed by this script, so the DROP will fail. Drop or change {named} first.");
                else
                    Add("Warning", "dependent-left-behind", other, $"{named} still refers to {label}, which this script drops. It will fail when it runs unless it is changed too.");
            }
            gone.Add(target.Key);
        }
        return issues;

        void AnalyzeTable(SchemaSnapshotObject target, SchemaSnapshotObject table, string label, string pair)
        {
            source.TryGetValue(table.Key, out var wanted);
            var named =$"{table.Type} {Qualified(table)}";
            if (target.Type == "Table")
            {
                foreach (var key in ReferencingForeignKeys(target, destination, gone).Where(key => string.Equals(key.Table.Key, table.Key, StringComparison.OrdinalIgnoreCase)))
                    Add("Info", "foreign-key-dropped", table, $"Foreign key [{key.Name}] on {named} references {label}; the script drops the key before the table.");
                return;
            }
            if (!HasTableParts(table)) return;
            foreach (var column in table.Columns!)
            {
                var chains = SchemaCompareSql.NameChains(column.Definition).Skip(1).ToArray();
                if (target.Type is "UserDefinedType" && !SchemaCompareSql.IsComputedColumn(column.Definition) && chains.Length > 0
                    && string.Equals(chains[0][^1], target.Name, StringComparison.OrdinalIgnoreCase) && (chains[0].Length == 1 || string.Equals(chains[0][^2], target.Schema, StringComparison.OrdinalIgnoreCase)))
                {
                    Add("Blocked", "column-uses-type", table, $"Column [{column.Name}] of {named} is declared as {label}, so DROP TYPE will fail. Change the column's type first; the script leaves column type changes as review steps.");
                    continue;
                }
                if (!Mentions(chains, pair)) continue;
                if (SchemaCompareSql.IsComputedColumn(column.Definition))
                {
                    // Replaced (when the source computes it differently) or dropped by the table's own statements, which run before the drops.
                    var sourceColumn = wanted?.Columns?.FirstOrDefault(candidate => string.Equals(candidate.Name, column.Name, StringComparison.OrdinalIgnoreCase));
                    if (updated.Contains(table.Key) && (sourceColumn is null || SchemaCompareSql.IsComputedColumn(sourceColumn.Definition))) continue;
                    Add("Blocked", "computed-column-depends", table, $"Computed column [{column.Name}] of {named} uses {label}, so the DROP will fail. Replace or drop the column first.");
                }
                else if (SchemaCompareSql.SplitColumnDefault(column).Default is { } currentDefault
                    && Mentions(SchemaCompareSql.NameChains(currentDefault.Expression), pair))
                {
                    var sourceColumn = wanted?.Columns?.FirstOrDefault(candidate => string.Equals(candidate.Name, column.Name, StringComparison.OrdinalIgnoreCase));
                    if (updated.Contains(table.Key) && sourceColumn is not null && !SchemaCompareSql.IsComputedColumn(sourceColumn.Definition))
                    {
                        var sourceDefault = SchemaCompareSql.SplitColumnDefault(sourceColumn).Default;
                        var sourceChains = SchemaCompareSql.NameChains(sourceDefault?.Expression ?? string.Empty);
                        if (!Mentions(sourceChains, pair) && !sourceChains.Any(chain => chain.Length == 1 && chain[0].Equals(target.Name, StringComparison.OrdinalIgnoreCase))) continue;
                    }
                    var remove = currentDefault.Name is { } name
                        ? $"Run ALTER TABLE {Qualified(table)} DROP CONSTRAINT [{Escape(name)}]; first and add the source default afterwards if it has one."
                        : "Remove the default first and add the source default afterwards if it has one.";
                    var constraint = currentDefault.Name is { } defaultName ? $"Default constraint [{defaultName}]" : "Default constraint";
                    Add("Blocked", "default-depends", table, $"{constraint} on {named} ([{column.Name}]) uses {label}, so the DROP will fail. {remove}");
                }
            }
            foreach (var check in table.Checks!)
            {
                if (!TryParseConstraint(check, out var name, out var body) || !Mentions(SchemaCompareSql.NameChains(body), pair)) continue;
                // A check the source also has is dropped and added again with the source definition before the drops.
                if (updated.Contains(table.Key) && wanted?.Checks?.Any(candidate => TryParseConstraint(candidate, out var wantedName, out _) && string.Equals(wantedName, name, StringComparison.OrdinalIgnoreCase)) == true) continue;
                Add("Blocked", "check-depends", table, $"Check constraint [{name}] on {named} uses {label}, so the DROP will fail. Run ALTER TABLE {Qualified(table)} DROP CONSTRAINT [{Escape(name)}]; first.");
            }
        }
    }
}
