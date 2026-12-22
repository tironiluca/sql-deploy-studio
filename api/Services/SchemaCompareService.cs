using Dapper;
using System.Data;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

// Catalog-based schema compare. SQL is only read from system metadata; the
// browser never supplies executable SQL or connection strings to this service.
public sealed partial class SchemaCompareService
{
    private const int TimeoutSeconds = 60;
    public static readonly string[] SupportedObjectTypes = ["Schema", "Table", "View", "StoredProcedure", "Function", "Trigger", "Sequence", "Synonym", "UserDefinedType", "TableType"];
    internal sealed record TableParts(List<SchemaSnapshotColumn> Columns, List<string> Keys, List<string> Checks, List<string> ForeignKeys, List<string> Indexes);

    // Kept as SQL statements rather than exposing the catalog model. The
    // clone service executes the stages around the data transfer so foreign
    // keys and secondary indexes are created only after all rows are present.
    public sealed record CloneSchemaPlan(
        IReadOnlyList<string> Schemas,
        IReadOnlyList<string> UserDefinedTypes,
        IReadOnlyList<string> TableTypes,
        IReadOnlyList<string> Sequences,
        IReadOnlyList<string> Tables,
        IReadOnlyList<string> Synonyms,
        IReadOnlyList<string> ProgrammableObjects,
        IReadOnlyList<string> ForeignKeys,
        IReadOnlyList<string> Indexes,
        IReadOnlyList<string> Triggers)
    {
        public IEnumerable<string> BeforeData => Schemas.Concat(UserDefinedTypes).Concat(TableTypes).Concat(Sequences).Concat(Tables);
        // A foreign key may reference a standalone unique index.
        public IEnumerable<string> AfterData => Indexes.Concat(ForeignKeys).Concat(Synonyms).Concat(ProgrammableObjects).Concat(Triggers);
    }

    // Reads live schema metadata from a target. Also used to capture a
    // point-in-time snapshot for storage (SchemaSnapshotsController), so the
    // result is the same serializable model either way.
    public static async Task<IReadOnlyDictionary<string, SchemaSnapshotObject>> CaptureSchemaAsync(string connectionString, IEnumerable<string>? objectTypes, CancellationToken ct = default)
        => await ReadSchemaAsync(connectionString, ResolveTypes(objectTypes), ct);

    // SQL Server leaves objects out of the catalog, without an error, when a login may not see their definition.
    internal static async Task<bool> SeesEveryDefinitionAsync(SqlConnection connection, CancellationToken ct)
        => await connection.ExecuteScalarAsync<int?>(new CommandDefinition("SELECT HAS_PERMS_BY_NAME(DB_NAME(),'DATABASE','VIEW DEFINITION')", commandTimeout: 30, cancellationToken: ct)) == 1;

