using System.Text.RegularExpressions;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

// An update script runs top to bottom, so each object has to come after the
// objects it refers to: a view after its tables, a table after the types and
// functions its columns use, a trigger after its table. References are read
// from the SQL of each object rather than from sys.sql_expression_dependencies
// so the same logic orders a script built from a live database or from a
// stored snapshot, and only the objects that are in the script matter.
public sealed partial class SchemaCompareService
{
    internal sealed record DependencyOrder(IReadOnlyList<SchemaSnapshotObject> Items, IReadOnlyList<string> Warnings);

    private static readonly Regex ReferencedTable = new(@"\bREFERENCES\s+\[((?:[^\]]|\]\])+)\]\s*\.\s*\[((?:[^\]]|\]\])+)\]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Where an object goes when nothing it uses decides: lowest first. Tables
    // precede the code that reads them, and the code precedes its triggers.
    private static int CreationRank(string type) => type switch
    {
        "Schema" => 0, "UserDefinedType" => 1, "Sequence" => 1, "TableType" => 2, "Table" => 3, "Function" => 4,
        "View" => 5, "Synonym" => 6, "StoredProcedure" => 7, "Trigger" => 8, _ => 9
    };

    // Orders `items` so that every object follows what it uses, or, with
    // dependentsFirst, precedes it (the order to drop in). Ties fall back to the
    // object kind and then the name so the script is stable between runs. A
    // circular reference cannot be ordered safely: it is broken at the earliest
    // kind and reported as a warning.
    internal static DependencyOrder OrderByDependencies(IReadOnlyCollection<SchemaSnapshotObject> items, bool dependentsFirst)
    {
        var byKey = items.ToDictionary(item => item.Key, StringComparer.OrdinalIgnoreCase);
        var named = new Dictionary<string, List<SchemaSnapshotObject>>(StringComparer.OrdinalIgnoreCase);
        // Nothing refers to a trigger by name, and a schema is reached through the objects inside it.
        foreach (var item in items.Where(item => item.Type is not ("Schema" or "Trigger")))
        {
            var id = $"{item.Schema}|{item.Name}";
            if (!named.TryGetValue(id, out var list)) named[id] = list = [];
            list.Add(item);
        }
        var schemas = items.Where(item => item.Type == "Schema").ToDictionary(item => item.Name, StringComparer.OrdinalIgnoreCase);

        HashSet<string> Uses(SchemaSnapshotObject item)
        {
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (item.Type != "Schema" && schemas.TryGetValue(item.Schema, out var owner)) used.Add(owner.Key);
            void Add(string schema, string name)
            {
                if (named.TryGetValue($"{schema}|{name}", out var found)) foreach (var other in found) used.Add(other.Key);
            }
            foreach (var chain in ReferencedNames(item, dependentsFirst))
            {
                // An unqualified name means the object's own schema first, then dbo.
                if (chain.Length == 1) Add(named.ContainsKey($"{item.Schema}|{chain[0]}") ? item.Schema : "dbo", chain[0]);
                else for (var index = 0; index + 1 < chain.Length; index++) Add(chain[index], chain[index + 1]);
            }
            used.Remove(item.Key);
            return used;
        }

        var uses = items.ToDictionary(item => item.Key, Uses, StringComparer.OrdinalIgnoreCase);
        var dependents = items.ToDictionary(item => item.Key, _ => new List<string>(), StringComparer.OrdinalIgnoreCase);
        var waiting = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            waiting[item.Key] = uses[item.Key].Count;
            foreach (var used in uses[item.Key]) dependents[used].Add(item.Key);
        }

        var comparer = Comparer<SchemaSnapshotObject>.Create((left, right) => CreationRank(left.Type) != CreationRank(right.Type)
            ? CreationRank(left.Type).CompareTo(CreationRank(right.Type)) : string.Compare(left.Key, right.Key, StringComparison.OrdinalIgnoreCase));
        var ready = new SortedSet<SchemaSnapshotObject>(items.Where(item => waiting[item.Key] == 0), comparer);
        var queued = ready.Select(item => item.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var finished = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var ordered = new List<SchemaSnapshotObject>(); var warnings = new List<string>();
        while (ordered.Count < items.Count)
        {
            if (ready.Count == 0)
            {
                var forced = items.Where(item => !finished.Contains(item.Key)).Order(comparer).First();
                var blocked = uses[forced.Key].Where(key => !finished.Contains(key)).Select(key => byKey[key]);
                warnings.Add($"Circular dependency between {string.Join(", ", blocked.Prepend(forced).Select(item => $"{item.Type} {Qualified(item)}"))}. Review the order of their statements.");
                ready.Add(forced); queued.Add(forced.Key);
            }
            var next = ready.Min!; ready.Remove(next);
            ordered.Add(next); finished.Add(next.Key);
            foreach (var key in dependents[next.Key])
                if (!finished.Contains(key) && !queued.Contains(key) && --waiting[key] == 0) { ready.Add(byKey[key]); queued.Add(key); }
        }
        if (dependentsFirst) ordered.Reverse();
        return new DependencyOrder(ordered, warnings);
    }

    // The names an object's SQL mentions. A new table's foreign keys are created
    // after every table exists, so they only order a drop, where a child table
    // has to go before the table it points at.
    private static IEnumerable<string[]> ReferencedNames(SchemaSnapshotObject item, bool includeForeignKeys)
    {
        // A column definition opens with the column's own name, which refers to nothing.
        static IEnumerable<string[]> InColumns(IEnumerable<string> definitions) => definitions.SelectMany(definition => SchemaCompareSql.NameChains(definition).Skip(1));
        if (item.Type == "Table" && HasTableParts(item))
        {
            var chains = InColumns(item.Columns!.Select(column => column.Definition)).Concat(item.Checks!.SelectMany(SchemaCompareSql.NameChains));
            return includeForeignKeys ? chains.Concat(item.ForeignKeys!.SelectMany(SchemaCompareSql.NameChains)) : chains;
        }
        if (item.Type == "TableType" && item.Columns is not null) return InColumns(item.Columns.Select(column => column.Definition));
        return SchemaCompareSql.NameChains(item.CreateScript);
    }

    // Foreign keys elsewhere in the destination that point at a table about to
    // be dropped. SQL Server refuses the DROP TABLE while they exist.
    private static IEnumerable<(SchemaSnapshotObject Table, string Name)> ReferencingForeignKeys(SchemaSnapshotObject table, IReadOnlyDictionary<string, SchemaSnapshotObject> destination, IReadOnlySet<string> dropped)
    {
        static string Unescape(string name) => name.Replace("]]", "]", StringComparison.Ordinal);
        foreach (var other in destination.Values.Where(item => item.Type == "Table" && item.ForeignKeys is not null && !dropped.Contains(item.Key)
            && !string.Equals(item.Key, table.Key, StringComparison.OrdinalIgnoreCase)).OrderBy(item => item.Key, StringComparer.OrdinalIgnoreCase))
            foreach (var foreignKey in other.ForeignKeys!)
            {
                var target = ReferencedTable.Match(foreignKey);
                if (target.Success && string.Equals(Unescape(target.Groups[1].Value), table.Schema, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(Unescape(target.Groups[2].Value), table.Name, StringComparison.OrdinalIgnoreCase) && TryParseConstraint(foreignKey, out var name, out _))
                    yield return (other, name);
            }
    }

    // Guarded, so a script that is run again (or after the key is already gone) does not stop here.
    private static IEnumerable<string> ForeignKeyDropsBefore(SchemaSnapshotObject table, IReadOnlyDictionary<string, SchemaSnapshotObject> destination, IReadOnlySet<string> dropped) =>
        ReferencingForeignKeys(table, destination, dropped).Select(key =>
            $"IF OBJECT_ID({SqlLiteral(Qualified(key.Table.Schema, key.Name))}, N'F') IS NOT NULL\n    ALTER TABLE {Qualified(key.Table)} DROP CONSTRAINT [{Escape(key.Name)}];");

    // The schema was read at one moment and the script runs at another, possibly
    // on a database that was never read (a stored snapshot stands in for it). A
    // foreign key that is not in the snapshot would still make DROP TABLE fail, so
    // whatever still points at the table is removed first. The keys known from
    // the snapshot are dropped by name above, where a reviewer can see them.
    private static string ForeignKeySweep(SchemaSnapshotObject table)
    {
        var name = SqlLiteral(Qualified(table));
        return $"-- Safety net: drop any other foreign key that still references {CommentText(Qualified(table))} in the database this runs on.\n"
            + "DECLARE @references nvarchar(max) = N'';\n"
            + "SELECT @references += N'ALTER TABLE ' + QUOTENAME(OBJECT_SCHEMA_NAME(parent_object_id)) + N'.' + QUOTENAME(OBJECT_NAME(parent_object_id)) + N' DROP CONSTRAINT ' + QUOTENAME(name) + N';' + NCHAR(10)\n"
            + $"    FROM sys.foreign_keys WHERE referenced_object_id = OBJECT_ID({name}, N'U') AND parent_object_id <> referenced_object_id;\n"
            + "IF @references <> N'' EXEC sys.sp_executesql @references;";
    }
}
