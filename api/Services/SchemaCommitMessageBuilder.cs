using System.Text;
using System.Text.RegularExpressions;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

// Messages describe captured metadata only. Scripts and SQL expressions never enter this renderer.
internal static class SchemaCommitMessageBuilder
{
    private const int SubjectLimit = 72;
    private const int MessageLimit = 4096;
    private sealed record Detail(string Group, string SortKey, string Text, string? Subject = null);

    internal static string Build(SchemaPollingTask task, SchemaPollingRun run, int priorVersion, bool scopeRevision,
        IReadOnlyDictionary<string, ManifestEntry> prior, IReadOnlyDictionary<string, TrackedSchemaObject> current,
        IReadOnlyList<string> added, IReadOnlyList<string> changed, IReadOnlyList<string> removed, bool layoutRevision = false, bool exporterChanged = false)
    {
        var baseline = priorVersion == 0;
        var exporterRevision = exporterChanged || priorVersion != 0 && priorVersion != 2;
        var revision = exporterRevision || scopeRevision;
        var details = new List<Detail>();
        foreach (var key in removed) details.Add(new Detail("Removed", key, "Remove " + Name(key)));
        foreach (var key in changed)
        {
            var before = prior[key].Structure;
            var after = current[key].Structure;
            var structural = before is { Version: 1 } && after is { Version: 1 }
                ? StructureChanges(key, before, after).ToArray() : [];
            if (structural.Length == 0) details.Add(new Detail("Changed", key, Name(key) + ": " + (Type(key) is "View" or "StoredProcedure" or "Function" or "Trigger" ? "definition changed" : "changed")));
            else details.AddRange(structural);
        }
        foreach (var key in added) details.Add(new Detail(baseline ? "Initial inventory" : "Added", key, (baseline ? "Initial " : "Add ") + Name(key)));

        var count = $"+{added.Count} ~{changed.Count} -{removed.Count}";
        var scope = Regex.IsMatch(task.Alias ?? "", @"^[A-Za-z0-9][A-Za-z0-9_-]{0,47}$") ? task.Alias! : task.Id.ToString("N")[..8];
        var prefix = $"schema({scope}): ";
        string action;
        if (baseline) action = $"record baseline: {current.Count} objects";
        else if (revision) action = $"revise {(exporterRevision ? "exporter" : "scope")} baseline: {current.Count} objects";
        else if (layoutRevision && added.Count + changed.Count + removed.Count == 0) action = "reorganize schema files";
        else if (added.Count + changed.Count + removed.Count == 1)
        {
            var key = added.Concat(changed).Concat(removed).Single();
            var structural = details.Where(d => d.Subject is not null).ToArray();
            action = structural.Length == 1 && changed.Count == 1 ? structural[0].Subject!
                : (added.Count == 1 ? "add " : removed.Count == 1 ? "remove " : "update ") + Name(key).ToLowerFirst();
        }
        else
        {
            var types = added.Concat(changed).Concat(removed).GroupBy(Type).OrderBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => $"{g.Count()} {TypeLabel(g.Key).ToLowerInvariant()}{(g.Count() == 1 ? "" : "s")}");
            action = "update " + string.Join(" and ", types);
        }
        var subject = prefix + action;
        if (subject.Length > SubjectLimit) subject = prefix + count + " objects";
        if (subject.Length > SubjectLimit) subject = $"schema({scope[..Math.Min(scope.Length, 16)]}): {count} objects";
        if (subject.Length > SubjectLimit) subject = $"schema: {count} objects";