    // For readers that treat a missing object as a dropped one.
    internal static async Task<IReadOnlyDictionary<string, SchemaSnapshotObject>> CaptureEverythingAsync(string connectionString, IEnumerable<string>? objectTypes, CancellationToken ct)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct);
        if (!await SeesEveryDefinitionAsync(connection, ct))
            throw new InvalidOperationException("The SQL login cannot see every object in this database. Grant it VIEW DEFINITION on the database, so that hidden objects are not recorded as dropped.");
        return await CaptureSchemaAsync(connection, ResolveTypes(objectTypes), ct);
    }

    public async Task<IReadOnlyList<SchemaObjectView>> CompareAsync(string sourceConnectionString, string destinationConnectionString, IEnumerable<string>? objectTypes, SchemaCompareOptions? suppliedOptions)
    {
        var types = ResolveTypes(objectTypes);
        var sourceTask = ReadSchemaAsync(sourceConnectionString, types);
        var destinationTask = ReadSchemaAsync(destinationConnectionString, types);
        await Task.WhenAll(sourceTask, destinationTask);
        return Compare(sourceTask.Result, destinationTask.Result, suppliedOptions);
    }

    // Dict-based core so a stored SchemaSnapshot (deserialized JSON) can be
    // compared or scripted against a live target the same way two live
    // targets are - see SchemaCompareController.ResolveAsync.
    public static IReadOnlyList<SchemaObjectView> Compare(IReadOnlyDictionary<string, SchemaSnapshotObject> source, IReadOnlyDictionary<string, SchemaSnapshotObject> destination, SchemaCompareOptions? suppliedOptions, ConstraintNameOverrides? nameOverrides = null)
    {
        if (NativeSchemaScripts.IsNative(source, destination)) return NativeSchemaScripts.Compare(source, destination);
        var options = suppliedOptions ?? Defaults();
        var maskedSource = ApplyConstraintNameOverrides(source, nameOverrides); var maskedDestination = ApplyConstraintNameOverrides(destination, nameOverrides);
        return source.Keys.Union(destination.Keys, StringComparer.OrdinalIgnoreCase).OrderBy(key => key, StringComparer.OrdinalIgnoreCase).Select(key =>
        {
            maskedSource.TryGetValue(key, out var from); maskedDestination.TryGetValue(key, out var to);
            var status = from is null ? "DestinationOnly" : to is null ? "SourceOnly" : SameObject(from, to, options) ? "Identical" : "Different";
            var item = from ?? to!;
            // Candidates come from the unmasked tables so a pair stays offered
            // until both of its names are overridden.
            var mismatches = status == "Different" && source.TryGetValue(key, out var rawFrom) && destination.TryGetValue(key, out var rawTo)
                ? FindConstraintNameMismatches(rawFrom, rawTo, options, nameOverrides) : [];
            source.TryGetValue(key, out var originalSource); destination.TryGetValue(key, out var originalDestination);
            var renames = originalSource is not null && originalDestination is not null ? FindMatchingConstraintRenames(originalSource, originalDestination) : [];
            var columnOrder = FindColumnOrderMismatch(originalSource, originalDestination);
            return new SchemaObjectView(item.Key, item.Schema, item.Name, item.Type, from?.Definition, to?.Definition, status, from is not null && status != "Identical",
                mismatches.Length > 0 ? mismatches : null, renames.Length > 0 ? renames : null, columnOrder);
        }).ToArray();
    }

    // Constraint names the user has chosen to ignore, grouped by table key.
    public sealed class ConstraintNameOverrides
    {
        private readonly Dictionary<string, HashSet<string>> _names = new(StringComparer.OrdinalIgnoreCase);

        public ConstraintNameOverrides(IEnumerable<(string ObjectKey, string ConstraintName)> entries)
        {
            foreach (var (objectKey, name) in entries)
            {
                if (!_names.TryGetValue(objectKey, out var names)) _names[objectKey] = names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                names.Add(name);
            }
        }

        public bool IsEmpty => _names.Count == 0;
        public bool Contains(string objectKey, string name) => _names.TryGetValue(objectKey, out var names) && names.Contains(name);
    }

    // Shown in place of an overridden name so the diff still reveals that a
    // name is being ignored there, rather than silently hiding it.
    private const string IgnoredConstraintName = "<ignored name>";
    // SQL Server names unnamed constraints <PK|UQ|FK|CK|DF>__<table>[__<column>]__<hex hash>.
    private static readonly Regex GeneratedConstraintName = new(@"^(?:PK|UQ|FK|CK|DF)__.+__[0-9A-F]{8}(?:[0-9A-F]{8})?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private sealed record NamedConstraint(string Kind, string Name, string Body);

    public static bool LooksAutoGenerated(string name) => GeneratedConstraintName.IsMatch(name);

    // Returns the tables with every overridden constraint renamed to a fixed
    // placeholder and the definition rebuilt (its constraint lines are sorted,
    // so renaming in place could leave them in a different order per side).
    // Scripts are still generated from the original, real names.
    public static IReadOnlyDictionary<string, SchemaSnapshotObject> ApplyConstraintNameOverrides(IReadOnlyDictionary<string, SchemaSnapshotObject> objects, ConstraintNameOverrides? overrides)
    {
        if (overrides is null || overrides.IsEmpty) return objects;
        var result = new Dictionary<string, SchemaSnapshotObject>(objects, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, item) in objects) result[key] = MaskConstraintNames(item, overrides);
        return result;
    }

    private static SchemaSnapshotObject MaskConstraintNames(SchemaSnapshotObject item, ConstraintNameOverrides overrides)
    {
        // Snapshots captured before table parts were stored carry no structured
        // constraints to rewrite; they are compared exactly as captured.
        if (item.Type != "Table" || item.Columns is null || item.Keys is null || item.Checks is null || item.ForeignKeys is null) return item;
        List<string> Mask(IReadOnlyList<string> definitions) => definitions.Select(definition =>
            TryParseConstraint(definition, out var name, out var body) && overrides.Contains(item.Key, name) ? $"CONSTRAINT [{IgnoredConstraintName}] {body}" : definition).ToList();
        var keys = Mask(item.Keys); var checks = Mask(item.Checks); var foreignKeys = Mask(item.ForeignKeys);
        if (keys.SequenceEqual(item.Keys) && checks.SequenceEqual(item.Checks) && foreignKeys.SequenceEqual(item.ForeignKeys)) return item;
        var parts = new TableParts(item.Columns.ToList(), keys, checks, foreignKeys, (item.Indexes ?? []).ToList());
        return item with { Keys = keys, Checks = checks, ForeignKeys = foreignKeys, Definition = TableDefinition(item.Schema, item.Name, parts) };
    }

    // Pairs constraints that exist under different names on the two sides but
    // are otherwise identical, where both names look auto-generated. Explicit
    // names that differ stay real differences and are never offered.
    public static ConstraintNameMismatchView[] FindConstraintNameMismatches(SchemaSnapshotObject from, SchemaSnapshotObject to, SchemaCompareOptions options, ConstraintNameOverrides? overrides)
    {
        if (from.Type != "Table" || to.Type != "Table") return [];
        var fromConstraints = ReadConstraints(from); var toConstraints = ReadConstraints(to);
        var toNames = toConstraints.Select(constraint => constraint.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var fromNames = fromConstraints.Select(constraint => constraint.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var destinationOnly = toConstraints.Where(constraint => !fromNames.Contains(constraint.Name) && LooksAutoGenerated(constraint.Name)).OrderBy(constraint => constraint.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var mismatches = new List<ConstraintNameMismatchView>();
        foreach (var constraint in fromConstraints.Where(constraint => !toNames.Contains(constraint.Name) && LooksAutoGenerated(constraint.Name)).OrderBy(constraint => constraint.Name, StringComparer.OrdinalIgnoreCase))
        {
            var match = destinationOnly.FirstOrDefault(candidate => candidate.Kind == constraint.Kind && Same(candidate.Body, constraint.Body, options));
            if (match is null) continue;
            destinationOnly.Remove(match);
            if (overrides is not null && overrides.Contains(from.Key, constraint.Name) && overrides.Contains(to.Key, match.Name)) continue;
            mismatches.Add(new ConstraintNameMismatchView(constraint.Kind, constraint.Name, match.Name, SuggestConstraintName(from.Name, constraint)));
        }
        return mismatches.ToArray();
    }

    // PK_Orders, UQ_Orders_Code, FK_Orders_UserId, CK_Orders_Qty. Only a starting
    // point: the user edits it, and a clash is caught when the script is built.
    private static string SuggestConstraintName(string table, NamedConstraint constraint)
    {
        static List<string> Identifiers(string text) => Regex.Matches(text, @"\[((?:[^\]]|\]\])+)\]").Select(match => match.Groups[1].Value.Replace("]]", "]")).ToList();
        var parenthesized = Regex.Match(constraint.Body, @"\(([^)]*)\)");
        var name = constraint.Kind switch
        {
            "PRIMARY KEY" => $"PK_{table}",
            "UNIQUE" => $"UQ_{table}_{string.Join("_", Identifiers(parenthesized.Groups[1].Value))}",
            "FOREIGN KEY" => $"FK_{table}_{string.Join("_", Identifiers(parenthesized.Groups[1].Value))}",
            "DEFAULT" => $"DF_{table}_{string.Join("_", Identifiers(constraint.Body).Take(1))}",
            _ => $"CK_{table}_{string.Join("_", Identifiers(constraint.Body).Take(1))}"
        };
        name = name.TrimEnd('_');
        return name.Length > 128 ? name[..128] : name;
    }

    // Builds the two reviewable scripts that give each pair of mismatched
    // constraints the same new name, one to run on each database. sp_rename
    // only changes metadata - a drop and re-add would rebuild a primary key's
    // clustered index and force every foreign key that references it to be
    // dropped first. Every statement is guarded so the script can be re-run and
    // refuses to clobber an existing object. Nothing is executed here.
    public static (string SourceScript, string DestinationScript) BuildConstraintRenameScripts(
        SchemaSnapshotObject? source, SchemaSnapshotObject? destination, IReadOnlyList<ConstraintRenameItem>? renames, string sourceLabel, string destinationLabel)
    {
        if (source is null || destination is null || source.Type != "Table" || destination.Type != "Table")
            throw new InvalidOperationException("The table was not found on both sides. Compare again.");
        if (renames is not { Count: > 0 }) throw new InvalidOperationException("Choose at least one constraint to rename.");
        var sourceConstraints = ReadConstraints(source); var destinationConstraints = ReadConstraints(destination);
        var plans = new List<(NamedConstraint Source, NamedConstraint Destination, string NewName)>();
        foreach (var rename in renames)
        {
            var newName = ValidateConstraintName(rename.NewName);
            var from = sourceConstraints.FirstOrDefault(item => string.Equals(item.Name, rename.SourceName, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"Constraint [{rename.SourceName}] was not found on {Qualified(source)} in {sourceLabel}. Compare again.");
            var to = destinationConstraints.FirstOrDefault(item => string.Equals(item.Name, rename.DestinationName, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"Constraint [{rename.DestinationName}] was not found on {Qualified(destination)} in {destinationLabel}. Compare again.");
            if (from.Kind != to.Kind) throw new InvalidOperationException($"[{from.Name}] is a {from.Kind} but [{to.Name}] is a {to.Kind}.");
            plans.Add((from, to, newName));
        }
        var duplicate = plans.GroupBy(plan => plan.NewName, StringComparer.OrdinalIgnoreCase).FirstOrDefault(group => group.Count() > 1);
        if (duplicate is not null) throw new InvalidOperationException($"[{duplicate.Key}] was chosen for more than one constraint; names must be unique within the schema.");
        // A name that another constraint on the table already uses would fail on
        // the database; say so up front instead of generating a broken script.
        var renamed = plans.SelectMany(plan => new[] { plan.Source.Name, plan.Destination.Name }).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var plan in plans)
        {
            var taken = sourceConstraints.Concat(destinationConstraints).FirstOrDefault(item => string.Equals(item.Name, plan.NewName, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(item.Name, plan.Source.Name, StringComparison.OrdinalIgnoreCase) && !string.Equals(item.Name, plan.Destination.Name, StringComparison.OrdinalIgnoreCase) && !renamed.Contains(item.Name));
            if (taken is not null) throw new InvalidOperationException($"[{plan.NewName}] is already the name of another constraint on {Qualified(source)}.");
        }

        return (RenameScript(source, "SOURCE", sourceLabel, plans.Select(plan => (plan.Source, plan.NewName))),
            RenameScript(destination, "DESTINATION", destinationLabel, plans.Select(plan => (plan.Destination, plan.NewName))));
    }

    private static string ValidateConstraintName(string? proposed)
    {
        var name = proposed?.Trim() ?? string.Empty;
        if (name.Length == 0 || name.Length > 128 || name.Any(char.IsControl))
            throw new InvalidOperationException($"'{proposed}' is not a valid constraint name (1-128 characters, no control characters).");
        return name;
    }

    private static string RenameScript(SchemaSnapshotObject table, string side, string label, IEnumerable<(NamedConstraint Constraint, string NewName)> renames, bool separateBatches = true)
    {
        static string Literal(string value) => value.Replace("'", "''", StringComparison.Ordinal);
        // Names go into -- comments, so a newline in one must not start a new line of SQL.
        static string OneLine(string value) => value.ReplaceLineEndings(" ");
        static string ObjectIdType(string kind) => kind switch { "PRIMARY KEY" => "PK", "UNIQUE" => "UQ", "FOREIGN KEY" => "F", "DEFAULT" => "D", _ => "C" };
        var output = new StringBuilder($"/*\n  Generated by SQL Deploy Schema Compare. Review, test and run this through the approved deployment process.\n  Run on the {side} database ({OneLine(label).Replace("*/", "* /")}): renames constraints on {Qualified(table).ReplaceLineEndings(" ").Replace("*/", "* /")} so both databases use the same names.\n  sp_rename only changes metadata; no data or index is rebuilt. Each statement is skipped if the constraint is already renamed and stops if the new name is taken.\n*/\n");
        foreach (var (constraint, newName) in renames)
        {
            var oldQualified = Qualified(table.Schema, constraint.Name); var newQualified = Qualified(table.Schema, newName);
            output.AppendLine();
            if (string.Equals(constraint.Name, newName, StringComparison.OrdinalIgnoreCase))
            {
                output.AppendLine($"-- {constraint.Kind} [{OneLine(constraint.Name)}] already has this name; nothing to do on the {side} database.");
                continue;
            }
            output.AppendLine($"-- {constraint.Kind} [{OneLine(constraint.Name)}] -> [{OneLine(newName)}]");
            output.AppendLine($"IF OBJECT_ID(N'{Literal(oldQualified)}', N'{ObjectIdType(constraint.Kind)}') IS NOT NULL");
            output.AppendLine("BEGIN");
            output.AppendLine($"    IF NOT EXISTS (SELECT 1 FROM sys.objects WHERE object_id = OBJECT_ID(N'{Literal(oldQualified)}') AND parent_object_id = OBJECT_ID(N'{Literal(Qualified(table))}', N'U'))");
            output.AppendLine("        THROW 50000, N'The constraint belongs to a different table. Compare again.', 1;");
            output.AppendLine($"    IF OBJECT_ID(N'{Literal(newQualified)}') IS NOT NULL");
            output.AppendLine($"        THROW 50000, N'Cannot rename {Literal(oldQualified)}: an object named {Literal(newQualified)} already exists.', 1;");
            output.AppendLine($"    EXEC sp_rename N'{Literal(oldQualified)}', N'{Literal(newName)}', N'OBJECT';");
            output.AppendLine("END");
            if (separateBatches) output.AppendLine("GO");
        }
        return output.ToString();
    }

    private static List<NamedConstraint> ReadConstraints(SchemaSnapshotObject table, bool includeDefaults = false)
    {
        var constraints = new List<NamedConstraint>();
        void Read(IEnumerable<string>? definitions, string? kind)
        {
            foreach (var definition in definitions ?? [])
                if (TryParseConstraint(definition, out var name, out var body))
                    constraints.Add(new NamedConstraint(kind ?? (body.StartsWith("PRIMARY KEY", StringComparison.Ordinal) ? "PRIMARY KEY" : "UNIQUE"), name, body));
        }
        Read(table.Keys, null); Read(table.Checks, "CHECK"); Read(table.ForeignKeys, "FOREIGN KEY");
        if (includeDefaults)
            foreach (var column in table.Columns ?? [])
            {
                if (SchemaCompareSql.SplitColumnDefault(column).Default is { Name: { } constraintName, Expression: var expression })
                    constraints.Add(new NamedConstraint("DEFAULT", constraintName, $"[{Escape(column.Name)}] DEFAULT {expression}"));
            }
        return constraints;
    }

    // Parses the "CONSTRAINT [name] body" text ReadTablesAsync generates,
    // un-doubling any "]]" in the name.
    private static bool TryParseConstraint(string definition, out string name, out string body)
    {
        const string prefix = "CONSTRAINT [";
        name = body = string.Empty;
        if (!definition.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var builder = new StringBuilder();
        for (var index = prefix.Length; index < definition.Length; index++)
        {
            if (definition[index] != ']') { builder.Append(definition[index]); continue; }
            if (index + 1 < definition.Length && definition[index + 1] == ']') { builder.Append(']'); index++; continue; }
            name = builder.ToString(); body = definition[(index + 1)..].TrimStart();
            return true;
        }
        return false;
    }

    public async Task<string> BuildUpdateScriptAsync(string sourceConnectionString, string destinationConnectionString, IEnumerable<string>? objectKeys, bool includeDrops, IEnumerable<string>? objectTypes, SchemaCompareOptions? suppliedOptions)
    {
        var types = ResolveTypes(objectTypes);
        var sourceTask = ReadSchemaAsync(sourceConnectionString, types); var destinationTask = ReadSchemaAsync(destinationConnectionString, types);
        await Task.WhenAll(sourceTask, destinationTask);
        return BuildUpdateScript(sourceTask.Result, destinationTask.Result, objectKeys, includeDrops, suppliedOptions);
    }

    public static string BuildUpdateScript(IReadOnlyDictionary<string, SchemaSnapshotObject> source, IReadOnlyDictionary<string, SchemaSnapshotObject> destination, IEnumerable<string>? objectKeys, bool includeDrops, SchemaCompareOptions? suppliedOptions, ConstraintNameOverrides? nameOverrides = null)
        => BuildUpdateScriptWithIssues(source, destination, objectKeys, includeDrops, suppliedOptions, nameOverrides).Script;

    // The script together with what a person should know before running it: what
    // would make it fail, what it leaves broken, and what it handles for them.
    // Blocked and warning issues are also written into the script as comments.
    public static UpdateScriptResult BuildUpdateScriptWithIssues(IReadOnlyDictionary<string, SchemaSnapshotObject> source, IReadOnlyDictionary<string, SchemaSnapshotObject> destination, IEnumerable<string>? objectKeys, bool includeDrops, SchemaCompareOptions? suppliedOptions, ConstraintNameOverrides? nameOverrides = null)
    {
        if (NativeSchemaScripts.IsNative(source, destination)) return NativeSchemaScripts.Build(source, destination, objectKeys, includeDrops, suppliedOptions?.BlockOnPossibleDataLoss == true);
        var options = suppliedOptions ?? Defaults();
        var maskedSource = ApplyConstraintNameOverrides(source, nameOverrides); var maskedDestination = ApplyConstraintNameOverrides(destination, nameOverrides);
        var selected = objectKeys?.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var changed = new List<SchemaSnapshotObject>(); var removed = new List<SchemaSnapshotObject>();
        foreach (var key in source.Keys.Union(destination.Keys, StringComparer.OrdinalIgnoreCase))
        {
            if (selected is not null && !selected.Contains(key)) continue;
            source.TryGetValue(key, out var from); destination.TryGetValue(key, out var to);
            // Same objects as the compare view: a table that differs only by
            // overridden constraint names is identical here too.
            if (from is not null && to is not null && SameObject(maskedSource[key], maskedDestination[key], options)) continue;
            if (from is not null) changed.Add(from);
            else if (includeDrops) removed.Add(to!);
        }
        // Creates and changes first, then the drops: an object that is changed to
        // stop using a table has to be altered before that table can be dropped.
        var creates = OrderByDependencies(changed, dependentsFirst: false);
        var drops = OrderByDependencies(removed, dependentsFirst: true);
        var scriptedDestination = new Dictionary<string, SchemaSnapshotObject>(destination, StringComparer.OrdinalIgnoreCase);
        var deferredColumns = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var keyChanges = new KeyChanges();
        var output = new StringBuilder("/*\n  Generated by SQL Deploy Schema Compare. Review, test and run this through the approved deployment process.\n  Data-sensitive column and type changes require review.\n  Creates and updates follow object dependencies. Foreign-key changes run after tables and indexes. Object drops come last.\n*/\n");
        var issues = creates.Warnings.Concat(drops.Warnings).Select(warning => new ScriptIssue("Warning", "circular-dependency", string.Empty, warning)).ToList();
        issues.AddRange(AnalyzeDropDependencies(source, destination, creates.Items, drops.Items));
        var columnDataLoss = new List<SchemaSnapshotObject>();
        foreach (var table in creates.Items.Where(item => item.Type == "Table" && destination.ContainsKey(item.Key)))
        {
            var current = destination[table.Key];
            var renames = FindColumnRenames(table, current, options);
            foreach (var (renamedFrom, renamedTo) in renames)
                issues.Add(new("Warning", "column-renamed", $"Table {Qualified(table)}",
                    $"Column [{renamedFrom.Name}] of {Qualified(table)} is renamed to [{renamedTo.Name}] (sp_rename, its data is kept) because both carry the default constraint [{renamedTo.DefaultConstraintName}]. Views, procedures and application code that still use [{renamedFrom.Name}] must change with it."));
            if (!includeDrops) continue;
            var renamed = renames.Select(pair => pair.From.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var droppedColumns = DestinationOnlyColumns(table, current).Where(column => !renamed.Contains(column.Name)
                && !SchemaCompareSql.IsComputedColumn(column.Definition)).ToArray();
            if (droppedColumns.Length == 0) continue;
            columnDataLoss.Add(current);
            var columns = string.Join(", ", droppedColumns.Select(column => $"[{CommentText(Escape(column.Name))}]"));
            var name = CommentText(Qualified(current));
            issues.Add(options.BlockOnPossibleDataLoss
                ? new("Info", "data-loss-check", $"Table {name}", $"The script stops before changing anything if {name} holds rows, because it drops {columns}.")
                : new("Warning", "column-dropped", $"Table {name}", $"The rebuild of {name} preserves rows and removes the stored values in {columns}."));
        }
        var takenNames = NamesInUse(destination);
        if (options.BlockOnPossibleDataLoss)
            issues.AddRange(drops.Items.Where(item => item.Type == "Table").Select(item =>
                new ScriptIssue("Info", "data-loss-check", $"Table {Qualified(item)}", $"The script stops before changing anything if {Qualified(item)} holds rows, because it drops that table.")));
        foreach (var issue in issues.Where(issue => issue.Severity != "Info")) output.AppendLine($"-- {issue.Severity}: {issue.Message}");
        var dataLossGuard = options.BlockOnPossibleDataLoss ? DataLossGuard(drops.Items.Concat(columnDataLoss)) : string.Empty;
        if (dataLossGuard.Length > 0) output.AppendLine(dataLossGuard);
        foreach (var from in creates.Items)
        {
            destination.TryGetValue(from.Key, out var to);
            output.AppendLine();
            output.AppendLine($"-- {from.Type} {Qualified(from)} ({(to is null ? "create" : "update")})");
            // SQL Server stores the whole batch as the module's definition. Without this
            // separator the comments above become part of it and count as a difference.
            if (from.Type is "View" or "StoredProcedure" or "Function" or "Trigger") output.AppendLine("GO");
            if (to is not null)
            {
                var matches = FindMatchingConstraintRenames(from, to)
                    .Where(match => nameOverrides is null || !nameOverrides.Contains(from.Key, match.SourceName) || !nameOverrides.Contains(to.Key, match.DestinationName))
                    .ToArray();
                if (matches.Length > 0)
                {
                    var constraints = ReadConstraints(to, true);
                    output.AppendLine(RenameScript(to, "DESTINATION", "schema update", matches.Select(match =>
                        (constraints.Single(constraint => constraint.Name == match.DestinationName), match.SourceName)), separateBatches: false));
                    // Subsequent column comparisons and FK drops must use the names
                    // the destination will have after these metadata-only renames.
                    to = RenameTableConstraints(to, matches.ToDictionary(match => match.DestinationName, match => match.SourceName, StringComparer.OrdinalIgnoreCase));
                    scriptedDestination[from.Key] = to;
                }
            }
            var script = from.Type == "Table"
                ? BuildTableScript(from, to, includeDrops, options, nameOverrides, takenNames, deferredColumns, scriptedDestination, keyChanges)
                : BuildScript(from, to);
            output.AppendLine(script); output.AppendLine("GO");
        }
        var tables = creates.Items.Where(item => item.Type == "Table" && HasTableParts(item)).ToArray();
        // A foreign key can use a standalone unique index as its referenced key.
        foreach (var table in tables.Where(item => !destination.ContainsKey(item.Key) && item.Indexes!.Count > 0))
        {
            output.AppendLine();
            output.AppendLine($"-- Table {Qualified(table)} indexes (create)");
            foreach (var index in table.Indexes!.Order(StringComparer.Ordinal))
                output.AppendLine(CreateIndexStatement(table.Schema, table.Name, index));
            output.AppendLine("GO");
        }
        var projectedConstraints = new Dictionary<string, SchemaSnapshotObject>(StringComparer.OrdinalIgnoreCase);
        var droppedTables = drops.Items.Where(item => item.Type == "Table").Select(item => item.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var availableTables = destination.Keys.Concat(tables.Select(table => table.Key)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var unavailableTables = source.Values.Where(item => item.Type == "Table" && !availableTables.Contains(item.Key))
            .Select(item => item.Key).Concat(droppedTables).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var table in tables)
        {
            scriptedDestination.TryGetValue(table.Key, out var current);
            if (current is not null && !HasTableParts(current)) continue;
            var keys = current is null ? table.Keys! : PlanKeyChanges(keyChanges, table, table.Keys!, current.Keys!, false,
                includeDrops, options, nameOverrides, deferredColumns, unavailableTables, droppedTables);
            var foreignKeys = PlanKeyChanges(keyChanges, table, table.ForeignKeys!, current?.ForeignKeys ?? [], true,
                includeDrops, options, nameOverrides, deferredColumns, unavailableTables, droppedTables);
            projectedConstraints[table.Key] = table with
            {
                Keys = keys,
                ForeignKeys = foreignKeys.Where(definition => ParseTableConstraint(definition) is not { } fk || !ReferencesTableBeingDropped(fk.Body, droppedTables)).ToArray()
            };
            if (current is not null) scriptedDestination[table.Key] = current with { ForeignKeys = foreignKeys };
        }
        var lateScript = keyChanges.Script();
        if (lateScript.Length > 0)
        {
            output.AppendLine();
            output.AppendLine(keyChanges.DropIndexes.Count == 0 ? "-- Primary, unique and foreign key changes" : "-- Primary, unique and foreign key changes and index drops");
            output.AppendLine(lateScript); output.AppendLine("GO");
        }
        var dropped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var to in drops.Items)
        {
            output.AppendLine();
            output.AppendLine($"-- Exists only in destination: {to.Type} {Qualified(to)}");
            output.AppendLine("-- Destructive: confirm dependencies before applying.");
            if (to.Type == "Table")
            {
                foreach (var statement in ForeignKeyDropsBefore(to, scriptedDestination, dropped)) output.AppendLine(statement);
                output.AppendLine(ForeignKeySweep(to));
            }
            output.AppendLine(Drop(to)); output.AppendLine("GO");
            dropped.Add(to.Key);
        }
        return new UpdateScriptResult(output.ToString(), issues, creates.Items.Select(item => item.Key).ToArray(), drops.Items.Select(item => item.Key).ToArray())
        { ProjectedConstraints = projectedConstraints };
    }

    private static SchemaSnapshotObject RenameTableConstraints(SchemaSnapshotObject table, IReadOnlyDictionary<string, string> names)
    {
        string[]? Rename(IReadOnlyList<string>? definitions) => definitions?.Select(definition =>
            TryParseConstraint(definition, out var oldName, out var body) && names.TryGetValue(oldName, out var newName)
                ? $"CONSTRAINT [{Escape(newName)}] {body}" : definition).ToArray();
        return table with
        {
            Keys = Rename(table.Keys), Checks = Rename(table.Checks), ForeignKeys = Rename(table.ForeignKeys),
            Columns = table.Columns?.Select(column =>
            {
                var oldName = SchemaCompareSql.SplitColumnDefault(column).Default?.Name;
                return oldName is not null && names.TryGetValue(oldName, out var newName)
                    ? column with { DefaultConstraintName = newName, Definition = SchemaCompareSql.RenameColumnDefaultConstraint(column.Definition, newName) }
                    : column;
            }).ToArray()
        };
    }

    public async Task<CloneSchemaPlan> BuildClonePlanAsync(string sourceConnectionString)
    {
        await using var source = new SqlConnection(sourceConnectionString);
        await source.OpenAsync();
        return await BuildClonePlanAsync(source, null, [], default);
    }

    private static SchemaCompareOptions Defaults() => new(false, false, false, true, "dbo", false, false, false, false, false, false);
    private static HashSet<string> ResolveTypes(IEnumerable<string>? values)
    {
        var selected = values?.Where(value => SupportedObjectTypes.Contains(value, StringComparer.OrdinalIgnoreCase)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return selected is { Count: > 0 } ? selected : SupportedObjectTypes.ToHashSet(StringComparer.OrdinalIgnoreCase);
    }
    private static string BuildScript(SchemaSnapshotObject source, SchemaSnapshotObject? destination) => source.Type switch
    {
        "View" or "StoredProcedure" or "Function" or "Trigger" => CreateOrAlter(WithObjectName(source, source.CreateScript)),
        "Synonym" when destination is not null => $"-- Synonyms do not support ALTER.\nDROP SYNONYM {Qualified(source)};\n{source.CreateScript}",
        "Sequence" when destination is not null => Comment("Review current sequence value before changing its properties; source definition follows.", source.CreateScript),
        "UserDefinedType" or "TableType" when destination is not null => Comment("SQL Server cannot ALTER a type. Recreate dependent objects in a coordinated migration first.", source.CreateScript),
        "Schema" when destination is not null => "-- Schema ownership differs. Review and apply ALTER AUTHORIZATION manually if required.",
        _ => source.CreateScript
    };
    private static string Comment(string header, string script) => $"-- {header}\n-- {script.Replace("\n", "\n-- ")}";

    private static IEnumerable<SchemaSnapshotColumn> DestinationOnlyColumns(SchemaSnapshotObject source, SchemaSnapshotObject destination) =>
        source.Columns is null || destination.Columns is null ? [] :
            destination.Columns.ExceptBy(source.Columns.Select(column => column.Name), column => column.Name, StringComparer.OrdinalIgnoreCase);

    private static string BuildTableScript(SchemaSnapshotObject source, SchemaSnapshotObject? destination, bool includeDrops, SchemaCompareOptions options,
        ConstraintNameOverrides? overrides, IReadOnlySet<string> takenNames, Dictionary<string, HashSet<string>> deferredByTable,
        Dictionary<string, SchemaSnapshotObject> scriptedDestination, KeyChanges keyChanges)
    {
        if (destination is null) return BuildNewTableScript(source, options);
        var statements = new List<string>();
        // Columns the source renamed are renamed here too; everything below then sees the destination under the new names.
        var renames = FindColumnRenames(source, destination, options);
        if (renames.Count > 0)
        {
            // One at a time: a later rename sees the earlier ones already done.
            foreach (var pair in renames)
            {
                statements.Add(RenameColumnStatement(destination, pair.From, pair.To));
                destination = ApplyColumnRenames(destination, [pair]);
            }
        }
        var targetColumns = (destination.Columns ?? []).ToDictionary(column => column.Name, StringComparer.OrdinalIgnoreCase);
        var deferredColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        deferredByTable[source.Key] = deferredColumns;
        scriptedDestination[source.Key] = destination;
        // The columns in the order the table will have once the statements above the rebuild have run.
        var layout = (destination.Columns ?? []).Select(column => column.Name).ToList();
        foreach (var column in (source.Columns ?? []).OrderBy(column => SchemaCompareSql.IsComputedColumn(column.Definition)))
        {
            var definition = ScriptedColumn(column, options);
            if (!targetColumns.TryGetValue(column.Name, out var target))
            {
                var requiresDataPlan = SchemaCompareSql.IsComputedColumn(column.Definition)
                    ? SchemaCompareSql.NameChains(column.Definition).SelectMany(chain => chain).Any(deferredColumns.Contains)
                    : column.Definition.Contains(" IDENTITY(", StringComparison.OrdinalIgnoreCase) || (column.Definition.Contains(" NOT NULL", StringComparison.OrdinalIgnoreCase) && !column.Definition.Contains(" DEFAULT ", StringComparison.OrdinalIgnoreCase));
                // A constraint name is unique in its schema: if another object already has it, ADD would fail, so SQL Server names this one.
                if (column.DefaultConstraintName is not null && takenNames.Contains($"{source.Schema}|{column.DefaultConstraintName}"))
                {
                    definition = SchemaCompareSql.RemoveColumnDefaultConstraintName(definition);
                    statements.Add($"-- The default constraint name [{CommentText(column.DefaultConstraintName)}] is already used by another object in [{CommentText(source.Schema)}], so SQL Server names the default of [{CommentText(column.Name)}].");
                }
                statements.Add(requiresDataPlan ? $"-- Review data migration before adding: ALTER TABLE {Qualified(source)} ADD {definition};" : $"ALTER TABLE {Qualified(source)} ADD {definition};");
                if (requiresDataPlan) deferredColumns.Add(column.Name); else layout.Add(column.Name);
            }
            else if (!Same(column.Definition, target.Definition, options))
            {
                if (SchemaCompareSql.IsComputedColumn(column.Definition) && SchemaCompareSql.IsComputedColumn(target.Definition))
                {
                    var replacement = AtomicTableChange([ComputedColumnGuard(source, target),
                        $"ALTER TABLE {Qualified(source)} DROP COLUMN [{Escape(target.Name)}];",
                        $"ALTER TABLE {Qualified(source)} ADD {definition};"]);
                    if (SchemaCompareSql.NameChains(column.Definition).SelectMany(chain => chain).Any(deferredColumns.Contains))
                    {
                        statements.Add(Comment("Review column changes before replacing this computed column.", replacement));
                        deferredColumns.Add(column.Name);
                    }
                    else
                    {
                        statements.Add(replacement);
                        // The replacement is dropped and added again, so it ends up last.
                        layout.RemoveAll(name => name.Equals(target.Name, StringComparison.OrdinalIgnoreCase)); layout.Add(column.Name);
                    }
                }
                else if (SchemaCompareSql.IsComputedColumn(column.Definition) || SchemaCompareSql.IsComputedColumn(target.Definition))
                {
                    statements.Add(Comment("Review data migration when changing between a stored and computed column. Desired definition:", definition));
                    deferredColumns.Add(column.Name);
                }
                else
                {
                    var desired = SchemaCompareSql.SplitColumnDefault(column);
                    var current = SchemaCompareSql.SplitColumnDefault(target);
                    if (!Same(desired.Definition, current.Definition, options))
                    {
                        var alterDefinition = ScriptedColumn(column with { Definition = desired.Definition }, options);
                        var (change, deferred) = StoredColumnChange(destination, column.Name, alterDefinition, current.Definition, scriptedDestination);
                        statements.Add(change);
                        if (deferred) deferredColumns.Add(column.Name);
                    }
                    var defaultChange = ColumnDefaultChange(source, column.Name, desired.Default, current.Default, options, overrides);
                    if (defaultChange is not null) statements.Add(defaultChange);
                }
            }
        }
        var removed = includeDrops ? DestinationOnlyColumns(source, destination).ToArray() : [];
        var rebuildForDrops = removed.Any(column => !SchemaCompareSql.IsComputedColumn(column.Definition));
        if (removed.Length > 0)
        {
            var removedNames = removed.Select(column => column.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            layout.RemoveAll(removedNames.Contains);
            if (!rebuildForDrops)
            {
                foreach (var extra in removed)
                    statements.Add(AtomicTableChange([ComputedColumnGuard(source, extra), $"ALTER TABLE {Qualified(source)} DROP COLUMN [{Escape(extra.Name)}];"]));
            }
        }
        var removedIndexes = rebuildForDrops ? IndexesRemovedWithColumns(source, destination, removed) : [];
        var removedIndexNames = removedIndexes.Select(index => index.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (includeDrops) PlanIndexDrops(keyChanges, source, destination, removedIndexNames);
        statements.AddRange(CheckConstraintChanges(source, destination, deferredColumns, options, overrides));
        statements.AddRange(MissingIndexStatements(source, destination, deferredColumns));
        statements.AddRange(TableReviewStatements(source, destination, includeDrops, options, overrides, deferredColumns, removedIndexNames));
        var script = string.Join("\n", statements);
        // The rebuild is a batch of its own: it declares variables and may stop the batch it runs in.
        if (rebuildForDrops)
        {
            var desired = options.MatchSourceColumnOrder
                ? DesiredColumnOrder(source.Columns!.Select(column => column.Name).ToArray(), layout)
                : layout.ToArray();
            var batch = ColumnOrderBatch(destination.Schema, destination.Name, desired, removed, removedIndexes, options.BlockOnPossibleDataLoss);
            return $"-- Rebuild {CommentText(Qualified(destination))} and copy the retained columns before swapping tables.\n"
                + (script.Length == 0 ? batch : AtomicTableChange([script, batch]));
        }
        var rebuild = options.MatchSourceColumnOrder ? ColumnOrderRebuild(source, destination, layout) : null;
        return rebuild is null ? script : script + "\nGO\n" + rebuild;
    }

    private static IEnumerable<string> MissingIndexStatements(SchemaSnapshotObject source, SchemaSnapshotObject destination, HashSet<string> deferredColumns)
    {
        // Legacy snapshots without catalog parts cannot establish which indexes already exist.
        if (!HasTableParts(source) || !HasTableParts(destination)) yield break;
        static string IndexName(Match match) => match.Groups["name"].Value.Replace("]]", "]", StringComparison.Ordinal);
        var keys = ReadConstraints(destination).Where(constraint => constraint.Kind is "PRIMARY KEY" or "UNIQUE").ToArray();
        // PK/UQ backing indexes share the table's index namespace too.
        var existingNames = destination.Indexes!.Select(index => IndexNameEnd.Match(index)).Where(match => match.Success).Select(IndexName)
            .Concat(keys.Select(key => key.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var hasClusteredIndex = destination.Indexes!.Any(IsClusteredIndex)
            || keys.Any(key => Regex.IsMatch(key.Body, @"^(?:PRIMARY KEY|UNIQUE) CLUSTERED\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
        foreach (var index in source.Indexes!.Order(StringComparer.Ordinal))
        {
            var match = IndexNameEnd.Match(index);
            if (!match.Success || existingNames.Contains(IndexName(match))) continue;
            var statement = CreateIndexStatement(source.Schema, source.Name, index);
            if (SchemaCompareSql.NameChains(match.Groups["columns"].Value).SelectMany(chain => chain).Any(deferredColumns.Contains))
                yield return Comment("Review column changes before creating this index.", statement);
            else if (IsClusteredIndex(index) && hasClusteredIndex)
                yield return Comment("Review the existing clustered index before creating this index.", statement);
            else yield return statement;
        }
    }
    // Ignoring COLLATE also keeps it out of the SQL we write, so a column the
    // script adds or creates takes the destination's default collation.
    private static string ScriptedColumn(SchemaSnapshotColumn column, SchemaCompareOptions options) =>
        options.IgnoreColumnCollation || SchemaCompareSql.UsesAliasType(column.Definition) ? SchemaCompareSql.RemoveColumnCollation(column.Definition) : column.Definition;

    // Foreign keys and indexes are scripted after every table exists.
    private static string BuildNewTableScript(SchemaSnapshotObject table, SchemaCompareOptions options)
    {
        if (!HasTableParts(table)) return table.CreateScript;
        var columns = table.Columns!.Select(column => column with { Definition = ScriptedColumn(column, options) }).ToList();
        return TableCreateScript(table.Schema, table.Name, new TableParts(columns, table.Keys!.ToList(), table.Checks!.ToList(), [], []), includeForeignKeys: false, includeIndexes: false);
    }

    private static readonly Regex IndexNameEnd = new(@"^(?<head>.*? INDEX \[(?<name>(?:[^\]]|\]\])+)\]) (?<columns>\(.*)$", RegexOptions.Singleline | RegexOptions.CultureInvariant);
    // The catalog text has the key columns right after the index name, but
    // T-SQL wants the table first: CREATE INDEX [name] ON table (columns) WHERE ...
    internal static string CreateIndexStatement(string schema, string name, string index)
    {
        var match = IndexNameEnd.Match(index);
        return match.Success ? $"CREATE {match.Groups["head"].Value} ON {Qualified(schema, name)} {match.Groups["columns"].Value};" : $"CREATE {index} ON {Qualified(schema, name)};";
    }

    private static string Drop(SchemaSnapshotObject item) => item.Type switch
    {
        "Table" => $"DROP TABLE {Qualified(item)};", "View" => $"DROP VIEW {Qualified(item)};", "StoredProcedure" => $"DROP PROCEDURE {Qualified(item)};", "Function" => $"DROP FUNCTION {Qualified(item)};", "Trigger" => $"DROP TRIGGER {Qualified(item)};", "Sequence" => $"DROP SEQUENCE {Qualified(item)};", "Synonym" => $"DROP SYNONYM {Qualified(item)};", "Schema" => $"DROP SCHEMA {Qualified(item)};", "UserDefinedType" or "TableType" => $"DROP TYPE {Qualified(item)};", _ => $"-- No automated drop is available for {item.Type}."
    };
    private static string Escape(string value) => value.Replace("]", "]]", StringComparison.Ordinal);
    private static string Qualified(SchemaSnapshotObject item) => item.Type == "Schema" ? $"[{Escape(item.Name)}]" : Qualified(item.Schema, item.Name);
    private static string Qualified(string schema, string name) => $"[{Escape(schema)}].[{Escape(name)}]";
    private static readonly Regex CreateOrAlterKeyword = new(@"\G(?:CREATE\s+(?:OR\s+ALTER\s+)?|ALTER\s+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    // The stored definition is the text as it was submitted, so the statement
    // often follows a header comment; CREATE OR ALTER goes where CREATE was and
    // the comment stays. Left alone, such a definition would stay a plain CREATE
    // and fail on a database that already has the object.
    private static string CreateOrAlter(string definition)
    {
        var text = definition.Trim();
        var start = SchemaCompareSql.SkipLeadingTrivia(text);
        var keyword = CreateOrAlterKeyword.Match(text, start);
        return keyword.Success ? string.Concat(text.AsSpan(0, start), "CREATE OR ALTER ", text.AsSpan(start + keyword.Length)) : text;
    }
    private static bool Same(string left, string right, SchemaCompareOptions options) => string.Equals(Normalize(left, options), Normalize(right, options), StringComparison.Ordinal);

    private static bool SameObject(SchemaSnapshotObject left, SchemaSnapshotObject right, SchemaCompareOptions options)
    {
        // Column ordinals do not change a table's structure. Keep captured
        // definitions/order for review and explicit reorder scripts, but compare
        // complete catalog parts as sets of normalized definitions. Normalize
        // before sorting so ignored case/delimiters cannot affect the order.
        if (left.Type != "Table" || right.Type != "Table" || !HasTableParts(left) || !HasTableParts(right))
            return Same(Module(left), Module(right), options);
        // SQL Server stores CREATE OR ALTER as CREATE followed by the leftover
        // spaces, so the header is compared the way the update script writes it.
        // Otherwise an object would stay different after it was deployed.
        static string Module(SchemaSnapshotObject item) => WithObjectName(item, CreateOrAlter(item.Definition), always: true);
        bool SameParts(IEnumerable<string> from, IEnumerable<string> to) =>
            from.Select(value => Normalize(value, options)).Order(StringComparer.Ordinal)
                .SequenceEqual(to.Select(value => Normalize(value, options)).Order(StringComparer.Ordinal));
        return Same(Qualified(left), Qualified(right), options)
            && SameParts(left.Columns!.Select(column => column.Definition), right.Columns!.Select(column => column.Definition))
            && SameParts(left.Keys!, right.Keys!) && SameParts(left.Checks!, right.Checks!)
            && SameParts(left.ForeignKeys!, right.ForeignKeys!) && SameParts(left.Indexes!, right.Indexes!)
            && (!options.MatchSourceColumnOrder || SameColumnOrder(left, right, options));
    }

    private static bool HasTableParts(SchemaSnapshotObject item) =>
        item.Columns is not null && item.Keys is not null && item.Checks is not null && item.ForeignKeys is not null && item.Indexes is not null;

    // Normalization is lexer-aware so literal values retain their semantics.
    internal static string Normalize(string text, SchemaCompareOptions options)
    {
        return SchemaCompareSql.Normalize(text, options);
    }

    private static async Task<Dictionary<string, SchemaSnapshotObject>> ReadSchemaAsync(string connectionString, HashSet<string> types, CancellationToken ct = default)
    {
        await using var connection = new SqlConnection(connectionString); await connection.OpenAsync(ct);
        return await ReadSchemaOnConnectionAsync(connection,types,ct);
    }

    internal static Task<Dictionary<string,SchemaSnapshotObject>> CaptureSchemaAsync(SqlConnection connection,IEnumerable<string>? types,CancellationToken ct,string[]? keys=null)
        => ReadSchemaOnConnectionAsync(connection,ResolveTypes(types),ct,keys?.ToHashSet(StringComparer.OrdinalIgnoreCase));

    private static async Task<Dictionary<string,SchemaSnapshotObject>> ReadSchemaOnConnectionAsync(SqlConnection connection,HashSet<string> types,CancellationToken ct,IReadOnlySet<string>? scope=null, SqlTransaction? transaction=null)
    {
        ct.ThrowIfCancellationRequested();
        var objects = new Dictionary<string, SchemaSnapshotObject>(StringComparer.OrdinalIgnoreCase);
        await using var command = connection.CreateCommand(); command.CommandType = CommandType.Text; command.CommandTimeout = TimeoutSeconds; command.Transaction = transaction;
        try {
        void Add(string schema, string name, string type, string definition, string script, IReadOnlyList<SchemaSnapshotColumn>? columns = null,
            IReadOnlyList<string>? keys = null, IReadOnlyList<string>? checks = null, IReadOnlyList<string>? foreignKeys = null, IReadOnlyList<string>? indexes = null)
        {
            if (!types.Contains(type)) return;
            var key = $"{type}|{schema}|{name}"; if(scope is not null && !scope.Contains(key))return; objects[key] = new SchemaSnapshotObject(key, schema, name, type, definition, script, columns, keys, checks, foreignKeys, indexes);
        }
        command.CommandText = "SELECT s.name, USER_NAME(s.principal_id) FROM sys.schemas s WHERE s.schema_id > 4 AND s.schema_id NOT BETWEEN 16384 AND 16393 ORDER BY s.name;";
        await using (var reader = await command.ExecuteReaderAsync(ct)) while (await reader.ReadAsync(ct)) { var name = reader.GetString(0); var owner = reader.IsDBNull(1) ? "dbo" : reader.GetString(1); var definition = $"SCHEMA [{name}] AUTHORIZATION [{owner}]"; Add("", name, "Schema", definition, $"CREATE SCHEMA [{Escape(name)}] AUTHORIZATION [{Escape(owner)}];"); }
        command.CommandText = @"SELECT s.name,o.name,CASE o.type WHEN 'P' THEN 'StoredProcedure' WHEN 'V' THEN 'View' WHEN 'FN' THEN 'Function' WHEN 'TF' THEN 'Function' WHEN 'IF' THEN 'Function' WHEN 'TR' THEN 'Trigger' END,m.definition FROM sys.objects o JOIN sys.schemas s ON s.schema_id=o.schema_id JOIN sys.sql_modules m ON m.object_id=o.object_id WHERE o.is_ms_shipped=0 AND o.type IN ('P','V','FN','TF','IF','TR') ORDER BY s.name,o.name;";
        await using (var reader = await command.ExecuteReaderAsync(ct)) while (await reader.ReadAsync(ct)) {
            var schema=reader.GetString(0);var name=reader.GetString(1);var type=reader.GetString(2);
            if(!types.Contains(type) || scope is not null && !scope.Contains($"{type}|{schema}|{name}"))continue;
            if(reader.IsDBNull(3))throw new InvalidOperationException($"Definition of {schema}.{name} is unavailable. Check encryption and metadata visibility.");
            Add(schema,name,type,reader.GetString(3),reader.GetString(3));
        }
        if (types.Contains("Table")) foreach (var (id, parts) in await ReadTablesAsync(command, ct)) Add(id.Schema, id.Name, "Table", TableDefinition(id.Schema, id.Name, parts), TableCreateScript(id.Schema, id.Name, parts), parts.Columns, parts.Keys, parts.Checks, parts.ForeignKeys, parts.Indexes);
        command.CommandText = @"SELECT s.name,seq.name,ty.name,seq.start_value,seq.increment,seq.minimum_value,seq.maximum_value,seq.is_cycling,seq.is_cached,seq.cache_size FROM sys.sequences seq JOIN sys.schemas s ON s.schema_id=seq.schema_id JOIN sys.types ty ON ty.user_type_id=seq.user_type_id WHERE seq.is_ms_shipped=0 ORDER BY s.name,seq.name;";
        await using (var reader = await command.ExecuteReaderAsync(ct)) while (await reader.ReadAsync(ct)) { var schema=reader.GetString(0); var name=reader.GetString(1); var script=$"CREATE SEQUENCE [{Escape(schema)}].[{Escape(name)}] AS {reader.GetString(2)} START WITH {SqlValue(reader.GetValue(3))} INCREMENT BY {SqlValue(reader.GetValue(4))} MINVALUE {SqlValue(reader.GetValue(5))} MAXVALUE {SqlValue(reader.GetValue(6))} {(reader.GetBoolean(7)?"CYCLE":"NO CYCLE")} {(reader.GetBoolean(8)?$"CACHE {SqlValue(reader.GetValue(9))}":"NO CACHE")};"; Add(schema,name,"Sequence",script,script); }
        command.CommandText = "SELECT s.name,sy.name,sy.base_object_name FROM sys.synonyms sy JOIN sys.schemas s ON s.schema_id=sy.schema_id ORDER BY s.name,sy.name;";
        await using (var reader = await command.ExecuteReaderAsync(ct)) while (await reader.ReadAsync(ct)) { var schema=reader.GetString(0); var name=reader.GetString(1); var script=$"CREATE SYNONYM [{Escape(schema)}].[{Escape(name)}] FOR {reader.GetString(2)};"; Add(schema,name,"Synonym",script,script); }
        command.CommandText = @"SELECT s.name,ty.name,baseTy.name,ty.max_length,ty.precision,ty.scale,ty.is_nullable FROM sys.types ty JOIN sys.schemas s ON s.schema_id=ty.schema_id JOIN sys.types baseTy ON baseTy.user_type_id=ty.system_type_id AND baseTy.user_type_id=baseTy.system_type_id WHERE ty.is_user_defined=1 AND ty.is_table_type=0 ORDER BY s.name,ty.name;";
        await using (var reader = await command.ExecuteReaderAsync(ct)) while (await reader.ReadAsync(ct)) { var schema=reader.GetString(0); var name=reader.GetString(1); var script=$"CREATE TYPE [{Escape(schema)}].[{Escape(name)}] FROM {TypeDeclaration(reader.GetString(2),reader.GetInt16(3),reader.GetByte(4),reader.GetByte(5))} {(reader.GetBoolean(6)?"NULL":"NOT NULL")};"; Add(schema,name,"UserDefinedType",script,script); }
        if (types.Contains("TableType")) await ReadTableTypesAsync(command, ct, (schema, name, type, definition, script, columns) => Add(schema, name, type, definition, script, columns));
        return objects;
        }catch(SqlException)when(ct.IsCancellationRequested){throw new OperationCanceledException(ct);}
    }

    private static async Task ReadTableTypesAsync(SqlCommand command, CancellationToken ct, Action<string,string,string,string,string,IReadOnlyList<SchemaSnapshotColumn>?> add)
    {
        foreach (var (id, parts) in await ReadTablesAsync(command, ct, tableTypes: true))
        {
            // SQL Server generates constraint names for table types.
            var columns = parts.Columns.Select(c => c with { Definition = SchemaCompareSql.RemoveColumnDefaultConstraintName(ScriptedColumn(c, Defaults())) }).ToArray();
            var definitions = columns.Select(c => c.Definition)
                .Concat(parts.Keys.Concat(parts.Checks).Select(c => TryParseConstraint(c, out _, out var body) ? body : c)).Concat(parts.Indexes);
            var body = string.Join(",\n  ", definitions);
            var name = Qualified(id.Schema, id.Name);
            add(id.Schema, id.Name, "TableType", $"TABLE TYPE {name}\n  {body}", $"CREATE TYPE {name} AS TABLE (\n  {body}\n);", columns);
        }
    }

    private static async Task<Dictionary<(string Schema,string Name),TableParts>> ReadTablesAsync(SqlCommand command, CancellationToken ct, bool tableTypes = false)
    {
        var source = tableTypes
            ? "(SELECT type_table_object_id AS object_id, schema_id, name, 0 AS is_ms_shipped FROM sys.table_types)"
            : "sys.tables";
        var tables = new Dictionary<(string,string),TableParts>();
        TableParts Get(string schema,string name) => tables.TryGetValue((schema,name),out var result) ? result : tables[(schema,name)] = new([],[],[],[],[]);
        command.CommandText = $@"SELECT s.name,t.name,c.column_id,c.name,CASE WHEN ty.is_user_defined=1 THEN QUOTENAME(SCHEMA_NAME(ty.schema_id))+'.'+QUOTENAME(ty.name) ELSE ty.name END,c.max_length,c.precision,c.scale,c.is_nullable,c.is_identity,ic.seed_value,ic.increment_value,c.collation_name,dc.definition,cc.definition,cc.is_persisted,dc.name FROM {source} t JOIN sys.schemas s ON s.schema_id=t.schema_id JOIN sys.columns c ON c.object_id=t.object_id JOIN sys.types ty ON ty.user_type_id=c.user_type_id LEFT JOIN sys.identity_columns ic ON ic.object_id=c.object_id AND ic.column_id=c.column_id LEFT JOIN sys.default_constraints dc ON dc.parent_object_id=c.object_id AND dc.parent_column_id=c.column_id LEFT JOIN sys.computed_columns cc ON cc.object_id=c.object_id AND cc.column_id=c.column_id WHERE t.is_ms_shipped=0 ORDER BY s.name,t.name,c.column_id;";
        await using (var reader=await command.ExecuteReaderAsync(ct)) while(await reader.ReadAsync(ct)) Get(reader.GetString(0),reader.GetString(1)).Columns.Add(new SchemaSnapshotColumn(reader.GetString(3),ColumnDefinition(reader),reader.IsDBNull(16)?null:reader.GetString(16)));
        command.CommandText = $@"SELECT s.name,t.name,kc.name,kc.type,i.type_desc,STRING_AGG(QUOTENAME(c.name)+CASE WHEN ic.is_descending_key=1 THEN ' DESC' ELSE ' ASC' END,', ') WITHIN GROUP (ORDER BY ic.key_ordinal) FROM {source} t JOIN sys.schemas s ON s.schema_id=t.schema_id JOIN sys.key_constraints kc ON kc.parent_object_id=t.object_id JOIN sys.indexes i ON i.object_id=kc.parent_object_id AND i.index_id=kc.unique_index_id JOIN sys.index_columns ic ON ic.object_id=i.object_id AND ic.index_id=i.index_id AND ic.key_ordinal>0 JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id WHERE t.is_ms_shipped=0 GROUP BY s.name,t.name,kc.name,kc.type,i.type_desc;";
        await using (var reader=await command.ExecuteReaderAsync(ct)) while(await reader.ReadAsync(ct)) Get(reader.GetString(0),reader.GetString(1)).Keys.Add($"CONSTRAINT [{Escape(reader.GetString(2))}] {(reader.GetString(3)=="PK"?"PRIMARY KEY":"UNIQUE")} {reader.GetString(4).Replace("_"," ")} ({reader.GetString(5)})");
        command.CommandText = $@"SELECT s.name,t.name,cc.name,cc.definition,cc.is_not_trusted,cc.is_disabled,cc.is_not_for_replication FROM {source} t JOIN sys.schemas s ON s.schema_id=t.schema_id JOIN sys.check_constraints cc ON cc.parent_object_id=t.object_id WHERE t.is_ms_shipped=0;";
        await using (var reader=await command.ExecuteReaderAsync(ct)) while(await reader.ReadAsync(ct)) Get(reader.GetString(0),reader.GetString(1)).Checks.Add($"CONSTRAINT [{Escape(reader.GetString(2))}] CHECK {(reader.GetBoolean(4)?"NOT TRUSTED ":string.Empty)}{(reader.GetBoolean(5)?"DISABLED ":string.Empty)}{(reader.GetBoolean(6)?"NOT FOR REPLICATION ":string.Empty)}{reader.GetString(3)}");
        command.CommandText = $@"SELECT s.name,t.name,fk.name,rs.name,rt.name,fk.delete_referential_action_desc,fk.update_referential_action_desc,fk.is_not_trusted,STRING_AGG(QUOTENAME(pc.name),', ') WITHIN GROUP (ORDER BY fkc.constraint_column_id),STRING_AGG(QUOTENAME(rc.name),', ') WITHIN GROUP (ORDER BY fkc.constraint_column_id),fk.is_disabled,fk.is_not_for_replication FROM {source} t JOIN sys.schemas s ON s.schema_id=t.schema_id JOIN sys.foreign_keys fk ON fk.parent_object_id=t.object_id JOIN sys.tables rt ON rt.object_id=fk.referenced_object_id JOIN sys.schemas rs ON rs.schema_id=rt.schema_id JOIN sys.foreign_key_columns fkc ON fkc.constraint_object_id=fk.object_id JOIN sys.columns pc ON pc.object_id=t.object_id AND pc.column_id=fkc.parent_column_id JOIN sys.columns rc ON rc.object_id=rt.object_id AND rc.column_id=fkc.referenced_column_id WHERE t.is_ms_shipped=0 GROUP BY s.name,t.name,fk.name,rs.name,rt.name,fk.delete_referential_action_desc,fk.update_referential_action_desc,fk.is_not_trusted,fk.is_disabled,fk.is_not_for_replication;";
        // "NOT TRUSTED " sits right after the FOREIGN KEY keyword (mirroring the
        // CHECK constraint marker below) so Normalize can strip trust state
        // without touching anything else in the definition.
        await using (var reader=await command.ExecuteReaderAsync(ct)) while(await reader.ReadAsync(ct)) Get(reader.GetString(0),reader.GetString(1)).ForeignKeys.Add($"CONSTRAINT [{Escape(reader.GetString(2))}] FOREIGN KEY {(reader.GetBoolean(7)?"NOT TRUSTED ":string.Empty)}{(reader.GetBoolean(10)?"DISABLED ":string.Empty)}({reader.GetString(8)}) REFERENCES [{Escape(reader.GetString(3))}].[{Escape(reader.GetString(4))}] ({reader.GetString(9)}) ON DELETE {reader.GetString(5).Replace("_"," ")} ON UPDATE {reader.GetString(6).Replace("_"," ")}{(reader.GetBoolean(11)?" NOT FOR REPLICATION":string.Empty)}");
        // Key columns in key order; included (non-key) columns in the order SQL Server keeps them, as SSMS scripts
        // them. Each list is aggregated in its own scope. An index without key columns (columnstore) is left out.
        command.CommandText = $@"SELECT s.name,t.name,i.name,i.type_desc,i.is_unique,i.filter_definition,keyed.names,included.names FROM {source} t JOIN sys.schemas s ON s.schema_id=t.schema_id JOIN sys.indexes i ON i.object_id=t.object_id CROSS APPLY (SELECT STRING_AGG(CONVERT(nvarchar(max),QUOTENAME(c.name)+CASE WHEN ic.is_descending_key=1 THEN ' DESC' ELSE ' ASC' END),', ') WITHIN GROUP (ORDER BY ic.key_ordinal) names FROM sys.index_columns ic JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id WHERE ic.object_id=i.object_id AND ic.index_id=i.index_id AND ic.key_ordinal>0) keyed OUTER APPLY (SELECT STRING_AGG(CONVERT(nvarchar(max),QUOTENAME(c.name)),', ') WITHIN GROUP (ORDER BY ic.index_column_id) names FROM sys.index_columns ic JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id WHERE ic.object_id=i.object_id AND ic.index_id=i.index_id AND ic.is_included_column=1 AND ic.key_ordinal=0) included WHERE t.is_ms_shipped=0 AND i.is_primary_key=0 AND i.is_unique_constraint=0 AND i.name IS NOT NULL AND i.is_hypothetical=0 AND keyed.names IS NOT NULL;";
        await using (var reader = await command.ExecuteReaderAsync(ct)) while (await reader.ReadAsync(ct))
        {
            var name = $"[{Escape(reader.GetString(2))}]";
            var kind = reader.GetString(3).Replace("_"," ");
            var unique = reader.GetBoolean(4) ? "UNIQUE " : "";
            var filter = reader.IsDBNull(5) ? "" : $" WHERE {reader.GetString(5)}";
            var head = tableTypes ? $"INDEX {name} {unique}{kind}" : $"{unique}{kind} INDEX {name}";
            var include = reader.IsDBNull(7) ? "" : $" INCLUDE ({reader.GetString(7)})";
            Get(reader.GetString(0),reader.GetString(1)).Indexes.Add($"{head} ({reader.GetString(6)}){include}{filter}");
        }
        return tables;
    }

    internal static string TableDefinition(string schema,string name,TableParts parts) => $"TABLE [{Escape(schema)}].[{Escape(name)}]\nCOLUMNS:\n  {string.Join("\n  ",parts.Columns.Select(c=>c.Definition))}\nKEYS:\n  {string.Join("\n  ",parts.Keys.Order(StringComparer.Ordinal))}\nCHECKS:\n  {string.Join("\n  ",parts.Checks.Order(StringComparer.Ordinal))}\nFOREIGN KEYS:\n  {string.Join("\n  ",parts.ForeignKeys.Order(StringComparer.Ordinal))}\nINDEXES:\n  {string.Join("\n  ",parts.Indexes.Order(StringComparer.Ordinal))}";
    internal static string TableCreateScript(string schema, string name, TableParts parts, bool includeForeignKeys = true, bool includeIndexes = true)
    {
        // The catalog reports a collation for an alias-type column, but CREATE TABLE refuses COLLATE on an alias type.
        var inline = parts.Columns.Select(column => SchemaCompareSql.UsesAliasType(column.Definition) ? SchemaCompareSql.RemoveColumnCollation(column.Definition) : column.Definition).Concat(parts.Keys.Order(StringComparer.Ordinal));
        var output = new StringBuilder($"CREATE TABLE {Qualified(schema, name)} (\n  {string.Join(",\n  ", inline)}\n);");
        foreach (var check in parts.Checks.Order(StringComparer.Ordinal)) output.Append($"\n{AddTableConstraint(schema, name, check)}");
        if (includeForeignKeys) foreach (var fk in parts.ForeignKeys.Order(StringComparer.Ordinal)) output.Append($"\n{AddTableConstraint(schema, name, fk)}");
        if (includeIndexes) foreach (var index in parts.Indexes.Order(StringComparer.Ordinal)) output.Append($"\n{CreateIndexStatement(schema, name, index)}");
        return output.ToString();
    }
    private static string ColumnDefinition(SqlDataReader reader) { var name=Escape(reader.GetString(3)); if(!reader.IsDBNull(14)) return $"[{name}] AS {reader.GetString(14)}{(reader.GetBoolean(15)?" PERSISTED":string.Empty)}"; var identity=!reader.IsDBNull(9)&&reader.GetBoolean(9)?$" IDENTITY({SqlValue(reader.GetValue(10))},{SqlValue(reader.GetValue(11))})":string.Empty; var collation=reader.IsDBNull(12)?string.Empty:$" COLLATE {reader.GetString(12)}"; var defaultValue=reader.IsDBNull(13)?string.Empty:$" CONSTRAINT [{Escape(reader.GetString(16))}] DEFAULT {reader.GetString(13)}"; return $"[{name}] {TypeDeclaration(reader.GetString(4),reader.GetInt16(5),reader.GetByte(6),reader.GetByte(7))}{collation}{identity}{(reader.GetBoolean(8)?" NULL":" NOT NULL")}{defaultValue}"; }
    private static string TypeDeclaration(string type,short maxLength,byte precision,byte scale) => type.ToUpperInvariant() switch { "VARCHAR" or "CHAR" or "VARBINARY" or "BINARY" => $"{type}({(maxLength==-1?"MAX":maxLength.ToString(CultureInfo.InvariantCulture))})", "NVARCHAR" or "NCHAR" => $"{type}({(maxLength==-1?"MAX":(maxLength/2).ToString(CultureInfo.InvariantCulture))})", "DECIMAL" or "NUMERIC" => $"{type}({precision},{scale})", "DATETIME2" or "DATETIMEOFFSET" or "TIME" => $"{type}({scale})", _=>type };
    private static string SqlValue(object value) => Convert.ToString(value,CultureInfo.InvariantCulture) ?? "0";
}
