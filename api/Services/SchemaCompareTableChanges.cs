using System.Text.RegularExpressions;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

public sealed partial class SchemaCompareService
{
    private sealed record TableConstraint(string Name, string Kind, string Body, bool Untrusted, bool Disabled)
    {
        public string Definition => $"CONSTRAINT [{Escape(Name)}] {Kind} {Body}";
        public string CatalogDefinition => $"CONSTRAINT [{Escape(Name)}] {Kind}{(Untrusted ? " NOT TRUSTED" : "")}{(Disabled ? " DISABLED" : "")} {Body}";
    }

    private static TableConstraint? ParseTableConstraint(string definition)
    {
        if (!TryParseConstraint(definition, out var name, out var body)) return null;
        var match = Regex.Match(body, @"^(CHECK|FOREIGN KEY|PRIMARY KEY|UNIQUE)( NOT TRUSTED)?( DISABLED)?\s+(.*)$", RegexOptions.Singleline | RegexOptions.CultureInvariant);
        return match.Success ? new(name, match.Groups[1].Value, match.Groups[4].Value, match.Groups[2].Success, match.Groups[3].Success) : null;
    }

    private static string AddTableConstraint(string schema, string table, string definition)
    {
        var constraint = ParseTableConstraint(definition);
        if (constraint is null) return $"ALTER TABLE {Qualified(schema, table)} ADD {definition};";
        var statement = $"ALTER TABLE {Qualified(schema, table)}{(constraint.Untrusted ? " WITH NOCHECK" : "")} ADD {constraint.Definition};";
        if (constraint.Disabled) statement += $"\nALTER TABLE {Qualified(schema, table)} NOCHECK CONSTRAINT [{Escape(constraint.Name)}];";
        return statement;
    }

    private static string AtomicTableChange(IEnumerable<string> statements) =>
        // A lower execution scope also makes DDL compilation errors catchable.
        "BEGIN TRY\n    BEGIN TRANSACTION;\n    EXEC sys.sp_executesql " + SqlLiteral(string.Join("\n", statements)) + ";"
        + "\n    COMMIT TRANSACTION;\nEND TRY\nBEGIN CATCH\n    IF XACT_STATE() <> 0 ROLLBACK TRANSACTION;\n    THROW;\nEND CATCH;";

    private static string? ColumnDefaultChange(SchemaSnapshotObject table, string columnName,
        SchemaCompareSql.ColumnDefault? desired, SchemaCompareSql.ColumnDefault? current,
        SchemaCompareOptions options, ConstraintNameOverrides? overrides)
    {
        if (desired is null && current is null) return null;
        if (desired is not null && current is not null && Same(desired.Expression, current.Expression, options)
            && (desired.Name is null || string.Equals(desired.Name, current.Name, StringComparison.OrdinalIgnoreCase)
                || current.Name is not null && overrides?.Contains(table.Key, current.Name) == true && overrides.Contains(table.Key, desired.Name)))
            return null;

        var target = Qualified(table);
        var constraint = desired?.Name is { } name ? $"CONSTRAINT [{Escape(name)}] " : string.Empty;
        var add = desired is null ? null : $"ALTER TABLE {target} ADD {constraint}DEFAULT {desired.Expression} FOR [{Escape(columnName)}];";
        if (current is null) return add;

        var expectedName = current.Name is null ? string.Empty : $" AND dc.name = {SqlLiteral(current.Name)}";
        var drop = current.Name is not null
            ? $"ALTER TABLE {target} DROP CONSTRAINT [{Escape(current.Name)}];"
            : $"DECLARE @dropDefault nvarchar(max) = {SqlLiteral($"ALTER TABLE {target} DROP CONSTRAINT ")} + QUOTENAME(@defaultName);\nEXEC sys.sp_executesql @dropDefault;";
        var changes = new List<string>
        {
            $"""
                DECLARE @defaultId int, @defaultName sysname;
                SELECT @defaultId = dc.object_id, @defaultName = dc.name
                FROM sys.default_constraints AS dc
                JOIN sys.columns AS c ON c.object_id = dc.parent_object_id AND c.column_id = dc.parent_column_id
                WHERE dc.parent_object_id = OBJECT_ID({SqlLiteral(target)}, N'U') AND c.name = {SqlLiteral(columnName)}{expectedName};
                IF @defaultId IS NULL
                    THROW 50000, N'The default constraint changed or is missing. Compare again before applying.', 1;
                IF EXISTS (SELECT 1 FROM sys.extended_properties WHERE class = 1 AND major_id = @defaultId)
                    THROW 50000, N'DEFAULT constraint has extended properties. Use a dedicated migration to preserve them.', 1;
                """,
            drop
        };
        if (add is not null) changes.Add(add);
        return AtomicTableChange(changes);
    }

