using System.Text;
using System.Text.RegularExpressions;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

public sealed record BuildSchemaMigrationRequest(SchemaEndpointRequest Source, SchemaEndpointRequest Destination, string[]? ObjectKeys, bool IncludeDrops,
    string[]? ObjectTypes, SchemaCompareOptions? Options, string? Version = null, string? Name = null);
public sealed record SchemaMigrationDraftView(string FileName, string Version, string Content, int ObjectCount, string[] Warnings);
public sealed record SaveMigrationRequest(string FileName, string Content, bool Overwrite = false, MigrationMetadata? Metadata = null);

// Turns a Schema Compare result into the text of a migration file: an Up block
// that makes the destination match the source, and a Down block that turns it
// back. The draft can include commented review steps for changes that need manual SQL.
public static class SchemaMigrationDraftBuilder
{
    private static readonly Regex ReviewLine = new(@"^\s*--\s*(Review|Destructive: review|SQL Server cannot|Schema ownership|Synonyms do not)", RegexOptions.Multiline | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex SafeVersion = new(@"^[A-Za-z0-9.\-]{1,40}$", RegexOptions.CultureInvariant);

    public static SchemaMigrationDraftView Build(
        IReadOnlyDictionary<string, SchemaSnapshotObject> source, IReadOnlyDictionary<string, SchemaSnapshotObject> destination,
        IEnumerable<string>? objectKeys, bool includeDrops, SchemaCompareOptions? options, SchemaCompareService.ConstraintNameOverrides? overrides,
        string sourceLabel, string destinationLabel, string user, DateTime nowUtc, string? version, string? name)
    {
        var versionText = string.IsNullOrWhiteSpace(version) ? nowUtc.ToString("yyyyMMddHHmmss") : version.Trim();
        if (!SafeVersion.IsMatch(versionText))
            throw new ArgumentException("A version may contain only letters, digits, '.' and '-' (no underscore: the file name's text before the first underscore is the version).");
        var slug = Slug(name);

        var comparison = SchemaCompareService.Compare(source, destination, options, overrides);
        var comparer = NativeSchemaScripts.IsNative(source, destination) ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
        var selected = objectKeys?.ToHashSet(comparer);
        // An object that exists only on the destination is dropped by Up only when drops are
        // on; otherwise it is left alone, so it is neither part of Up nor something Down
        // must recreate.
        var actionable = comparison.Where(o => o.Status != "Identical" && (o.Status != "DestinationOnly" || includeDrops)
            && (selected is null || selected.Contains(o.Key))).ToArray();
        var downKeys = actionable.Select(o => o.Key).ToArray();

        var up = SchemaCompareService.BuildUpdateScriptWithIssues(source, destination, downKeys, includeDrops, options, overrides);
        if (NativeSchemaScripts.IsNative(source, destination) && up.Issues.Any(i => i.Severity == "Blocked"))
            throw new InvalidOperationException("Resolve the blocked schema changes before creating a migration. Check the update script for details.");
        var upScript = up.Script;
        // Down is the same compare run backwards: the migrated database (now equal to
        // `source`) is the starting point and the original `destination` is the goal.
        // Drops are always on so that whatever Up created is removed again.
        var migrated = new Dictionary<string, SchemaSnapshotObject>(source, comparer);
        foreach (var (key, table) in up.ProjectedConstraints)
            migrated[key] = migrated[key] with { Keys = table.Keys, ForeignKeys = table.ForeignKeys };
        if (!includeDrops)
        {
            foreach (var (key, item) in destination) migrated.TryAdd(key, item);
            foreach (var key in downKeys)
            {
                if (!source.TryGetValue(key, out var desiredTable) || !destination.TryGetValue(key, out var to)
                    || desiredTable.Type != "Table" || desiredTable.Columns is null || to.Columns is null) continue;
                var names = desiredTable.Columns.Select(column => column.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                // Up renamed these, so they no longer exist under their old names: Down has to rename them back.
                var renamed = SchemaCompareService.FindColumnRenames(desiredTable, to, options ?? new SchemaCompareOptions(false, false, false, true, "dbo", false))
                    .Select(pair => pair.From.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                // Up retained the other ones; Down must not try to ADD them again.
                migrated[key] = migrated[key] with { Columns = desiredTable.Columns.Concat(to.Columns.Where(column => !names.Contains(column.Name) && !renamed.Contains(column.Name))).ToArray() };
            }
        }
        var down = SchemaCompareService.BuildUpdateScriptWithIssues(destination, migrated, downKeys, includeDrops: true, options, overrides);
        if (NativeSchemaScripts.IsNative(source, destination) && down.Issues.Any(i => i.Severity == "Blocked"))
            throw new InvalidOperationException("The selected changes cannot safely generate a native Down migration. Review and author the reverse SQL manually.");
        var downScript = down.Script;

        var warnings = new List<string>();
        // A DROP that SQL Server will refuse, or an object a drop leaves broken: say so before the draft is approved.
        foreach (var (block, issues) in new[] { ("Up", up.Issues), ("Down", down.Issues) })
            foreach (var issue in issues.Where(issue => issue.Severity != "Info"))
                warnings.Add($"{block} script, {issue.Severity.ToLowerInvariant()}: {issue.Message}");
        var reviewUp = ReviewLine.Matches(upScript).Count;
        if (reviewUp > 0) warnings.Add($"{reviewUp} change(s) in the Up script are only comments for you to review (data-bearing or destructive changes); they will not run until you turn them into real statements.");
        var reviewDown = ReviewLine.Matches(downScript).Count;
        if (reviewDown > 0) warnings.Add($"{reviewDown} step(s) in the Down script are comments only, so rolling back will not fully undo this migration until you complete them.");
        if (actionable.Length == 0) warnings.Add("The selected objects are identical on both sides; there is nothing to migrate.");
        if (actionable.Any(o => o.Status == "SourceOnly" && o.Type == "Table") || includeDrops)
            warnings.Add("Down restores structure only. Rows removed by Up (a dropped table or column) are not brought back.");

        var content = new StringBuilder();
        if (source.Values.Concat(destination.Values).FirstOrDefault()?.Engine == DatabaseEngines.MySql)
            content.AppendLine("-- +migrate Transaction External");
        content.AppendLine("-- +migrate Up");
        content.AppendLine($"-- Draft generated by SQL Deploy Schema Compare on {nowUtc:yyyy-MM-dd HH:mm} UTC by {OneLine(user)}.");
        content.AppendLine($"-- Makes \"{OneLine(destinationLabel)}\" match \"{OneLine(sourceLabel)}\". Review and test before approving.");
        content.AppendLine(upScript.TrimEnd());
        content.AppendLine();
        content.AppendLine("-- +migrate Down");
        content.AppendLine($"-- Reverses the Up block: turns \"{OneLine(sourceLabel)}\" back into \"{OneLine(destinationLabel)}\".");
        content.AppendLine(downScript.TrimEnd());

        return new SchemaMigrationDraftView($"{versionText}_{slug}.sql", versionText, content.ToString(), actionable.Length, warnings.ToArray());
    }

    private static string OneLine(string text) => Regex.Replace(text, @"[\r\n]+", " ").Replace("\"", "'");

    internal static string Slug(string? name)
    {
        var slug = Regex.Replace((name ?? string.Empty).Trim().ToLowerInvariant(), @"[^a-z0-9]+", "_").Trim('_');
        if (slug.Length > 60) slug = slug[..60].TrimEnd('_');
        return slug.Length == 0 ? "schema_sync" : slug;
    }
}
