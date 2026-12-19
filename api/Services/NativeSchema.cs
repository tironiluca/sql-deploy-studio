using System.Data.Common;
using Dapper;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

// A MySQL connection selects one database. Its name must not make every
// object appear different when comparing staging to production. PostgreSQL
// schemas, in contrast, are part of the identity inside a database.
internal static class NativeSchema
{
    internal const string DifferentEngines = "Select connections and snapshots from the same database engine.";
    internal const string Failure = "Could not capture the native schema. Check the selected database and metadata permissions.";

    internal static string[] Types(string engine, IEnumerable<string>? requested)
    {
        string[] supported = engine switch
        {
            DatabaseEngines.SqlServer => SchemaCompareService.SupportedObjectTypes,
            DatabaseEngines.PostgreSql => ["Schema", "Table", "View", "StoredProcedure", "Function", "Trigger", "Sequence", "UserDefinedType"],
            DatabaseEngines.MySql => ["Table", "View", "StoredProcedure", "Function", "Trigger"],
            _ => throw new UnsupportedEngineException()
        };
        var requestedTypes = requested?.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var selected = requestedTypes is { Count: > 0 } ? supported.Where(requestedTypes.Contains).ToArray() : supported;
        if (selected.Length == 0) throw new InvalidOperationException("The selected object types are unavailable for this database engine.");
        return selected;
    }

    internal static async Task<IReadOnlyDictionary<string, SchemaSnapshotObject>> CaptureAsync(
        string engine, string connection, IEnumerable<string>? types, CancellationToken ct = default)
    {
        if (engine == DatabaseEngines.SqlServer) return await SchemaCompareService.CaptureSchemaAsync(connection, types, ct);
        return (await CaptureDatabaseAsync(engine, connection, types, ct)).Objects;
    }

    internal static async Task<DriftSchemaCapture> CaptureDatabaseAsync(
        string engine, string connection, IEnumerable<string>? types, CancellationToken ct)
    {
        var scope = Types(engine, types);
        try
        {
            await using var db = TargetConnections.Create(engine, connection);
            await db.OpenAsync(ct);
            var identity = await NativeMigrations.IdentityAsync(db, ct);
            return new(identity, await CaptureAsync(engine, db, scope, ct));
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            ct.ThrowIfCancellationRequested();
            // The provider may include credentials or submitted SQL in errors.
            throw new InvalidOperationException(Failure);
        }
    }

