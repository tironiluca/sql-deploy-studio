using System.Data.Common;
using System.Text;
using Dapper;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

// A native sandbox is a data copy. Construct DDL from ordinary table metadata,
// never execute source-authored modules, defaults, triggers or expressions on
// the destination. The same transfer plan drives downloads and durable jobs.
internal sealed partial class NativeClone
{
    private const string Marker = "__sql_deploy_sandbox";
    private readonly string engine;
    private readonly bool pg;
    private string MarkerName => pg ? "public." + Marker : Marker;
    private NativeClone(string engine)
    {
        if (engine is not (DatabaseEngines.PostgreSql or DatabaseEngines.MySql)) throw new UnsupportedEngineException();
        this.engine = engine;
        pg = engine == DatabaseEngines.PostgreSql;
    }

    private string Quote(string name)
    {
        if (name.Any(char.IsControl) || name.Contains('\\') || name.Contains('$') || name.Contains('@'))
            throw new InvalidOperationException("Unsupported clone identifier.");
        return NativeSql.Quote(engine, name);
    }
    private string Name(CloneTableKey table) => (pg ? Quote(table.Schema) + "." : "") + Quote(table.Name);
    private static CommandDefinition Cmd(string sql, CancellationToken ct, DbTransaction? tx = null, object? args = null)
        => new(sql, args, tx, commandTimeout:120, cancellationToken:ct);

    private string EmptyDatabase => pg ? """
        current_database() NOT IN ('postgres','template0','template1')
        AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_namespace WHERE left(nspname,3)<>'pg_' AND nspname NOT IN ('information_schema','public'))
        AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_class WHERE relnamespace='public'::regnamespace)
        AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_proc WHERE pronamespace='public'::regnamespace)
        AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_type WHERE typnamespace='public'::regnamespace)
        """ : """
        DATABASE() IS NOT NULL AND LOWER(DATABASE()) NOT IN ('mysql','sys','performance_schema','information_schema')
        AND NOT EXISTS (SELECT 1 FROM information_schema.tables WHERE (BINARY table_schema=BINARY DATABASE() OR (@@lower_case_table_names<>0 AND table_schema=DATABASE())))
        AND NOT EXISTS (SELECT 1 FROM information_schema.routines WHERE (BINARY routine_schema=BINARY DATABASE() OR (@@lower_case_table_names<>0 AND routine_schema=DATABASE())))
        AND NOT EXISTS (SELECT 1 FROM information_schema.events WHERE (BINARY event_schema=BINARY DATABASE() OR (@@lower_case_table_names<>0 AND event_schema=DATABASE())))
        """;

    public static async Task<bool> IsEmptyAsync(string engine, string connection, CancellationToken ct)
    {
        await using var db = TargetConnections.Create(engine, connection);
        await db.OpenAsync(ct);
        return await db.ExecuteScalarAsync<bool>(Cmd("SELECT " + new NativeClone(engine).EmptyDatabase, ct));
    }

    public static async Task<CloneDatabasePreviewView> PreviewAsync(Target source, string sourceConnection,
        Target? destination, string? destinationConnection, CancellationToken ct)
    {
        var adapter = new NativeClone(source.Engine);
        await using var db = TargetConnections.Create(source.Engine, sourceConnection);
        await db.OpenAsync(ct);
        var from = await NativeMigrations.IdentityAsync(db, ct);
        var empty = true;
        if (destinationConnection != null)
        {
            await using var target = TargetConnections.Create(source.Engine, destinationConnection);
            await target.OpenAsync(ct);
            var to = await NativeMigrations.IdentityAsync(target, ct);
            empty = from != to && await target.ExecuteScalarAsync<bool>(Cmd("SELECT " + adapter.EmptyDatabase, ct));
        }
        var tables = await adapter.TablesAsync(db, null, ct);
        var objects = tables.Select(t => new SchemaObjectView($"Table|{t.Schema}|{t.Name}",t.Schema,t.Name,
            "Table",null,null,"SourceOnly",false)).ToArray();
        return new(source.Name, destination?.Name ?? "", empty, objects, tables, tables.Sum(t => t.RowCount));
    }

