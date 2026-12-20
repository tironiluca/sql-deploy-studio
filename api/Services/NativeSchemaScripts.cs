using System.Text;
using System.Text.RegularExpressions;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

// Native DDL must never enter the T-SQL normalizer, constraint rewriter or
// batch splitter. Compare catalog output exactly, including quoted names.
internal static class NativeSchemaScripts
{
    internal static bool IsNative(IReadOnlyDictionary<string, SchemaSnapshotObject> source,
        IReadOnlyDictionary<string, SchemaSnapshotObject> destination)
    {
        var engines = source.Values.Concat(destination.Values).Select(o => o.Engine ?? DatabaseEngines.SqlServer)
            .Distinct(StringComparer.Ordinal).Take(2).ToArray();
        if (engines.Length > 1 || engines.Length == 1 && !DatabaseEngines.IsSupported(engines[0]))
            throw new InvalidOperationException(NativeSchema.DifferentEngines);
        return engines.Length == 1 && engines[0] != DatabaseEngines.SqlServer;
    }

    internal static IReadOnlyList<SchemaObjectView> Compare(IReadOnlyDictionary<string, SchemaSnapshotObject> source,
        IReadOnlyDictionary<string, SchemaSnapshotObject> destination)
    {
        return source.Keys.Union(destination.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(key =>
        {
            source.TryGetValue(key, out var from);
            destination.TryGetValue(key, out var to);
            var item = from ?? to!;
            var status = from is null ? "DestinationOnly" : to is null ? "SourceOnly" :
                from.Definition == to.Definition ? "Identical" : "Different";
            return new SchemaObjectView(key, item.Schema, item.Name, item.Type, from?.Definition, to?.Definition,
                status, from is not null && status != "Identical");
        }).ToArray();
    }

    internal static UpdateScriptResult Build(IReadOnlyDictionary<string, SchemaSnapshotObject> source,
        IReadOnlyDictionary<string, SchemaSnapshotObject> destination, IEnumerable<string>? keys, bool includeDrops, bool blockLoss)
    {
        var selected = keys?.ToHashSet(StringComparer.Ordinal);
        var changes = Compare(source, destination).Where(o => o.Status != "Identical" && (selected is null || selected.Contains(o.Key))).ToArray();
        var output = new StringBuilder("-- Native schema changes. Review dependencies and test in a disposable database before applying.\n");
        var issues = new List<ScriptIssue>();
        var creates = new List<string>();
        var drops = new List<string>();
        if (changes.Length > 1) issues.Add(new("Warning", "native-order", "",
            "Objects are grouped by type. Review foreign keys and dependencies between objects before execution."));
        foreach (var change in changes.OrderBy(o => o.Status == "DestinationOnly" ? 100 - Priority(o.Type) : Priority(o.Type)))
        {
            var removed = change.Status == "DestinationOnly";
            if (removed && !includeDrops) continue;
            var item = removed ? destination[change.Key] : source[change.Key];
            var loss = removed && item.Type == "Table";
            string? script = change.Status switch
            {
                "DestinationOnly" => Drop(item),
                "SourceOnly" => item.CreateScript,
                _ when item.Type == "View" => Regex.Replace(item.CreateScript, "^CREATE (?!OR REPLACE )", "CREATE OR REPLACE ", RegexOptions.IgnoreCase),
                _ when item.Type is "StoredProcedure" or "Function" && item.Engine == DatabaseEngines.PostgreSql
                    && item.CreateScript.StartsWith("CREATE OR REPLACE ", StringComparison.OrdinalIgnoreCase) => item.CreateScript,
                _ when item.Type == "Table" => Alter(item, destination[change.Key], includeDrops, out loss),
                _ => null
            };
            if (script is null || loss && blockLoss)
            {
                var message = loss && blockLoss ? "Possible data loss is blocked." : "This change requires a manually reviewed native migration.";
                issues.Add(new("Blocked", loss && blockLoss ? "data-loss" : "manual-change", item.Key, message));
                output.AppendLine("-- Review " + Regex.Replace(item.Key, @"[\r\n]", " ") + ". " + message);
                continue;
            }
            if (loss) issues.Add(new("Warning", "data-loss", item.Key, "This operation removes stored table data."));
            (removed ? drops : creates).Add(item.Key);
            output.AppendLine(script);
        }
        // Never return a partially applicable script when one selection is blocked.
        if (issues.Any(i => i.Severity == "Blocked"))
            return new("-- Review blocked changes in the issues list. No statements were generated.", issues, [], []);
        return new(output.ToString(), issues, creates, drops);
    }

    private static int Priority(string type) => type switch
    {
        "Schema" => 0, "UserDefinedType" => 1, "Sequence" => 2, "Table" => 3,
        "Function" => 4, "View" => 5, "StoredProcedure" => 6, "Trigger" => 7, _ => 8
    };

    private static string Qualified(SchemaSnapshotObject item)
    {
        var name = NativeSql.Quote(item.Engine!, item.Name);
        return item.Schema.Length == 0 ? name : NativeSql.Quote(item.Engine!, item.Schema) + "." + name;
    }

    private static string? Drop(SchemaSnapshotObject item)
    {
        var keyword = item.Type switch
        {
            "UserDefinedType" when item.CreateScript.StartsWith("CREATE DOMAIN ", StringComparison.Ordinal) => "DOMAIN",
            "UserDefinedType" => "TYPE", "StoredProcedure" => "PROCEDURE",
            "Trigger" when item.Engine == DatabaseEngines.PostgreSql => null,
            "Trigger" or "Table" or "View" or "Function" or "Schema" or "Sequence" => item.Type.ToUpperInvariant(),
            _ => null
        };
        return keyword is null ? null : $"DROP {keyword} {Qualified(item)};";
    }

    // Only alter unambiguous single-line column declarations in the exact
    // CREATE TABLE layout produced by our native catalog. Refuse changes to
    // existing columns, constraints, indexes, table options or expressions.
    private static string? Alter(SchemaSnapshotObject desired, SchemaSnapshotObject current, bool allowDrops, out bool loss)
    {
        loss = false;
        static string[] Lines(string script) => script.Replace("\r\n", "\n").Split('\n').Select(l => l.TrimEnd(',')).ToArray();
        var before = Lines(current.CreateScript);
        var after = Lines(desired.CreateScript);
        if (before.Length < 3 || after.Length < 3 || before[0] != after[0] || !before[0].EndsWith('(')) return null;
        var adding = after.Length > before.Length;
        var shorter = adding ? before : after;
        var longer = adding ? after : before;
        var at = 1;
        while (at < shorter.Length && shorter[at] == longer[at]) at++;
        var count = longer.Length - shorter.Length;
        if (count == 0 || !shorter.Skip(at).SequenceEqual(longer.Skip(at + count))) return null;
        if (!adding && !allowDrops) return null;
        // Only append columns, before the constraints. Removing another column
        // or inserting in the middle needs a reviewed backfill/order plan.
        if (at >= shorter.Length || !Regex.IsMatch(shorter[at], @"^(\)|  (CONSTRAINT|PRIMARY KEY|KEY|UNIQUE KEY|CHECK) )")) return null;
        if (longer.Any(l => l.Contains("/*") || l.Contains("--") || l.Contains('\\') || l.Count(c => c == '\'') % 2 != 0)) return null;
        var statements = new List<string>();
        foreach (var line in longer.Skip(at).Take(count))
        {
            var match = Regex.Match(line, """^  (?<name>[a-zA-Z_][a-zA-Z0-9_]*|"(?:""|[^"])+"|`(?:``|[^`])+`) [a-zA-Z][a-zA-Z0-9_ ]*(?:\([0-9, ]+\))?(?: (?:NOT )?NULL)?$""");
            if (!match.Success || line.StartsWith("  CONSTRAINT ", StringComparison.Ordinal)) return null;
            var operation = adding ? "ADD COLUMN " + line.TrimStart() : "DROP COLUMN " + match.Groups["name"].Value;
            statements.Add($"ALTER TABLE {Qualified(desired)} {operation};");
        }
        loss = !adding;
        return string.Join("\n", statements);
    }
}