        var trailers = $"Captured-At: {run.StartedAtUtc.ToUniversalTime():yyyy-MM-ddTHH:mm:ssZ}\nCapture-Task: {task.Id:D}\nCapture-Run: {run.Id:D}";
        var body = new StringBuilder().Append("Objects: ").Append(count).Append('\n');
        if (baseline) body.Append("Initial inventory: ").Append(current.Count).Append(" objects\n");
        if (exporterRevision) body.Append(exporterChanged ? "Exporter baseline revision: exporter definition changed\n" : $"Exporter baseline revision: prior format {priorVersion} -> 2\n");
        if (scopeRevision) body.Append("Scope baseline revision: selected object types changed\n");
        if (layoutRevision) body.Append("Schema layout revision: connection and object-type folders with stable filenames\n");
        var order = new[] { "Removed", "Potentially incompatible", "Added", "Changed", "Initial inventory" };
        var ordered = order.SelectMany(group => details.Where(d => d.Group == group).OrderBy(d => d.SortKey, StringComparer.Ordinal).ThenBy(d => d.Text, StringComparer.Ordinal)).ToArray();
        var shown = 0;
        string? lastGroup = null;
        foreach (var detail in ordered)
        {
            var heading = detail.Group == lastGroup ? "" : "\n" + detail.Group + ":\n";
            var line = "- " + Limit(Clean(detail.Text), 200) + "\n";
            // Reserve room for the omission count and all recovery trailers.
            if (subject.Length + 2 + body.Length + heading.Length + line.Length + 40 + trailers.Length + 2 > MessageLimit) break;
            body.Append(heading).Append(line);
            lastGroup = detail.Group;
            shown++;
        }
        if (shown < ordered.Length) body.Append("\nand ").Append(ordered.Length - shown).Append(" more entries omitted\n");
        return subject + "\n\n" + body.ToString().TrimEnd() + "\n\n" + trailers;
    }

    private static IEnumerable<Detail> StructureChanges(string key, SchemaStructure before, SchemaStructure after)
    {
        if (before.Columns is null || after.Columns is null) yield break;
        var oldColumns = before.Columns.ToDictionary(c => c.Name, StringComparer.Ordinal);
        var newColumns = after.Columns.ToDictionary(c => c.Name, StringComparer.Ordinal);
        foreach (var name in oldColumns.Keys.Except(newColumns.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
            yield return new Detail("Removed", key + name, Name(key) + ": remove column " + Clean(name), "remove column " + ShortObject(key) + "." + Clean(name));
        foreach (var name in newColumns.Keys.Except(oldColumns.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            var spec = ColumnSpec(newColumns[name]);
            yield return new Detail("Added", key + name, Name(key) + ": add column " + Clean(name) + (spec is null ? "" : " (" + spec + ")"), "add column " + ShortObject(key) + "." + Clean(name));
        }
        foreach (var name in oldColumns.Keys.Intersect(newColumns.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
        {
            var old = oldColumns[name]; var now = newColumns[name];
            if (old.Definition == now.Definition) continue;
            var oldSpec = ColumnSpec(old); var newSpec = ColumnSpec(now);
            var text = oldSpec is not null && newSpec is not null ? $"change column {Clean(name)}: {oldSpec} -> {newSpec}" : $"column {Clean(name)} definition changed";
            yield return new Detail("Potentially incompatible", key + name, Name(key) + ": " + text, "change column " + ShortObject(key) + "." + Clean(name));
        }
        if (Type(key) != "Table") yield break;
        foreach (var item in NamedChanges(key, "constraint", before.Keys, after.Keys)) yield return item;
        foreach (var item in NamedChanges(key, "constraint", before.Checks, after.Checks)) yield return item;
        foreach (var item in NamedChanges(key, "constraint", before.ForeignKeys, after.ForeignKeys)) yield return item;
        foreach (var item in NamedChanges(key, "index", before.Indexes, after.Indexes)) yield return item;
    }

    private static IEnumerable<Detail> NamedChanges(string key, string kind, IReadOnlyList<string>? before, IReadOnlyList<string>? after)
    {
        if (before is null || after is null) yield break;
        var old = before.ToDictionary(PartName, StringComparer.Ordinal);
        var now = after.ToDictionary(PartName, StringComparer.Ordinal);
        foreach (var name in old.Keys.Except(now.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
            yield return new Detail("Removed", key + kind + name, Name(key) + $": remove {kind} " + Clean(name), $"remove {kind} " + ShortObject(key) + "." + Clean(name));
        foreach (var name in now.Keys.Except(old.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal))
            yield return new Detail("Added", key + kind + name, Name(key) + $": add {kind} " + Clean(name), $"add {kind} " + ShortObject(key) + "." + Clean(name));
        foreach (var name in old.Keys.Intersect(now.Keys, StringComparer.Ordinal).Where(n => old[n] != now[n]).Order(StringComparer.Ordinal))
            yield return new Detail("Potentially incompatible", key + kind + name, Name(key) + $": {kind} " + Clean(name) + " definition changed", $"change {kind} " + ShortObject(key) + "." + Clean(name));
    }

    private static string PartName(string definition)
    {
        var match = Regex.Match(definition, @"\[(?<name>(?:[^\]]|\]\])+)\]");
        return match.Success ? match.Groups["name"].Value.Replace("]]", "]", StringComparison.Ordinal) : "unnamed";
    }

    private static string? ColumnSpec(SchemaSnapshotColumn column)
    {
        var match = Regex.Match(column.Definition, @"^\[(?:[^\]]|\]\])+\]\s+(?<type>[A-Za-z_][A-Za-z0-9_]*(?:\([A-Za-z0-9, ]+\))?)(?=\s|$).*?\b(?<null>NOT NULL|NULL)(?:\s|$)", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        return match.Success ? match.Groups["type"].Value.ToLowerInvariant() + ", " + (match.Groups["null"].Value.Equals("NULL", StringComparison.OrdinalIgnoreCase) ? "nullable" : "not null") : null;
    }

    private static string Type(string key) => key.Split('|', 3)[0];
    private static string ShortObject(string key) { var parts = key.Split('|', 3); return parts.Length == 3 ? Clean(parts[1]) + "." + Clean(parts[2]) : Clean(key); }
    private static string Name(string key) => TypeLabel(Type(key)) + " " + ShortObject(key);
    private static string TypeLabel(string type) => type switch { "StoredProcedure" => "procedure", "UserDefinedType" => "type", "TableType" => "table type", _ => type.ToLowerInvariant() };
    private static string Clean(string value) => new(value.Select(ch => char.IsControl(ch) ? ' ' : ch).ToArray());
    private static string Limit(string value, int length) => value.Length <= length ? value : value[..(length - 3)] + "...";
    private static string ToLowerFirst(this string value) => value.Length == 0 ? value : char.ToLowerInvariant(value[0]) + value[1..];
}