    private async Task<CloneTablePreviewView[]> TablesAsync(DbConnection db, DbTransaction? tx, CancellationToken ct)
    {
        var sql = pg ? """
            SELECT n.nspname, c.relname, greatest(c.reltuples,0)::bigint,
                EXISTS(SELECT 1 FROM pg_catalog.pg_attribute a WHERE a.attrelid=c.oid AND a.attnum>0 AND NOT a.attisdropped
                    AND pg_catalog.pg_get_serial_sequence(pg_catalog.quote_ident(n.nspname)||'.'||pg_catalog.quote_ident(c.relname),a.attname) IS NOT NULL)
            FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid=c.relnamespace
            WHERE c.relkind='r' AND NOT c.relispartition AND left(n.nspname,3)<>'pg_' AND n.nspname<>'information_schema'
            AND pg_catalog.has_table_privilege(c.oid,'SELECT') ORDER BY 1,2
            """ : """
            SELECT table_schema,table_name,COALESCE(table_rows,0),auto_increment IS NOT NULL
            FROM information_schema.tables WHERE (BINARY table_schema=BINARY DATABASE() OR (@@lower_case_table_names<>0 AND table_schema=DATABASE())) AND table_type='BASE TABLE' ORDER BY table_name
            """;
        var rows = await db.QueryAsync<(string Schema,string Name,long Rows,bool Identity)>(Cmd(sql, ct, tx));
        if (rows.Any(r => r.Name.Equals(Marker, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("A managed sandbox cannot be used as a source.");
        return rows.Where(r => r.Name is not ("__schema_migration_steps" or "__schema_migrations"))
            .Select(r => new CloneTablePreviewView(r.Schema, r.Name, r.Rows, r.Identity)).ToArray();
    }

    internal static async Task<(int TableCount,long RowCount)> CopyAsync(string engine, string sourceConnection,
        string destinationConnection, string expectedKey, CloneCopyOptions options, CancellationToken ct)
    {
        var request = options.Spec.Request;
        CloneCopyRules.Validate(request);
        var adapter = new NativeClone(engine);
        await using var destination = TargetConnections.Create(engine, destinationConnection);
        await destination.OpenAsync(ct);
        var to = await NativeMigrations.IdentityAsync(destination, ct);
        if (SandboxAccess.Key(to.Server, to.Database) != expectedKey) throw new InvalidOperationException("Sandbox identity changed.");
        await using var lease = await NativeMigrations.LockAsync(destination, 30, ct);
        await NativeMigrations.CheckOutstandingAsync(destination, ct);
        if (!await destination.ExecuteScalarAsync<bool>(Cmd("SELECT " + adapter.EmptyDatabase, ct)))
            throw new InvalidOperationException("Select an empty disposable user database.");

        await using var source = TargetConnections.Create(engine, sourceConnection);
        await source.OpenAsync(ct);
        var from = await NativeMigrations.IdentityAsync(source, ct);
        if (SandboxAccess.Key(from.Server, from.Database) == expectedKey) throw new InvalidOperationException("Select two distinct databases.");
        var marker = adapter.MarkerName;
        await destination.ExecuteAsync(Cmd($"CREATE TABLE {marker} (job_id varchar(32) NOT NULL, kind varchar(10) NOT NULL, ns varchar(128) NOT NULL, item varchar(128) NOT NULL)",ct));
        var jobId = options.JobId.ToString("N");
        await destination.ExecuteAsync(Cmd($"INSERT INTO {marker} VALUES (@jobId,'owner','','')",ct,args:new {jobId}));
        // Preserve the durable ownership marker. On PostgreSQL all subsequent
        // changes, including recorded inventory, share a single transaction.
        await using var tx = adapter.pg ? await destination.BeginTransactionAsync(ct) : null;
        if (adapter.pg) await destination.ExecuteAsync(Cmd("SET LOCAL DateStyle TO 'ISO,YMD'; SET LOCAL TimeZone TO 'UTC'",ct,tx));
        else await destination.ExecuteAsync(Cmd("SET SESSION time_zone='+00:00'",ct));
        async Task Record(string kind, string ns, string item) =>
            await destination.ExecuteAsync(Cmd($"INSERT INTO {marker} VALUES (@jobId,@kind,@ns,@item)",ct,tx,args:new
            {jobId,kind,ns = !adapter.pg && kind == "table" ? to.Database : ns,item}));
        async Task Execute(string sql) => await destination.ExecuteAsync(Cmd(sql,ct,tx));
        var result = await adapter.TransferAsync(source, new(request.SourceTargetId,request.DataTables,request.Filters,
            request.Masks,request.ExcludedTables,request.UseReadCommitted), options.Spec.MaskSalt, Execute, Record, options.Progress, ct);
        if (tx is not null) await tx.CommitAsync(ct);
        return result;
    }

    // Only remove objects registered after their successful creation. Never
    // DROP DATABASE or CASCADE. Unrecognized dependencies keep the job blocked.
    internal static async Task CleanupAsync(string engine, string connection, CloneJob job, CancellationToken ct)
    {
        var adapter = new NativeClone(engine);
        await using var db = TargetConnections.Create(engine, connection);
        await db.OpenAsync(ct);
        var identity = await NativeMigrations.IdentityAsync(db, ct);
        if (SandboxAccess.Key(identity.Server, identity.Database) != job.ActiveDestinationKey)
            throw new InvalidOperationException("Sandbox identity changed.");
        await using var lease = await NativeMigrations.LockAsync(db, 30, ct);
        if (await db.ExecuteScalarAsync<bool>(Cmd("SELECT " + adapter.EmptyDatabase, ct))) return;
        var marker = adapter.MarkerName;
        await using var tx = adapter.pg ? await db.BeginTransactionAsync(ct) : null;
        var inventory = (await db.QueryAsync<(string Job,string Kind,string Schema,string Name)>(
            Cmd($"SELECT job_id,kind,ns,item FROM {marker}",ct,tx))).ToArray();
        if (inventory.Count(i => i.Kind == "owner") != 1 || inventory.Any(i => i.Job != job.Id.ToString("N") || i.Kind is not ("owner" or "table" or "schema")))
            throw new InvalidOperationException("Sandbox ownership marker mismatch.");
        var tables = inventory.Where(i => i.Kind == "table").Select(i => new CloneTableKey(i.Schema,i.Name)).ToHashSet();
        var schemas = inventory.Where(i => i.Kind == "schema").Select(i => i.Schema).Distinct().ToArray();
        if (tables.Any(t => t.Name.Equals(Marker,StringComparison.OrdinalIgnoreCase) || adapter.pg && (t.Schema.StartsWith("pg_",StringComparison.Ordinal) || t.Schema == "information_schema")) ||
            schemas.Any(s => s is "public" or "information_schema" || s.StartsWith("pg_",StringComparison.Ordinal)))
            throw new InvalidOperationException("Invalid sandbox inventory.");
        async Task Execute(string sql) => await db.ExecuteAsync(Cmd(sql,ct,tx));
        if (!adapter.pg)
        {
            // MySQL DDL is not transactional. Validate the entire visible inventory
            // before starting and never disable enforcement of foreign keys to
            // unrelated tables, even if they are in another database.
            if (schemas.Length != 0 || tables.Any(t => t.Schema != identity.Database))
                throw new InvalidOperationException("Invalid sandbox inventory.");
            var actual = (await db.QueryAsync<(string Name,string Type)>(Cmd("""
                SELECT table_name,table_type FROM information_schema.tables WHERE (BINARY table_schema=BINARY DATABASE() OR (@@lower_case_table_names<>0 AND table_schema=DATABASE()))
                """,ct))).ToArray();
            if (actual.Any(t => t.Type != "BASE TABLE" || t.Name != Marker && !tables.Contains(new CloneTableKey(identity.Database,t.Name))) ||
                await db.ExecuteScalarAsync<bool>(Cmd("""
                    SELECT EXISTS(SELECT 1 FROM information_schema.routines WHERE (BINARY routine_schema=BINARY DATABASE() OR (@@lower_case_table_names<>0 AND routine_schema=DATABASE())))
                    OR EXISTS(SELECT 1 FROM information_schema.events WHERE (BINARY event_schema=BINARY DATABASE() OR (@@lower_case_table_names<>0 AND event_schema=DATABASE())))
                    OR EXISTS(SELECT 1 FROM information_schema.triggers WHERE (BINARY trigger_schema=BINARY DATABASE() OR (@@lower_case_table_names<>0 AND trigger_schema=DATABASE())))
                    OR EXISTS(SELECT 1 FROM information_schema.key_column_usage
                      WHERE NOT (BINARY table_schema=BINARY DATABASE() OR (@@lower_case_table_names<>0 AND table_schema=DATABASE())) AND (BINARY referenced_table_schema=BINARY DATABASE() OR (@@lower_case_table_names<>0 AND referenced_table_schema=DATABASE())))
                    """,ct)))
                throw new InvalidOperationException("Unmanaged objects remain in the destination.");
            var keys = (await db.QueryAsync<(string Child,string Constraint,string Parent)>(Cmd("""
                SELECT DISTINCT table_name,constraint_name,referenced_table_name FROM information_schema.key_column_usage
                WHERE (BINARY table_schema=BINARY DATABASE() OR (@@lower_case_table_names<>0 AND table_schema=DATABASE())) AND (BINARY referenced_table_schema=BINARY DATABASE() OR (@@lower_case_table_names<>0 AND referenced_table_schema=DATABASE()))
                AND referenced_table_name IS NOT NULL
                """,ct))).ToArray();
            if (keys.Any(k => !tables.Contains(new(identity.Database,k.Child)) || !tables.Contains(new(identity.Database,k.Parent))))
                throw new InvalidOperationException("Unmanaged foreign keys remain in the destination.");
            foreach (var key in keys)
                await Execute($"ALTER TABLE {adapter.Quote(key.Child)} DROP FOREIGN KEY {adapter.Quote(key.Constraint)}");
        }
        if (tables.Count > 0) await Execute("DROP TABLE IF EXISTS " + string.Join(", ",tables.Select(adapter.Name)));
        if (adapter.pg)
            foreach (var schema in schemas)
                await Execute("DROP SCHEMA IF EXISTS " + adapter.Quote(schema));
        else if (!await db.ExecuteScalarAsync<bool>(Cmd("""
            SELECT NOT EXISTS(SELECT 1 FROM information_schema.tables WHERE (BINARY table_schema=BINARY DATABASE() OR (@@lower_case_table_names<>0 AND table_schema=DATABASE())) AND table_name<>@marker)
            AND NOT EXISTS(SELECT 1 FROM information_schema.routines WHERE (BINARY routine_schema=BINARY DATABASE() OR (@@lower_case_table_names<>0 AND routine_schema=DATABASE())))
            AND NOT EXISTS(SELECT 1 FROM information_schema.events WHERE (BINARY event_schema=BINARY DATABASE() OR (@@lower_case_table_names<>0 AND event_schema=DATABASE())))
            """,ct,args:new{marker=Marker})))
            throw new InvalidOperationException("Unmanaged objects remain in the destination.");
        await Execute($"DROP TABLE {marker}");
        if (!await db.ExecuteScalarAsync<bool>(Cmd("SELECT " + adapter.EmptyDatabase, ct, tx)))
            throw new InvalidOperationException("Unmanaged objects remain in the destination.");
        if (tx is not null) await tx.CommitAsync(ct);
    }

    internal static async Task WriteScriptAsync(string engine, string connection, CloneScriptRequest request, Stream output, CancellationToken ct)
    {
        CloneCopyRules.ValidateSelection(request);
        var adapter = new NativeClone(engine);
        await using var source = TargetConnections.Create(engine, connection);
        await source.OpenAsync(ct);
        var from = await NativeMigrations.IdentityAsync(source,ct);
        await using var writer = new StreamWriter(output, new UTF8Encoding(false),65536,leaveOpen:true);
        await writer.WriteLineAsync("-- Run in one fresh session against an empty, isolated user database. Stop on the first error.");
        var guard = Guid.NewGuid().ToString("N");
        var sourceName = adapter.Text(from.Database);
        if (adapter.pg)
            await writer.WriteLineAsync($"BEGIN;\nSET LOCAL DateStyle TO 'ISO,YMD'; SET LOCAL TimeZone TO 'UTC';\nDO $check$ BEGIN IF NOT ({adapter.EmptyDatabase}) OR current_database() = {sourceName} THEN RAISE EXCEPTION 'Choose a distinct empty database'; END IF; END $check$;");
        else
            await writer.WriteLineAsync($"SET @tz{guard}=@@session.time_zone; SET SESSION time_zone='+00:00';\nSET @clone{guard} = ({adapter.EmptyDatabase}) AND DATABASE() <> {sourceName};\nCREATE TEMPORARY TABLE guard{guard}(id int PRIMARY KEY);\nINSERT INTO guard{guard} VALUES (1), (IF(@clone{guard},2,1));");
        async Task Write(string sql)
        {
            if (adapter.pg) await writer.WriteLineAsync(sql + ";");
            else
            {
                // MySQL DDL commits implicitly. Even a client configured to
                // continue on error must not run writes after a failed guard.
                await writer.WriteLineAsync($"SET @ddl{guard}=IF(@clone{guard},'{sql.Replace("'","''")}','DO 0');");
                await writer.WriteLineAsync($"PREPARE cmd{guard} FROM @ddl{guard}; EXECUTE cmd{guard}; DEALLOCATE PREPARE cmd{guard};");
            }
        }
        await adapter.TransferAsync(source,request,CloneCopyRules.CreateSalt(),Write,null,null,ct);
        if (adapter.pg) await writer.WriteLineAsync("COMMIT;");
        else await writer.WriteLineAsync($"DROP TEMPORARY TABLE guard{guard}; SET @clone{guard}=NULL; SET @ddl{guard}=NULL; SET SESSION time_zone=@tz{guard}; SET @tz{guard}=NULL;");
        await writer.FlushAsync(ct);
    }
}
