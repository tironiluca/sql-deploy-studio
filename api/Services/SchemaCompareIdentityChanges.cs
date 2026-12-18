using System.Text.RegularExpressions;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

public sealed partial class SchemaCompareService
{
    private static readonly Regex IntegerIdentityColumn = new(
        @"^(?<type>tinyint|smallint|int|bigint)\s+IDENTITY\s*\(\s*(?<seed>-?[0-9]+)\s*,\s*(?<increment>-?[0-9]+)\s*\)\s+NOT\s+NULL$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex RowstoreKey = new(
        $@"^(?<type>CLUSTERED|NONCLUSTERED) \((?<columns>{BracketedName} (?:ASC|DESC)(?:, {BracketedName} (?:ASC|DESC))*)\)$",
        RegexOptions.CultureInvariant);

    private static (string Script, bool Deferred) StoredColumnChange(SchemaSnapshotObject table, string columnName,
        string desiredDefinition, string currentDefinition, IReadOnlyDictionary<string, SchemaSnapshotObject> destination)
    {
        var desired = IntegerIdentityColumn.Match(SchemaCompareSql.AfterColumnName(desiredDefinition));
        var current = IntegerIdentityColumn.Match(SchemaCompareSql.AfterColumnName(currentDefinition));
        var target = Qualified(table);
        if (desired.Success && current.Success && desired.Groups["seed"].Value == current.Groups["seed"].Value
            && desired.Groups["increment"].Value == current.Groups["increment"].Value)
        {
            var fromType = current.Groups["type"].Value.ToLowerInvariant();
            var toType = desired.Groups["type"].Value.ToLowerInvariant();
            var alter = $"ALTER TABLE {target} ALTER COLUMN [{Escape(columnName)}] {toType} NOT NULL;";
            // ALTER COLUMN retains the existing identity property and counter.
            if (fromType == "int" && toType == "bigint"
                && IdentityWidening(table, columnName, current, alter, destination) is { } widening)
                return (widening, false);
            return (Comment("Review data and dependencies before altering this identity column.", alter), true);
        }

        if (SchemaCompareSql.HasKeyword(desiredDefinition, "IDENTITY") || SchemaCompareSql.HasKeyword(currentDefinition, "IDENTITY"))
            return (Comment("Review the identity column change in a dedicated migration. Desired definition follows.", desiredDefinition), true);

        return ($"-- Review data and dependencies before applying: ALTER TABLE {target} ALTER COLUMN {desiredDefinition};", true);
    }

    private static string? IdentityWidening(SchemaSnapshotObject table, string columnName, Match identity, string alter,
        IReadOnlyDictionary<string, SchemaSnapshotObject> destination)
    {
        if (!HasTableParts(table)) return null;

        bool IsColumn(string name) => name.Equals(columnName, StringComparison.OrdinalIgnoreCase);
        bool UsesColumn(string sql) => SchemaCompareSql.NameChains(sql).Any(chain => IsColumn(chain[^1]));
        if (table.Columns!.Any(column => SchemaCompareSql.IsComputedColumn(column.Definition)
                && UsesColumn(SchemaCompareSql.AfterColumnName(column.Definition)))
            || table.Checks!.Select(ParseTableConstraint).OfType<TableConstraint>().Any(check => UsesColumn(check.Body))
            || table.Indexes!.Any(index => UsesColumn(IndexNameEnd.Match(index).Groups["columns"].Value))) return null;

        foreach (var owner in destination.Values.Where(item => item.Type == "Table" && item.ForeignKeys is not null))
        foreach (var foreignKey in owner.ForeignKeys!.Select(ParseTableConstraint).OfType<TableConstraint>())
        {
            var reference = ForeignKeyColumns.Match(foreignKey.Body);
            if (!reference.Success) continue;
            if ((owner.Key.Equals(table.Key, StringComparison.OrdinalIgnoreCase) && UsesColumn(reference.Groups["local"].Value))
                || (ForeignKeyTarget(reference).Equals(table.Key, StringComparison.OrdinalIgnoreCase) && UsesColumn(reference.Groups["remote"].Value)))
                return null;
        }

        var target = SqlLiteral(Qualified(table));
        var columnLiteral = SqlLiteral(columnName);
        var statements = new List<string>
        {
            $"""
            DECLARE @identityType int;
            SELECT @identityType = user_type_id FROM sys.identity_columns
            WHERE object_id = OBJECT_ID({target}, N'U') AND name = {columnLiteral}
                AND TRY_CONVERT(bigint, seed_value) = {identity.Groups["seed"].Value}
                AND TRY_CONVERT(bigint, increment_value) = {identity.Groups["increment"].Value};
            IF @identityType = TYPE_ID(N'bigint') RETURN;
            IF @identityType IS NULL OR @identityType <> TYPE_ID(N'int')
                THROW 50000, N'The identity column changed since comparison. Compare again before applying.', 1;
            """
        };
        var restores = new List<string>();
        foreach (var key in table.Keys!.Select(ParseTableConstraint).OfType<TableConstraint>().Where(key => UsesColumn(key.Body)))
        {
            var shape = RowstoreKey.Match(key.Body);
            if (!shape.Success) return null;
            var keyName = SqlLiteral(Qualified(table.Schema, key.Name));
            var type = shape.Groups["type"].Value == "CLUSTERED" ? 1 : 2;
            var columns = SqlLiteral(shape.Groups["columns"].Value);
            statements.Add($"""
                IF NOT EXISTS (SELECT 1 FROM sys.key_constraints kc
                    JOIN sys.indexes i ON i.object_id = kc.parent_object_id AND i.index_id = kc.unique_index_id
                    CROSS APPLY (SELECT STRING_AGG(CONVERT(nvarchar(max), QUOTENAME(c.name) + CASE WHEN ic.is_descending_key = 1 THEN N' DESC' ELSE N' ASC' END), N', ')
                        WITHIN GROUP (ORDER BY ic.key_ordinal) AS names
                        FROM sys.index_columns ic JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                        WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.key_ordinal > 0) AS keys
                    WHERE kc.object_id = OBJECT_ID({keyName}) AND kc.parent_object_id = OBJECT_ID({target}, N'U')
                        AND i.type = {type} AND keys.names COLLATE Latin1_General_100_BIN2 = {columns})
                    THROW 50000, N'The identity column key changed since comparison. Compare again before applying.', 1;
                """);
            AddConstraintDrop(statements, table, key);
            restores.Add(AddTableConstraint(table.Schema, table.Name, key.CatalogDefinition));
        }

        return $"-- Widen identity column [{CommentText(Escape(columnName))}] and preserve its values and counter.\n"
            + AtomicTableChange(statements.Append(alter).Concat(restores));
    }
}