    private static string ComputedColumnGuard(SchemaSnapshotObject table, SchemaSnapshotColumn column) =>
        $"IF NOT EXISTS (SELECT 1 FROM sys.columns WHERE object_id = OBJECT_ID({SqlLiteral(Qualified(table))}, N'U') AND name = {SqlLiteral(column.Name)} AND is_computed = 1)\n    THROW 50000, N'Computed column changed or is missing. Compare again before applying.', 1;\n"
        + $"IF EXISTS (SELECT 1 FROM sys.extended_properties WHERE class = 1 AND major_id = OBJECT_ID({SqlLiteral(Qualified(table))}) AND minor_id = COLUMNPROPERTY(OBJECT_ID({SqlLiteral(Qualified(table))}), {SqlLiteral(column.Name)}, 'ColumnId'))\n"
        + $"    OR EXISTS (SELECT 1 FROM sys.database_permissions WHERE class = 1 AND major_id = OBJECT_ID({SqlLiteral(Qualified(table))}) AND minor_id = COLUMNPROPERTY(OBJECT_ID({SqlLiteral(Qualified(table))}), {SqlLiteral(column.Name)}, 'ColumnId'))\n"
        + "    THROW 50000, N'Computed column has extended properties or explicit permissions. Use a dedicated migration to preserve them.', 1;";

    private static TableConstraint? MatchingTableConstraint(TableConstraint wanted, IEnumerable<TableConstraint> candidates, string tableKey,
        SchemaCompareOptions options, ConstraintNameOverrides? overrides)
    {
        var match = candidates.FirstOrDefault(item => item.Name.Equals(wanted.Name, StringComparison.OrdinalIgnoreCase));
        if (match is not null || overrides?.Contains(tableKey, wanted.Name) != true) return match;
        var ignored = candidates.Where(item => overrides.Contains(tableKey, item.Name) && SameConstraintBody(wanted, item, options)).ToArray();
        return ignored.Length == 1 ? ignored[0] : null;
    }

    private static bool SameConstraintBody(TableConstraint wanted, TableConstraint current, SchemaCompareOptions options) =>
        Same($"{wanted.Kind} {wanted.Body}", $"{current.Kind} {current.Body}", options);

    private static IEnumerable<string> ConstraintStateChanges(SchemaSnapshotObject table, TableConstraint current, TableConstraint desired)
    {
        if (current.Untrusted == desired.Untrusted && current.Disabled == desired.Disabled) yield break;
        var target = Qualified(table); var name = $"[{Escape(current.Name)}]";
        if (desired.Disabled) yield return $"ALTER TABLE {target} NOCHECK CONSTRAINT {name};";
        else if (!desired.Untrusted)
            yield return $"-- Validate existing rows and trust this {desired.Kind} constraint.\nALTER TABLE {target} WITH CHECK CHECK CONSTRAINT {name};";
        else
        {
            yield return $"ALTER TABLE {target} NOCHECK CONSTRAINT {name};";
            yield return $"ALTER TABLE {target} WITH NOCHECK CHECK CONSTRAINT {name};";
        }
    }