    internal static async Task<IReadOnlyDictionary<string, SchemaSnapshotObject>> CaptureAsync(
        string engine, DbConnection connection, IEnumerable<string>? types, CancellationToken ct)
    {
        var scope = Types(engine, types);
        var pg = engine == DatabaseEngines.PostgreSql;
        if (engine == DatabaseEngines.SqlServer) throw new ArgumentException("Expected a PostgreSQL or MySQL connection.");
        var objects = new Dictionary<string, SchemaSnapshotObject>(StringComparer.Ordinal);
        void Add(string schema, string name, string type, string ddl)
        {
            if (string.IsNullOrWhiteSpace(ddl) || schema.Contains('|') || name.Contains('|'))
                throw new InvalidOperationException("The catalog did not provide an unambiguous definition.");
            var key = $"{type}|{schema}|{name}";
            var script = ddl.TrimEnd();
            if (!script.EndsWith(';')) script += ";";
            if (!objects.TryAdd(key, new(key, schema, name, type, script, script, Engine:engine)))
                throw new InvalidOperationException("The catalog returned an ambiguous object. Narrow the capture scope.");
        }
        async Task Read(string type, string sql)
        {
            if (!scope.Contains(type)) return;
            foreach (var row in await connection.QueryAsync<(string Schema, string Name, string Ddl)>(
                new CommandDefinition(sql, commandTimeout:30, cancellationToken:ct)))
                Add(row.Schema, row.Name, type, row.Ddl);
        }

        if (pg)
        {
            await Read("Schema", """
                SELECT '', nspname, format('CREATE SCHEMA %I', nspname)
                  FROM pg_catalog.pg_namespace
                 WHERE nspname !~ '^pg_' AND nspname NOT IN ('information_schema', 'public')
                   AND has_schema_privilege(oid, 'USAGE')
                """);
            await Read("Sequence", """
                SELECT n.nspname, c.relname,
                       format('CREATE SEQUENCE %I.%I AS %s INCREMENT BY %s MINVALUE %s MAXVALUE %s START WITH %s CACHE %s %s',
                         n.nspname, c.relname, s.seqtypid::regtype, s.seqincrement, s.seqmin, s.seqmax, s.seqstart, s.seqcache,
                         CASE WHEN s.seqcycle THEN 'CYCLE' ELSE 'NO CYCLE' END)
                  FROM pg_catalog.pg_sequence s JOIN pg_catalog.pg_class c ON c.oid=s.seqrelid
                  JOIN pg_catalog.pg_namespace n ON n.oid=c.relnamespace
                 WHERE n.nspname !~ '^pg_' AND n.nspname <> 'information_schema' AND has_schema_privilege(n.oid, 'USAGE')
                   AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_depend d WHERE d.classid='pg_class'::regclass
                       AND d.objid=c.oid AND d.deptype IN ('i','a'))
                """);
            await Read("UserDefinedType", """
                SELECT n.nspname, t.typname,
                       format('CREATE TYPE %I.%I AS ENUM (%s)', n.nspname, t.typname,
                         string_agg(quote_literal(e.enumlabel), ', ' ORDER BY e.enumsortorder))
                  FROM pg_catalog.pg_type t JOIN pg_catalog.pg_namespace n ON n.oid=t.typnamespace
                  JOIN pg_catalog.pg_enum e ON e.enumtypid=t.oid
                 WHERE n.nspname !~ '^pg_' AND n.nspname <> 'information_schema' AND has_schema_privilege(n.oid, 'USAGE')
                 GROUP BY n.nspname,t.typname
                """);
            await Read("Trigger", """
                SELECT n.nspname, c.relname || '.' || t.tgname, pg_catalog.pg_get_triggerdef(t.oid)
                  FROM pg_catalog.pg_trigger t JOIN pg_catalog.pg_class c ON c.oid=t.tgrelid
                  JOIN pg_catalog.pg_namespace n ON n.oid=c.relnamespace
                 WHERE NOT t.tgisinternal AND n.nspname !~ '^pg_' AND n.nspname <> 'information_schema'
                   AND has_table_privilege(c.oid, 'SELECT')
                """);
        }
        else
        {
            await Read("Trigger", """
                SELECT '', TRIGGER_NAME, CONCAT('CREATE TRIGGER `', REPLACE(TRIGGER_NAME, '`', '``'),
                       '` ', ACTION_TIMING, ' ', EVENT_MANIPULATION, ' ON `', REPLACE(EVENT_OBJECT_TABLE, '`', '``'),
                       '` FOR EACH ROW ', ACTION_STATEMENT)
                FROM information_schema.TRIGGERS WHERE BINARY TRIGGER_SCHEMA=BINARY DATABASE()
                """);
        }
        if (!scope.Any(t => t is "Table" or "View" or "Function" or "StoredProcedure")) return objects;
        var catalog = await NativeCatalog.CatalogAsync(engine, connection, ct);
        var entries = catalog.Tables.Select(item => (item.Schema, item.Name, Kind:"table"))
            .Concat(catalog.Views.Select(item => (item.Schema, item.Name, Kind:"view")))
            .Concat(catalog.Routines.Select(item => (item.Schema, item.Name, Kind:item.Type)));
        foreach (var (schema, name, kind) in entries)
        {
            ct.ThrowIfCancellationRequested();
            var type = kind switch { "table" => "Table", "view" => "View", "procedure" => "StoredProcedure", _ => "Function" };
            if (!scope.Contains(type)) continue;
            if (type == "Table" && (!pg || schema == "public") && name is "__schema_migrations" or "__schema_migration_steps" or "__sql_deploy_backfills" or "__sql_deploy_sandbox") continue;
            var ddl = await NativeCatalog.DefinitionAsync(engine, connection, schema, name, kind, ct);
            Add(pg ? schema : "", name, type, ddl);
        }
        return objects;
    }
}
