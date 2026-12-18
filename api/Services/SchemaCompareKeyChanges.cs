using System.Text.RegularExpressions;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

public sealed partial class SchemaCompareService
{
    private const string BracketedName = @"\[(?:[^\]]|\]\])+\]";
    private static readonly Regex ForeignKeyColumns = new(
        $@"^\((?<local>{BracketedName}(?:,\s*{BracketedName})*)\)\s+REFERENCES\s+(?<schema>{BracketedName})\s*\.\s*(?<table>{BracketedName})\s*\((?<remote>{BracketedName}(?:,\s*{BracketedName})*)\)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private sealed class KeyChanges
    {
        public List<string> Reviews { get; } = [];
        public List<string> DropForeignKeys { get; } = [];
        public List<string> DropIndexes { get; } = [];
        public List<string> DropKeys { get; } = [];
        public List<string> AddKeys { get; } = [];
        public List<string> AddForeignKeys { get; } = [];

        public string Script()
        {
            var statements = DropForeignKeys.Concat(DropIndexes).Concat(DropKeys).Concat(AddKeys).Concat(AddForeignKeys).ToArray();
            return string.Join("\n", statements.Length == 0 ? Reviews : Reviews.Append(AtomicTableChange(statements)));
        }
    }

    private static string ForeignKeyTarget(Match reference) =>
        $"Table|{Unbracket(reference.Groups["schema"].Value[1..^1])}|{Unbracket(reference.Groups["table"].Value[1..^1])}";

    private static string? ForeignKeyReviewReason(SchemaSnapshotObject table, TableConstraint key,
        IReadOnlyDictionary<string, HashSet<string>> deferred, IReadOnlySet<string> unavailableTables)
    {
        var reference = ForeignKeyColumns.Match(key.Body);
        if (!reference.Success) return "Review the foreign key's column and table references before applying.";
        var target = ForeignKeyTarget(reference);
        if (unavailableTables.Contains(target)) return "Review the referenced table before applying this foreign key. It will not be present after this update.";
        bool UsesDeferred(string tableKey, string group) => deferred.TryGetValue(tableKey, out var columns)
            && SchemaCompareSql.NameChains(reference.Groups[group].Value).SelectMany(chain => chain).Any(columns.Contains);
        return UsesDeferred(table.Key, "local") || UsesDeferred(target, "remote")
            ? "Review column changes before applying this foreign key."
            : null;
    }

    private static IReadOnlyList<string> PlanKeyChanges(KeyChanges plan, SchemaSnapshotObject table, IReadOnlyList<string> wanted,
        IReadOnlyList<string> current, bool foreignKeys, bool includeDrops, SchemaCompareOptions options, ConstraintNameOverrides? overrides,
        IReadOnlyDictionary<string, HashSet<string>> deferred, IReadOnlySet<string> unavailableTables, IReadOnlySet<string> droppedTables)
    {
        var desiredKeys = wanted.Order(StringComparer.Ordinal).Select(ParseTableConstraint).OfType<TableConstraint>().ToArray();
        var currentKeys = current.Order(StringComparer.Ordinal).Select(ParseTableConstraint).OfType<TableConstraint>().ToArray();
        var matched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var applied = new List<string>();
        foreach (var key in desiredKeys)
        {
            var old = MatchingTableConstraint(key, currentKeys, table.Key, options, overrides);
            // A table can only have one primary key, so a differently named primary key also has a single counterpart.
            if (!foreignKeys && old is null && key.Kind == "PRIMARY KEY")
                old = currentKeys.FirstOrDefault(candidate => candidate.Kind == key.Kind
                    && !desiredKeys.Any(desired => desired.Name.Equals(candidate.Name, StringComparison.OrdinalIgnoreCase)));
            if (old is not null) matched.Add(old.Name);
            var definitionMatches = old is not null && SameConstraintBody(key, old, options);
            var desired = key with
            {
                Name = definitionMatches ? old!.Name : key.Name,
                Untrusted = foreignKeys && old is not null && options.IgnoreWithNocheckOnForeignKeys ? old.Untrusted : key.Untrusted
            };
            if (definitionMatches)
            {
                if (foreignKeys) plan.AddForeignKeys.AddRange(ConstraintStateChanges(table, old!, desired));
                applied.Add((old! with { Untrusted = desired.Untrusted, Disabled = desired.Disabled }).CatalogDefinition);
                continue;
            }
            var add = AddTableConstraint(table.Schema, table.Name, desired.CatalogDefinition);
            var review = foreignKeys ? ForeignKeyReviewReason(table, desired, deferred, unavailableTables)
                : deferred.TryGetValue(table.Key, out var columns) && Regex.Matches(desired.Body, BracketedName).Any(match => columns.Contains(Unbracket(match.Value[1..^1])))
                    ? "Review column changes before applying this primary or unique key."
                    : null;
            if (review is not null)
            {
                plan.Reviews.Add(Comment(review, add));
                if (old is not null) applied.Add(old.CatalogDefinition);
                continue;
            }
            if (old is not null) AddConstraintDrop(foreignKeys ? plan.DropForeignKeys : plan.DropKeys, table, old);
            (foreignKeys ? plan.AddForeignKeys : plan.AddKeys).Add(add);
            applied.Add(desired.CatalogDefinition);
        }
        foreach (var key in currentKeys.Where(key => !matched.Contains(key.Name)))
        {
            // The existing table-drop phase handles foreign keys that still point to a table it drops.
            if (!includeDrops || foreignKeys && ReferencesTableBeingDropped(key.Body, droppedTables))
                applied.Add(key.CatalogDefinition);
            else
                AddConstraintDrop(foreignKeys ? plan.DropForeignKeys : plan.DropKeys, table, key);
        }
        foreach (var definition in wanted.Where(definition => ParseTableConstraint(definition) is null && !current.Contains(definition)))
            plan.Reviews.Add(Comment($"Review the {(foreignKeys ? "foreign" : "primary or unique")} key definition before applying to {CommentText(Qualified(table))}.", definition));
        applied.AddRange(current.Where(definition => ParseTableConstraint(definition) is null));
        return applied;
    }

    private static bool ReferencesTableBeingDropped(string body, IReadOnlySet<string> droppedTables)
    {
        var reference = ForeignKeyColumns.Match(body);
        return reference.Success && droppedTables.Contains(ForeignKeyTarget(reference));
    }

    private static void AddConstraintDrop(List<string> statements, SchemaSnapshotObject table, TableConstraint key)
    {
        var name = SqlLiteral(Qualified(table.Schema, key.Name));
        var owner = SqlLiteral(Qualified(table));
        var kind = key.Kind switch { "FOREIGN KEY" => "F", "PRIMARY KEY" => "PK", _ => "UQ" };
        // Constraints can acquire properties after a snapshot was captured. A replacement must preserve them or stop.
        statements.Add($"""
            IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE object_id = OBJECT_ID({name}, N'{kind}') AND parent_object_id = OBJECT_ID({owner}, N'U'))
                THROW 50000, N'The constraint is missing or belongs to a different table. Compare again before applying.', 1;
            IF EXISTS (SELECT 1 FROM sys.extended_properties WHERE class = 1 AND major_id = OBJECT_ID({name}))
                OR EXISTS (SELECT 1 FROM sys.database_permissions WHERE class = 1 AND major_id = OBJECT_ID({name}))
                THROW 50000, N'The constraint has extended properties or permissions. Use a dedicated migration to preserve them.', 1;
            """);
        if (kind != "F") statements.Add(KeyIndexGuard(name));
        statements.Add($"ALTER TABLE {Qualified(table)} DROP CONSTRAINT [{Escape(key.Name)}];");
    }

    private static string KeyIndexGuard(string name) => $"""
        IF EXISTS (SELECT 1 FROM sys.key_constraints kc JOIN sys.foreign_keys fk
            ON fk.referenced_object_id = kc.parent_object_id AND fk.key_index_id = kc.unique_index_id
            WHERE kc.object_id = OBJECT_ID({name}))
            THROW 50000, N'Another foreign key still references this primary or unique key. Include its change or use a dedicated migration.', 1;
        IF EXISTS (SELECT 1 FROM sys.key_constraints kc
            JOIN sys.indexes i ON i.object_id = kc.parent_object_id AND i.index_id = kc.unique_index_id
            JOIN sys.indexes base ON base.object_id = i.object_id AND base.index_id IN (0, 1)
            LEFT JOIN sys.data_spaces ds ON ds.data_space_id = i.data_space_id
            LEFT JOIN sys.stats st ON st.object_id = i.object_id AND st.stats_id = i.index_id
            WHERE kc.object_id = OBJECT_ID({name}) AND (i.type NOT IN (1, 2) OR i.is_disabled = 1 OR i.data_space_id <> base.data_space_id
                OR ds.type <> N'FG' OR i.fill_factor <> 0 OR i.is_padded = 1 OR i.ignore_dup_key = 1
                OR i.allow_row_locks = 0 OR i.allow_page_locks = 0 OR st.no_recompute = 1 OR st.is_incremental = 1
                OR EXISTS (SELECT 1 FROM sys.partitions p WHERE p.object_id = i.object_id AND p.index_id = i.index_id AND p.data_compression <> 0)
                OR EXISTS (SELECT 1 FROM sys.extended_properties ep WHERE ep.class = 7 AND ep.major_id = i.object_id AND ep.minor_id = i.index_id)))
            THROW 50000, N'The key has backing index settings or metadata that require a dedicated migration.', 1;
        {OptionalKeyIndexGuard(name, "optimize_for_sequential_key")}
        {OptionalKeyIndexGuard(name, "suppress_dup_key_messages")}
        """;

    private static string OptionalKeyIndexGuard(string name, string option) => $"""
        IF COL_LENGTH(N'sys.indexes', N'{option}') IS NOT NULL
            EXEC sys.sp_executesql {SqlLiteral($"IF EXISTS (SELECT 1 FROM sys.key_constraints kc JOIN sys.indexes i ON i.object_id = kc.parent_object_id AND i.index_id = kc.unique_index_id WHERE kc.object_id = OBJECT_ID({name}) AND i.{option} = 1) THROW 50000, N'The key has backing index settings that require a dedicated migration.', 1;")};
        """;
}
