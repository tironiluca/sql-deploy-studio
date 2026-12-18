using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

// Column order is a property of the table's physical layout: ALTER TABLE ADD can
// only append, so matching the source order means rebuilding the table through a
// temporary copy. That rebuild is the same one the "Column order" panel scripts
// by hand; with MatchSourceColumnOrder on, the update script includes it too.
public sealed partial class SchemaCompareService
{
    private static readonly Lazy<string> ReorderTemplate = new(() =>
    {
        using var stream = typeof(SchemaCompareService).Assembly.GetManifestResourceStream("SqlDeploy.Api.Services.Sql.ReorderTableColumns.sql")
            ?? throw new InvalidOperationException("The column reorder SQL template is unavailable.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    });

    // The template reads the definitions and rows from the database it runs on.
    private static string ColumnOrderBatch(string schema, string table, IReadOnlyList<string> desired,
        IReadOnlyList<SchemaSnapshotColumn>? removed = null, IReadOnlyList<(string Name, string? Filter)>? removedIndexes = null,
        bool blockDataLoss = false) =>
        $"DECLARE @schema sysname = {SqlLiteral(schema)}, @table sysname = {SqlLiteral(table)};\n"
        + "DECLARE @desired TABLE (ordinal int PRIMARY KEY, name sysname NOT NULL UNIQUE);\n"
        + InsertRebuildValues("@desired (ordinal, name)", desired.Select((name, index) => $"({index + 1}, {SqlLiteral(name)})"))
        + "DECLARE @removed TABLE (name sysname PRIMARY KEY, isComputed bit NOT NULL);\n"
        + InsertRebuildValues("@removed (name, isComputed)", (removed ?? []).Select(column =>
            $"({SqlLiteral(column.Name)}, {(SchemaCompareSql.IsComputedColumn(column.Definition) ? 1 : 0)})"))
        + "DECLARE @removedIndexes TABLE (name sysname PRIMARY KEY, filterDefinition nvarchar(max) NULL);\n"
        + InsertRebuildValues("@removedIndexes (name, filterDefinition)", (removedIndexes ?? []).Select(index =>
            $"({SqlLiteral(index.Name)}, {(index.Filter is null ? "NULL" : SqlLiteral(index.Filter))})"))
        + $"DECLARE @blockColumnDataLoss bit = {(blockDataLoss ? 1 : 0)};\n"
        + ReorderTemplate.Value;

    private static string InsertRebuildValues(string table, IEnumerable<string> values) =>
        string.Concat(values.Chunk(1000).Select(chunk => $"INSERT {table} VALUES {string.Join(", ", chunk)};\n"));

    // The order `current` should end up in: the columns the source has, in its
    // order, then any column only the destination has, in the order it has them.
    // Names keep the casing of `current`, which is what the database reports.
    internal static string[] DesiredColumnOrder(IReadOnlyList<string> sourceOrder, IReadOnlyList<string> current)
    {
        var byName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in current) byName.TryAdd(name, name);
        var ordered = new List<string>();
        var placed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in sourceOrder)
            if (byName.TryGetValue(name, out var existing) && placed.Add(existing)) ordered.Add(existing);
        ordered.AddRange(current.Where(placed.Add));
        return ordered.ToArray();
    }

    // The rebuild batch for a table whose columns will be `layout` once the
    // statements before it have run, or null when they already follow the source.
    private static string? ColumnOrderRebuild(SchemaSnapshotObject source, SchemaSnapshotObject destination, IReadOnlyList<string> layout)
    {
        if (source.Columns is null || layout.Count < 2) return null;
        var desired = DesiredColumnOrder(source.Columns.Select(column => column.Name).ToArray(), layout);
        if (desired.SequenceEqual(layout, StringComparer.OrdinalIgnoreCase)) return null;
        return $"-- Rebuild {Qualified(destination)} through a temporary table so its columns follow the source order. Rows, indexes, keys, defaults and triggers are carried over;\n"
            + "-- the batch stops, changing nothing, if the table uses a feature it cannot rebuild safely.\n"
            + ColumnOrderBatch(destination.Schema, destination.Name, desired);
    }

    // With MatchSourceColumnOrder the order of the columns two tables share is a
    // difference of its own; without it only the set of columns matters.
    private static bool SameColumnOrder(SchemaSnapshotObject left, SchemaSnapshotObject right, SchemaCompareOptions options)
    {
        string[] Names(SchemaSnapshotObject table) => table.Columns!.Select(column => Normalize($"[{Escape(column.Name)}]", options)).ToArray();
        return Names(left).SequenceEqual(Names(right), StringComparer.Ordinal);
    }
}
