using System.Text.RegularExpressions;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

// A column that was renamed looks, to a compare, like one column removed and another
// added - and adding it fails when the default constraint it carries keeps the name
// it has on the old column. The same named constraint on a differently named column
// of an otherwise identical definition is the evidence that it is one column, so it
// is renamed (sp_rename, data kept) instead of added. Without that evidence nothing
// is guessed: a bit NOT NULL DEFAULT 0 column is far too common to pair by shape.
public sealed partial class SchemaCompareService
{
    // (the destination's column, the source's column) pairs.
    internal static IReadOnlyList<(SchemaSnapshotColumn From, SchemaSnapshotColumn To)> FindColumnRenames(SchemaSnapshotObject source, SchemaSnapshotObject destination, SchemaCompareOptions options)
    {
        if (source.Type != "Table" || destination.Type != "Table" || source.Columns is null || destination.Columns is null) return [];
        var sourceNames = source.Columns.Select(column => column.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var destinationNames = destination.Columns.Select(column => column.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var pairs = new List<(SchemaSnapshotColumn From, SchemaSnapshotColumn To)>();
        foreach (var wanted in source.Columns.Where(column => column.DefaultConstraintName is not null && !destinationNames.Contains(column.Name)))
        {
            var candidates = destination.Columns.Where(column => !sourceNames.Contains(column.Name)
                && string.Equals(column.DefaultConstraintName, wanted.DefaultConstraintName, StringComparison.OrdinalIgnoreCase)
                && Same(SchemaCompareSql.AfterColumnName(column.Definition), SchemaCompareSql.AfterColumnName(wanted.Definition), options)).ToArray();
            if (candidates.Length == 1) pairs.Add((candidates[0], wanted));
        }
        // A constraint name is unique, so each column pairs once; anything else is not a rename.
        return pairs.GroupBy(pair => pair.From.Name, StringComparer.OrdinalIgnoreCase).Where(group => group.Count() == 1).Select(group => group.Single()).ToArray();
    }

    // `table` is the destination as it is just before this column is renamed, so the constraints that use the column are known.
    // sp_rename refuses a column that a CHECK constraint or a computed column refers to: a check is dropped and added again
    // around the rename, a computed column is left as a review step.
    private static string RenameColumnStatement(SchemaSnapshotObject table, SchemaSnapshotColumn from, SchemaSnapshotColumn to)
    {
        var qualified = SqlLiteral(Qualified(table));
        var rename = $"EXEC sys.sp_rename {SqlLiteral($"{Qualified(table)}.[{Escape(from.Name)}]")}, {SqlLiteral(to.Name)}, N'COLUMN';";
        var header = $"-- Column [{CommentText(from.Name)}] is [{CommentText(to.Name)}] in the source: the default constraint [{CommentText(to.DefaultConstraintName ?? string.Empty)}] is on one here and on the other there, so the column is renamed and its data kept.\n";
        bool Uses(IEnumerable<string[]> chains) => chains.Any(chain => chain.Length == 1 && chain[0].Equals(from.Name, StringComparison.OrdinalIgnoreCase));
        var computed = (table.Columns ?? []).Where(column => column != from && SchemaCompareSql.IsComputedColumn(column.Definition) && Uses(SchemaCompareSql.NameChains(SchemaCompareSql.AfterColumnName(column.Definition)))).ToArray();
        if (computed.Length > 0)
            return header + Comment($"Review: computed column {string.Join(", ", computed.Select(column => $"[{column.Name}]"))} uses [{from.Name}], which stops sp_rename. Replace it, then rename the column:", rename);
        var checks = (table.Checks ?? []).Where(check => TryParseConstraint(check, out _, out var body) && Uses(SchemaCompareSql.NameChains(body))).ToArray();
        var guard = $"IF COL_LENGTH({qualified}, {SqlLiteral(from.Name)}) IS NOT NULL AND COL_LENGTH({qualified}, {SqlLiteral(to.Name)}) IS NULL";
        if (checks.Length == 0) return header + guard + "\n    " + rename;
        // Each DDL statement that names a column runs in a batch of its own: SQL Server compiles ADD ... CHECK ([NewFlag]) before the rename has happened otherwise.
        static string Dynamic(string sql) => "EXEC sys.sp_executesql " + SqlLiteral(sql) + ";";
        var steps = checks.Select(check => TryParseConstraint(check, out var name, out _) ? Dynamic($"ALTER TABLE {Qualified(table)} DROP CONSTRAINT [{Escape(name)}];") : string.Empty)
            .Append(rename).Concat(checks.Select(check => Dynamic(AddTableConstraint(table.Schema, table.Name, SchemaCompareSql.RenameBracketedIdentifier(check, from.Name, to.Name)))));
        return header + guard + "\nBEGIN\n    BEGIN TRY\n        BEGIN TRANSACTION;\n" + string.Join("\n", steps.Select(step => "        " + step))
            + "\n        COMMIT TRANSACTION;\n    END TRY\n    BEGIN CATCH\n        IF XACT_STATE() <> 0 ROLLBACK TRANSACTION;\n        THROW;\n    END CATCH;\nEND";
    }

    // The table as it will be once the renames have run: its columns, keys, checks, foreign keys and
    // indexes name the columns by their new names, as SQL Server rewrites them.
    private static SchemaSnapshotObject ApplyColumnRenames(SchemaSnapshotObject table, IReadOnlyList<(SchemaSnapshotColumn From, SchemaSnapshotColumn To)> renames)
    {
        string Rename(string sql) => renames.Aggregate(sql, (text, pair) => SchemaCompareSql.RenameBracketedIdentifier(text, pair.From.Name, pair.To.Name));
        // In a foreign key only the columns before REFERENCES are this table's.
        string RenameForeignKey(string definition)
        {
            var references = definition.IndexOf(" REFERENCES ", StringComparison.OrdinalIgnoreCase);
            return references < 0 ? Rename(definition) : Rename(definition[..references]) + definition[references..];
        }
        var columns = table.Columns!.Select(column =>
        {
            var renamed = renames.FirstOrDefault(pair => pair.From.Name.Equals(column.Name, StringComparison.OrdinalIgnoreCase));
            return renamed.To is null
                ? column with { Definition = Rename(column.Definition) }
                : column with { Name = renamed.To.Name, Definition = $"[{Escape(renamed.To.Name)}] {SchemaCompareSql.AfterColumnName(column.Definition)}" };
        }).ToArray();
        return table with
        {
            Columns = columns, Keys = table.Keys?.Select(Rename).ToArray(), Checks = table.Checks?.Select(Rename).ToArray(),
            ForeignKeys = table.ForeignKeys?.Select(RenameForeignKey).ToArray(), Indexes = table.Indexes?.Select(Rename).ToArray()
        };
    }

    // Every name an object already uses in its schema: objects and the constraints of tables, which share the namespace.
    private static HashSet<string> NamesInUse(IReadOnlyDictionary<string, SchemaSnapshotObject> destination)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in destination.Values)
        {
            if (item.Type == "Schema") continue;
            names.Add($"{item.Schema}|{item.Name}");
            foreach (var definition in (item.Keys ?? []).Concat(item.Checks ?? []).Concat(item.ForeignKeys ?? []))
                if (TryParseConstraint(definition, out var name, out _)) names.Add($"{item.Schema}|{name}");
            foreach (var column in item.Columns ?? [])
                if (column.DefaultConstraintName is not null) names.Add($"{item.Schema}|{column.DefaultConstraintName}");
        }
        return names;
    }