    private static IEnumerable<string> CheckConstraintChanges(SchemaSnapshotObject source, SchemaSnapshotObject destination,
        HashSet<string> deferredColumns, SchemaCompareOptions options, ConstraintNameOverrides? overrides)
    {
        if (!HasTableParts(source) || !HasTableParts(destination)) yield break;
        var candidates = destination.Checks!.Select(ParseTableConstraint).OfType<TableConstraint>().ToArray();
        foreach (var definition in source.Checks!)
        {
            var sourceConstraint = ParseTableConstraint(definition);
            if (sourceConstraint is null) continue;
            var to = MatchingTableConstraint(sourceConstraint, candidates, source.Key, options, overrides);
            var desired = sourceConstraint with { Name = to?.Name ?? sourceConstraint.Name, Untrusted = to is not null && options.IgnoreWithNocheckOnCheckConstraints ? to.Untrusted : sourceConstraint.Untrusted };
            if (to is null || !SameConstraintBody(sourceConstraint, to, options))
            {
                var changes = new List<string>();
                if (to is not null)
                {
                    changes.Add($"IF EXISTS (SELECT 1 FROM sys.extended_properties WHERE class = 1 AND major_id = OBJECT_ID({SqlLiteral(Qualified(source.Schema, to.Name))}))\n    THROW 50000, N'CHECK constraint has extended properties. Use a dedicated migration to preserve them.', 1;");
                    changes.Add($"ALTER TABLE {Qualified(source)} DROP CONSTRAINT [{Escape(to.Name)}];");
                }
                changes.Add(AddTableConstraint(source.Schema, source.Name, desired.CatalogDefinition));
                var script = AtomicTableChange(changes);
                if (SchemaCompareSql.NameChains(sourceConstraint.Body).SelectMany(chain => chain).Any(deferredColumns.Contains))
                    yield return Comment("Review column changes before applying this CHECK constraint.", script);
                else yield return script;
                continue;
            }
            var stateChanges = ConstraintStateChanges(source, to, desired).ToArray();
            if (stateChanges.Length > 0) yield return stateChanges.Length == 1 ? stateChanges[0] : AtomicTableChange(stateChanges);
        }
    }

    private static IEnumerable<string> TableReviewStatements(SchemaSnapshotObject source, SchemaSnapshotObject destination,
        bool includeDrops, SchemaCompareOptions options, ConstraintNameOverrides? overrides, IReadOnlySet<string> deferredColumns,
        IReadOnlySet<string> removedIndexes)
    {
        if (!HasTableParts(source) || !HasTableParts(destination))
        {
            yield return "-- Review keys, checks, foreign keys and indexes: this snapshot lacks complete table metadata.";
            yield break;
        }
        var from = overrides is null ? source : MaskConstraintNames(source, overrides);
        var to = overrides is null ? destination : MaskConstraintNames(destination, overrides);
        if (includeDrops && to.Checks!.Select(ParseTableConstraint).OfType<TableConstraint>().Any(constraint =>
            !from.Checks!.Select(ParseTableConstraint).OfType<TableConstraint>().Any(candidate => candidate.Name.Equals(constraint.Name, StringComparison.OrdinalIgnoreCase))))
            yield return "-- Review destination-only CHECK constraint removals in a dedicated migration.";
        var changes = 0;
        foreach (var index in destination.Indexes!)
        {
            var name = Unbracket(IndexNameEnd.Match(index).Groups["name"].Value);
            if (removedIndexes.Contains(name)) continue;
            var desired = source.Indexes!.FirstOrDefault(candidate => Unbracket(IndexNameEnd.Match(candidate).Groups["name"].Value).Equals(name, StringComparison.OrdinalIgnoreCase));
            if (desired is not null && !Same(desired, index, options))
                yield return IndexChangeStatement(destination, desired, index, ++changes, deferredColumns) ?? Comment("Review the existing index before changing or removing it.", index);
            else if (desired is null && includeDrops)
                yield return Comment("Review the existing index before changing or removing it.", index);
        }
    }
}
