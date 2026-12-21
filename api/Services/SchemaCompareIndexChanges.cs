using System.Text;
using System.Text.RegularExpressions;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

// An index that exists on both sides under one name but is defined differently (more or fewer key columns,
// other included columns, another uniqueness or filter) used to be a comment for a person to act on, so the two
// sides could never be brought together from the script. A rowstore index is now rebuilt in place.
public sealed partial class SchemaCompareService
{
    private static readonly Regex RowstoreIndex = new(
        @"^(?<unique>UNIQUE )?(?<type>CLUSTERED|NONCLUSTERED) INDEX \[(?<name>(?:[^\]]|\]\])+)\] \((?<keys>(?:\[(?:[^\]]|\]\])+\](?: ASC| DESC)?(?:, )?)+)\)(?: INCLUDE \((?<included>(?:\[(?:[^\]]|\]\])+\](?:, )?)+)\))?(?<filter> WHERE .*)?$",
        RegexOptions.Singleline | RegexOptions.CultureInvariant);

    private static string Unbracket(string name) => name.Replace("]]", "]", StringComparison.Ordinal);

    private static bool IsClusteredIndex(string index) => index.StartsWith("CLUSTERED INDEX ", StringComparison.OrdinalIgnoreCase)
        || index.StartsWith("UNIQUE CLUSTERED INDEX ", StringComparison.OrdinalIgnoreCase);