    // sp_rename changes an object's name but not the text stored for it, so a renamed procedure, view,
    // function or trigger still says CREATE PROCEDURE <old name>. The object keeps the name it has now.
    private static readonly Regex ModuleHeader = new(
        @"\G(?:CREATE\s+(?:OR\s+ALTER\s+)?|ALTER\s+)(?:PROCEDURE|PROC|FUNCTION|VIEW|TRIGGER)\s+(?<name>(?:\[(?:[^\]]|\]\])+\]|""(?:[^""]|"""")+""|[\p{L}\p{N}_@#$]+)(?:\s*\.\s*(?:\[(?:[^\]]|\]\])+\]|""(?:[^""]|"""")+""|[\p{L}\p{N}_@#$]+))*)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // A script keeps the text as written when the name is right (always: false). A comparison puts both sides in
    // the same form (always: true), so only the name's identity counts and not how its header spells it.
    internal static string WithObjectName(SchemaSnapshotObject item, string text, bool always = false)
    {
        if (item.Type is not ("View" or "StoredProcedure" or "Function" or "Trigger")) return text;
        var match = ModuleHeader.Match(text, SchemaCompareSql.SkipLeadingTrivia(text));
        if (!match.Success) return text;
        var parts = SchemaCompareSql.NameChains(match.Groups["name"].Value).FirstOrDefault();
        if (!always && (parts is null || string.Equals(parts[^1], item.Name, StringComparison.OrdinalIgnoreCase)
            && (parts.Length == 1 || string.Equals(parts[^2], item.Schema, StringComparison.OrdinalIgnoreCase)))) return text;
        var name = match.Groups["name"];
        return string.Concat(text.AsSpan(0, name.Index), Qualified(item), text.AsSpan(name.Index + name.Length));
    }
}
