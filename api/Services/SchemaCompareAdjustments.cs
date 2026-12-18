using System.Text;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

public sealed partial class SchemaCompareService
{
    // Renames require a real structural match. Display-only ignore options and
    // stored name overrides must never make different keys eligible for a rename.
    public static ConstraintNameMismatchView[] FindMatchingConstraintRenames(SchemaSnapshotObject source, SchemaSnapshotObject destination)
    {
        if (source.Type != "Table" || destination.Type != "Table") return [];
        var from = ReadConstraints(source, true); var to = ReadConstraints(destination, true);
        var sourceNames = from.Select(item => item.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var destinationNames = to.Select(item => item.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var available = to.Where(item => !sourceNames.Contains(item.Name)).ToList();
        var result = new List<ConstraintNameMismatchView>();
        foreach (var constraint in from.Where(item => !destinationNames.Contains(item.Name)).OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase))
        {
            var candidates = available.Where(item => item.Kind == constraint.Kind && Same(item.Body, constraint.Body, Defaults())).ToArray();
            // Duplicate equivalent constraints have no unambiguous counterpart.
            if (candidates.Length != 1 || from.Count(item => item.Kind == constraint.Kind && Same(item.Body, constraint.Body, Defaults())) != 1) continue;
            var match = candidates[0]; available.Remove(match);
            result.Add(new(constraint.Kind, constraint.Name, match.Name, SuggestConstraintName(source.Name, constraint)));
        }
        return result.ToArray();
    }

    public static ColumnOrderMismatchView? FindColumnOrderMismatch(SchemaSnapshotObject? source, SchemaSnapshotObject? destination)
    {
        if (source?.Type != "Table" || destination?.Type != "Table" || source.Columns is null || destination.Columns is null) return null;
        var from = source.Columns.Select(column => column.Name).ToArray(); var to = destination.Columns.Select(column => column.Name).ToArray();
        if (from.SequenceEqual(to, StringComparer.OrdinalIgnoreCase)) return null;
        var sameColumns = from.Length == to.Length && from.Distinct(StringComparer.OrdinalIgnoreCase).Count() == from.Length
            && to.Distinct(StringComparer.OrdinalIgnoreCase).Count() == to.Length && from.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(to);
        var sourceOnly = from.Except(to, StringComparer.OrdinalIgnoreCase).Select(name => $"[{name}]").ToArray();
        var destinationOnly = to.Except(from, StringComparer.OrdinalIgnoreCase).Select(name => $"[{name}]").ToArray();
        var differences = (sourceOnly.Length > 0 ? $" Source only: {string.Join(", ", sourceOnly)}." : "")
            + (destinationOnly.Length > 0 ? $" Destination only: {string.Join(", ", destinationOnly)}." : "");
        return new(from, to, sameColumns, sameColumns ? null : "A reorder-only script requires both tables to have the same columns." + differences
            + " Use the update script to apply column changes and match the source order.");
    }

    private static bool ChangeSource(string targetSide) => targetSide switch
    {
        "Source" => true, "Destination" => false,
        _ => throw new InvalidOperationException("Choose Source or Destination as the side to change.")
    };

    private static string[] AdjustmentKeys(IReadOnlyDictionary<string, SchemaSnapshotObject> source, IReadOnlyDictionary<string, SchemaSnapshotObject> destination, IEnumerable<string>? objectKeys)
    {
        var keys = objectKeys?.Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
            ?? throw new InvalidOperationException("Choose at least one table from the comparison.");
        if (keys.Length == 0) throw new InvalidOperationException("Choose at least one table from the comparison.");
        foreach (var key in keys)
            if (!source.TryGetValue(key, out var from) || !destination.TryGetValue(key, out var to) || from.Type != "Table" || to.Type != "Table")
                throw new InvalidOperationException($"Table '{key}' was not found on both sides. Compare again.");
        return keys.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static string SqlLiteral(string value) => "N'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
    private static string CommentText(string value) => value.ReplaceLineEndings(" ").Replace("*/", "* /", StringComparison.Ordinal);

    public static SchemaAdjustmentScriptView BuildMatchingKeyRenameScript(IReadOnlyDictionary<string, SchemaSnapshotObject> source,
        IReadOnlyDictionary<string, SchemaSnapshotObject> destination, IEnumerable<string>? objectKeys, string targetSide, string sourceLabel, string destinationLabel,
        IReadOnlyList<SchemaConstraintRenameProposal>? renames = null)
    {
        var changeSource = ChangeSource(targetSide); var target = changeSource ? source : destination;
        var label = changeSource ? sourceLabel : destinationLabel;
        var plans = new List<(SchemaSnapshotObject Table, NamedConstraint Constraint, string NewName)>();
        var proposals = (renames ?? []).ToList();
        foreach (var key in AdjustmentKeys(source, destination, objectKeys))
            foreach (var match in FindMatchingConstraintRenames(source[key], destination[key]))
            {
                var provided = proposals.Where(item => string.Equals(item.ObjectKey, key, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(item.SourceName, match.SourceName, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(item.DestinationName, match.DestinationName, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (provided.Length > 1) throw new InvalidOperationException("A constraint has more than one proposed name.");
                var newName = ValidateConstraintName(provided.Length == 1 ? provided[0].NewName : match.SuggestedName);
                if (provided.Length == 1) proposals.Remove(provided[0]);
                var oldName = changeSource ? match.SourceName : match.DestinationName;
                plans.Add((target[key], ReadConstraints(target[key], true).Single(item => item.Name == oldName), newName));
            }
        if (proposals.Count > 0) throw new InvalidOperationException("A proposed rename no longer matches the selected schemas. Compare again.");
        if (plans.Count == 0) throw new InvalidOperationException("No matching constraints with different names were found. Compare again.");
        var duplicate = plans.GroupBy(plan => plan.Table.Schema + "|" + plan.NewName, StringComparer.OrdinalIgnoreCase).FirstOrDefault(group => group.Count() > 1);
        if (duplicate is not null) throw new InvalidOperationException("More than one constraint would use the same name in a schema.");
        foreach (var plan in plans)
            if (target.Values.Any(table => string.Equals(table.Schema, plan.Table.Schema, StringComparison.OrdinalIgnoreCase)
                && ReadConstraints(table, true).Any(item => string.Equals(item.Name, plan.NewName, StringComparison.OrdinalIgnoreCase)
                    && !(string.Equals(table.Key, plan.Table.Key, StringComparison.OrdinalIgnoreCase) && string.Equals(item.Name, plan.Constraint.Name, StringComparison.OrdinalIgnoreCase)))))
                throw new InvalidOperationException($"[{plan.NewName}] is already used by another constraint in [{plan.Table.Schema}].");
        var output = new StringBuilder($"-- Rename matching constraints on {targetSide.ToUpperInvariant()}: {CommentText(label)} to use the proposed names.\n-- Generate a script for each side to give both databases the same names.\n-- Review and run through the approved deployment process.\nSET XACT_ABORT ON;\nBEGIN TRY\n    BEGIN TRANSACTION;\n");
        foreach (var group in plans.GroupBy(plan => plan.Table.Key))
            output.AppendLine(RenameScript(group.First().Table, targetSide.ToUpperInvariant(), label, group.Select(plan => (plan.Constraint, plan.NewName)), false));
        output.AppendLine("    COMMIT TRANSACTION;\nEND TRY\nBEGIN CATCH\n    IF XACT_STATE() <> 0 ROLLBACK TRANSACTION;\n    THROW;\nEND CATCH;\nGO");
        return new(targetSide, label, output.ToString(), plans.Select(plan => plan.Table.Key).Distinct().Count(),
            plans.Count(plan => !string.Equals(plan.Constraint.Name, plan.NewName, StringComparison.OrdinalIgnoreCase)));
    }

    public static SchemaAdjustmentScriptView BuildColumnOrderScript(IReadOnlyDictionary<string, SchemaSnapshotObject> source,
        IReadOnlyDictionary<string, SchemaSnapshotObject> destination, IEnumerable<string>? objectKeys, string targetSide, string sourceLabel, string destinationLabel)
    {
        var changeSource = ChangeSource(targetSide); var label = changeSource ? sourceLabel : destinationLabel;
        var output = new StringBuilder($"-- Reorder table columns on {targetSide.ToUpperInvariant()}: {CommentText(label)} to match the other side.\n-- Review and run during a maintenance window through the approved deployment process.\n-- Each table is rebuilt in its own transaction, preserving its current column definitions and rows.\n-- The script refuses unsupported metadata rather than discarding it.\n");
        var count = 0;
        foreach (var key in AdjustmentKeys(source, destination, objectKeys))
        {
            var mismatch = FindColumnOrderMismatch(source[key], destination[key]);
            if (mismatch is null) continue;
            if (!mismatch.CanReorder) throw new InvalidOperationException($"{Qualified(source[key])}: {mismatch.Reason}");
            var table = changeSource ? source[key] : destination[key];
            var desired = changeSource ? mismatch.DestinationColumns : mismatch.SourceColumns;
            output.AppendLine($"\n-- {CommentText(Qualified(table))}: {string.Join(", ", desired.Select(CommentText))}");
            output.AppendLine(ColumnOrderBatch(table.Schema, table.Name, desired)); output.AppendLine("GO"); count++;
        }
        if (count == 0) throw new InvalidOperationException("No column order differences were found. Compare again.");
        return new(targetSide, label, output.ToString(), count, count);
    }
}
