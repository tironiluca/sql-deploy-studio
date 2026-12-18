using Microsoft.Data.SqlClient;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

public sealed partial class SchemaCompareService
{
    internal async Task<CloneSchemaPlan> BuildClonePlanAsync(SqlConnection connection, SqlTransaction? transaction,
        CloneTableKey[] exclusions, CancellationToken ct, bool includeLocalSynonyms = false)
    {
        var catalog = await ReadSchemaOnConnectionAsync(connection, ResolveTypes(null), ct, transaction: transaction);
        var objects = catalog.Values.Where(o => o.Type is "Table" or "View" or "Function" or "StoredProcedure" or "Trigger"
                || includeLocalSynonyms && o.Type == "Synonym")
            .ToDictionary(o => new CloneTableKey(o.Schema, o.Name));
        var excluded = exclusions.ToHashSet();
        if (excluded.Any(key => !objects.TryGetValue(key, out var item) || item.Type != "Table"))
            throw new InvalidOperationException("An excluded table is unavailable. Refresh the preview.");

        // SQL Server records dependencies of computed columns and CHECK/DEFAULT constraints
        // against either the table or its child constraint. Triggers also depend on their owner.
        var dependencies = objects.Keys.ToDictionary(key => key, _ => new List<CloneTableKey>());
        const string sql = """
            SELECT SCHEMA_NAME(o.schema_id), o.name, SCHEMA_NAME(r.schema_id), r.name
            FROM sys.sql_expression_dependencies d
            JOIN sys.objects child ON child.object_id=d.referencing_id
            JOIN sys.objects o ON o.object_id=CASE WHEN child.type IN ('C','D') THEN child.parent_object_id ELSE child.object_id END
            JOIN sys.objects r ON r.object_id=d.referenced_id
            WHERE d.referenced_class=1 AND d.referencing_class=1
            UNION
            SELECT SCHEMA_NAME(t.schema_id), t.name, SCHEMA_NAME(p.schema_id), p.name
            FROM sys.objects t JOIN sys.objects p ON p.object_id=t.parent_object_id WHERE t.type='TR';
            """;
        await using var command = new SqlCommand(sql, connection, transaction) { CommandTimeout = TimeoutSeconds };
        await using (var reader = await command.ExecuteReaderAsync(ct))
            while (await reader.ReadAsync(ct))
            {
                var key = new CloneTableKey(reader.GetString(0), reader.GetString(1));
                var reference = new CloneTableKey(reader.GetString(2), reader.GetString(3));
                if (key != reference && dependencies.TryGetValue(key, out var uses) && objects.ContainsKey(reference))
                    uses.Add(reference);
            }

        var synonymTargets = new Dictionary<CloneTableKey, CloneTableKey>();
        if (includeLocalSynonyms && objects.Values.Any(item => item.Type == "Synonym"))
        {
            // Synonym targets are absent from sys.sql_expression_dependencies. Resolve only
            // local names and use the catalog spelling so the clone never points back to its source.
            command.CommandText = """
                SELECT SCHEMA_NAME(sy.schema_id), sy.name, SCHEMA_NAME(o.schema_id), o.name
                FROM sys.synonyms sy
                CROSS APPLY (VALUES (PARSENAME(sy.base_object_name,4), PARSENAME(sy.base_object_name,3),
                    PARSENAME(sy.base_object_name,2), PARSENAME(sy.base_object_name,1))) p(server_name,database_name,schema_name,object_name)
                JOIN sys.objects o ON o.object_id=OBJECT_ID(CASE
                    WHEN p.server_name IS NULL AND (p.database_name IS NULL OR DB_ID(p.database_name)=DB_ID())
                    THEN COALESCE(QUOTENAME(p.schema_name)+N'.',N'')+QUOTENAME(p.object_name) END)
                WHERE o.type IN ('U','V','P','FN','TF','IF');
                """;
            await using (var reader = await command.ExecuteReaderAsync(ct))
                while (await reader.ReadAsync(ct))
                    synonymTargets.Add(new(reader.GetString(0), reader.GetString(1)), new(reader.GetString(2), reader.GetString(3)));

            foreach (var (key, item) in objects.Where(pair => pair.Value.Type == "Synonym"))
            {
                if (!synonymTargets.TryGetValue(key, out var target) || !objects.ContainsKey(target))
                    throw new InvalidOperationException($"Cannot export synonym {Qualified(item)}. Its target must be a supported object in the source database.");
                dependencies[key].Add(target);
            }
        }

        // Omit aliases and modules that would point to excluded tables, including through other objects.
        bool changed;
        do
        {
            changed = false;
            foreach (var (key, uses) in dependencies)
                if (!excluded.Contains(key) && uses.Any(excluded.Contains))
                {
                    if (objects[key].Type == "Table")
                        throw new InvalidOperationException($"Table {Qualified(key.Schema, key.Name)} requires an excluded object. Keep its dependency or exclude this table too.");
                    changed |= excluded.Add(key);
                }
        } while (changed);

        var emitted = new HashSet<CloneTableKey>();
        var visiting = new HashSet<CloneTableKey>();
        var foreignKeys = new List<string>();
        var indexes = new List<string>();
        void Emit(CloneTableKey key, List<string> statements)
        {
            if (emitted.Contains(key) || excluded.Contains(key)) return;
            var item = objects[key];
            if (!visiting.Add(key))
            {
                if (item.Type == "StoredProcedure") return; // SQL Server defers procedure name resolution.
                throw new InvalidOperationException($"Circular clone dependency at {Qualified(item)}.");
            }
            foreach (var reference in dependencies[key]) Emit(reference, statements);
            visiting.Remove(key);
            emitted.Add(key);
            if (synonymTargets.TryGetValue(key, out var synonymTarget))
            {
                statements.Add($"CREATE SYNONYM {Qualified(item)} FOR {Qualified(synonymTarget.Schema, synonymTarget.Name)};");
                return;
            }
            if (item.Type != "Table")
            {
                statements.Add(CreateOrAlter(WithObjectName(item, item.CreateScript, always: true)));
                return;
            }
            statements.Add(TableCreateScript(item.Schema, item.Name,
                new TableParts([..item.Columns!], [..item.Keys!], [..item.Checks!], [], []), false, false));
            foreach (var fk in item.ForeignKeys!)
            {
                var target = ReferencedTable.Match(fk);
                if (target.Success && excluded.Contains(new(target.Groups[1].Value.Replace("]]", "]"), target.Groups[2].Value.Replace("]]", "]")))) continue;
                foreignKeys.Add(AddTableConstraint(item.Schema, item.Name, fk));
            }
            indexes.AddRange(item.Indexes!.Select(index => CreateIndexStatement(item.Schema, item.Name, index)));
        }

        var tables = new List<string>();
        var modules = new List<string>();
        var triggers = new List<string>();
        foreach (var (key, item) in objects.OrderBy(pair => CreationRank(pair.Value.Type)).ThenBy(pair => pair.Value.Key, StringComparer.Ordinal))
            Emit(key, item.Type == "Table" ? tables : item.Type == "Trigger" ? triggers : modules);
        string[] Scripts(string type) => catalog.Values.Where(o => o.Type == type).Select(o => o.CreateScript).ToArray();
        // Local aliases are emitted with their dependencies. The separate stage holds raw definitions for other callers.
        return new(Scripts("Schema"), Scripts("UserDefinedType"), Scripts("TableType"), Scripts("Sequence"), tables,
            includeLocalSynonyms ? [] : Scripts("Synonym"), modules, foreignKeys, indexes, triggers);
    }
}