    private static IEnumerable<Match> DestinationOnlyRowstoreIndexes(SchemaSnapshotObject source, SchemaSnapshotObject destination)
    {
        if (!HasTableParts(source) || !HasTableParts(destination)) yield break;
        var sourceNames = source.Indexes!.Select(index => Unbracket(IndexNameEnd.Match(index).Groups["name"].Value))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var index in destination.Indexes!)
        {
            var match = RowstoreIndex.Match(index);
            if (match.Success && !sourceNames.Contains(Unbracket(match.Groups["name"].Value))) yield return match;
        }
    }

    private static (string Name, string? Filter)[] IndexesRemovedWithColumns(
        SchemaSnapshotObject source, SchemaSnapshotObject destination, IReadOnlyList<SchemaSnapshotColumn> removed)
    {
        var removedNames = removed.Select(column => column.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = new List<(string Name, string? Filter)>();
        foreach (var match in DestinationOnlyRowstoreIndexes(source, destination))
        {
            var name = Unbracket(match.Groups["name"].Value);
            var filter = RowstoreIndexFilter(match);
            var filterUsesColumn = filter is not null && SchemaCompareSql.DelimitedIdentifiers(filter).Any(removedNames.Contains);
            // SQL Server refuses to drop a column that an index includes, just as one that is a key.
            if (filterUsesColumn || SchemaCompareSql.DelimitedIdentifiers(match.Groups["keys"].Value).Any(removedNames.Contains)
                || SchemaCompareSql.DelimitedIdentifiers(match.Groups["included"].Value).Any(removedNames.Contains))
                result.Add((name, filterUsesColumn ? filter : null));
        }
        return result.ToArray();
    }

    private static string? RowstoreIndexFilter(Match index) =>
        index.Groups["filter"].Success ? index.Groups["filter"].Value[" WHERE ".Length..] : null;

    private static void PlanIndexDrops(KeyChanges plan, SchemaSnapshotObject source, SchemaSnapshotObject destination,
        HashSet<string> removedIndexes)
    {
        foreach (var index in DestinationOnlyRowstoreIndexes(source, destination))
        {
            // Keep the existing clustered index if creating its replacement needs review.
            if (IsClusteredIndex(index.Value) && source.Indexes!.Any(IsClusteredIndex)) continue;
            var name = Unbracket(index.Groups["name"].Value);
            if (removedIndexes.Add(name)) plan.DropIndexes.Add(IndexDropStatement(destination, index, name));
        }
    }

    private static string IndexDropStatement(SchemaSnapshotObject table, Match index, string name)
    {
        var target = Qualified(table);
        var where = $"i.object_id = OBJECT_ID({SqlLiteral(target)}, N'U') AND i.name = {SqlLiteral(name)}";
        var type = IsClusteredIndex(index.Value) ? 1 : 2;
        var unique = index.Groups["unique"].Success ? 1 : 0;
        var keys = string.Join(", ", Regex.Matches(index.Groups["keys"].Value, $@"(?<column>{BracketedName})(?: (?<direction>ASC|DESC))?")
            .Select(key => $"{key.Groups["column"].Value} {(key.Groups["direction"].Value == "DESC" ? "DESC" : "ASC")}"));
        var filter = RowstoreIndexFilter(index);
        var expectedFilter = filter is null ? "i.has_filter = 0" :
            $"i.filter_definition COLLATE Latin1_General_100_BIN2 = {SqlLiteral(filter)}";
        return $"""
            IF EXISTS (SELECT 1 FROM sys.indexes i WHERE {where})
            BEGIN
                IF NOT EXISTS (SELECT 1 FROM sys.indexes i CROSS APPLY (
                    SELECT STRING_AGG(CONVERT(nvarchar(max), QUOTENAME(c.name) + CASE WHEN ic.is_descending_key = 1 THEN N' DESC' ELSE N' ASC' END), N', ')
                        WITHIN GROUP (ORDER BY ic.key_ordinal) AS names
                    FROM sys.index_columns ic JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                    WHERE ic.object_id = i.object_id AND ic.index_id = i.index_id AND ic.key_ordinal > 0
                ) keys WHERE {where} AND i.type = {type} AND i.is_unique = {unique}
                    AND i.is_primary_key = 0 AND i.is_unique_constraint = 0 AND i.is_hypothetical = 0
                    AND keys.names COLLATE Latin1_General_100_BIN2 = {SqlLiteral(keys)} AND {expectedFilter})
                    THROW 50000, N'The index to drop changed since comparison. Compare again before applying.', 1;
                IF EXISTS (SELECT 1 FROM sys.indexes i JOIN sys.foreign_keys fk ON fk.referenced_object_id = i.object_id AND fk.key_index_id = i.index_id
                    WHERE {where})
                    THROW 50000, N'A foreign key still references the index to drop. Include the foreign key change or use a dedicated migration.', 1;
                IF EXISTS (SELECT 1 FROM sys.indexes i JOIN sys.extended_properties ep ON ep.class = 7 AND ep.major_id = i.object_id AND ep.minor_id = i.index_id
                    WHERE {where})
                    THROW 50000, N'The index to drop has extended properties. Use a dedicated migration.', 1;
                DROP INDEX [{Escape(name)}] ON {target};
            END;
            """;
    }

    // Rebuilds `current` as `wanted` with CREATE INDEX ... WITH (DROP_EXISTING = ON), which replaces it in one statement.
    // The source's definition decides the key columns, included columns, uniqueness and filter. The catalog text
    // carries nothing else, so what else the index has - fill factor, locking and statistics options, filegroup - is
    // read from the destination index when the script runs and carried over, rather than reset. Catalog text captured
    // before included columns were recorded has no INCLUDE either: when only the destination has included columns,
    // the source may be such a snapshot rather than an index without them, so that is a review step. An index that is partitioned,
    // compressed or uses sequential-key optimisation is refused, never silently changed. A change of index kind, or of a
    // columnstore, XML or spatial index, stays a review step (null).
    private static string? IndexChangeStatement(SchemaSnapshotObject table, string wanted, string current, int number, IReadOnlySet<string>? deferredColumns)
    {
        var to = RowstoreIndex.Match(wanted); var from = RowstoreIndex.Match(current);
        if (!to.Success || !from.Success || to.Groups["type"].Value != from.Groups["type"].Value) return null;
        var name = Unbracket(to.Groups["name"].Value);
        if (!to.Groups["included"].Success && from.Groups["included"].Success)
            return Comment("Review the included columns: the destination index has them and the source definition does not.", wanted);
        var columnNames = Regex.Matches(to.Groups["keys"].Value + to.Groups["included"].Value, @"\[((?:[^\]]|\]\])+)\]").Select(match => Unbracket(match.Groups[1].Value)).ToArray();
        if (deferredColumns is not null && columnNames.Any(deferredColumns.Contains)) return Comment("Review column changes before changing this index.", wanted);

        var qualified = Qualified(table); var tableLiteral = SqlLiteral(qualified); var nameLiteral = SqlLiteral(name); var index = $"@index{number}";
        var include = to.Groups["included"].Success ? $" INCLUDE ({to.Groups["included"].Value})" : "";
        var head = $"CREATE {to.Groups["unique"].Value}{to.Groups["type"].Value} INDEX [{to.Groups["name"].Value}] ON {qualified} ({to.Groups["keys"].Value}){include}";
        var script = new StringBuilder();
        script.AppendLine($"-- Index [{CommentText(name)}] on {CommentText(qualified)} is defined differently in the source. It is rebuilt in place with DROP_EXISTING: key columns, included columns, uniqueness and filter from the source; options kept from the destination.");
        script.AppendLine($"IF EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID({tableLiteral}, N'U') AND name = {nameLiteral})");
        script.AppendLine("BEGIN");
        script.AppendLine("    BEGIN TRY");
        script.AppendLine("        BEGIN TRANSACTION;");
        script.AppendLine($"        DECLARE {index} nvarchar(max);");
        script.AppendLine($"        IF EXISTS (SELECT 1 FROM sys.indexes i LEFT JOIN sys.data_spaces ds ON ds.data_space_id = i.data_space_id WHERE i.object_id = OBJECT_ID({tableLiteral}, N'U') AND i.name = {nameLiteral} AND ds.type <> N'FG')");
        script.AppendLine($"            OR EXISTS (SELECT 1 FROM sys.partitions p JOIN sys.indexes i ON i.object_id = p.object_id AND i.index_id = p.index_id WHERE i.object_id = OBJECT_ID({tableLiteral}, N'U') AND i.name = {nameLiteral} AND (p.data_compression <> 0 OR p.partition_number > 1))");
        script.AppendLine("            THROW 50000, N'The index is partitioned or compressed. Change it in a dedicated migration so that is kept.', 1;");
        script.AppendLine("        IF COL_LENGTH(N'sys.indexes', N'optimize_for_sequential_key') IS NOT NULL");
        // The column exists from SQL Server 2019 on, so the check runs as dynamic SQL.
        var sequentialKey = $"IF EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID({tableLiteral}, N'U') AND name = {nameLiteral} AND optimize_for_sequential_key = 1) THROW 50000, N'The index uses sequential key optimisation. Change it in a dedicated migration so that is kept.', 1;";
        script.AppendLine($"            EXEC sys.sp_executesql {SqlLiteral(sequentialKey)};");
        script.AppendLine($"        SELECT {index} = {SqlLiteral(head)}");
        if (to.Groups["filter"].Success) script.AppendLine($"            + {SqlLiteral(to.Groups["filter"].Value)}");
        script.AppendLine("            + N' WITH (DROP_EXISTING = ON, PAD_INDEX = ' + CASE WHEN i.is_padded = 1 THEN N'ON' ELSE N'OFF' END");
        script.AppendLine("            + CASE WHEN i.fill_factor <> 0 THEN N', FILLFACTOR = ' + CONVERT(nvarchar(3), i.fill_factor) ELSE N'' END");
        script.AppendLine("            + N', IGNORE_DUP_KEY = ' + CASE WHEN i.ignore_dup_key = 1 THEN N'ON' ELSE N'OFF' END");
        script.AppendLine("            + N', STATISTICS_NORECOMPUTE = ' + CASE WHEN st.no_recompute = 1 THEN N'ON' ELSE N'OFF' END");
        script.AppendLine("            + N', ALLOW_ROW_LOCKS = ' + CASE WHEN i.allow_row_locks = 1 THEN N'ON' ELSE N'OFF' END");
        script.AppendLine("            + N', ALLOW_PAGE_LOCKS = ' + CASE WHEN i.allow_page_locks = 1 THEN N'ON' ELSE N'OFF' END + N') ON ' + QUOTENAME(ds.name) + N';'");
        script.AppendLine("        FROM sys.indexes i JOIN sys.data_spaces ds ON ds.data_space_id = i.data_space_id");
        script.AppendLine("        JOIN sys.stats st ON st.object_id = i.object_id AND st.stats_id = i.index_id");
        script.AppendLine($"        WHERE i.object_id = OBJECT_ID({tableLiteral}, N'U') AND i.name = {nameLiteral};");
        script.AppendLine($"        EXEC sys.sp_executesql {index};");
        script.AppendLine("        COMMIT TRANSACTION;");
        script.AppendLine("    END TRY");
        script.AppendLine("    BEGIN CATCH");
        script.AppendLine("        IF XACT_STATE() <> 0 ROLLBACK TRANSACTION;");
        script.AppendLine("        THROW;");
        script.AppendLine("    END CATCH;");
        script.Append("END");
        return script.ToString();
    }
}
