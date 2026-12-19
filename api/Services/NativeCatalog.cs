using System.Data.Common;
using System.Text.RegularExpressions;
using Dapper;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

// Metadata stays on the selected database and is read through the profile
// already authorized for this request. No stored routine is invoked.
internal static class NativeCatalog
{
    internal const string Failure = "Could not read database metadata. Check the selected database and catalog permissions.";
    private const int DefinitionLimit = 100_000;
    private static bool Postgres(string engine) => engine switch
    {
        DatabaseEngines.PostgreSql => true,
        DatabaseEngines.MySql => false,
        _ => throw new UnsupportedEngineException()
    };
    private static CommandDefinition Query(string sql, CancellationToken ct, object? args = null) =>
        new(sql, args, commandTimeout: 20, cancellationToken:ct);

    private static async Task<T> ReadAsync<T>(string engine, string value, CancellationToken ct, Func<DbConnection, Task<T>> read)
    {
        await using var db = TargetConnections.Create(engine, value);
        await db.OpenAsync(ct);
        CheckDatabase(engine, db);
        return await read(db);
    }

    private static void CheckDatabase(string engine, DbConnection db)
    {
        if (!Postgres(engine) && string.IsNullOrEmpty(db.Database))
            throw new InvalidOperationException("Select a MySQL database in the connection profile first.");
    }

    internal static Task<DatabaseCatalogView> CatalogAsync(string engine, string connection, CancellationToken ct) =>
        ReadAsync(engine, connection, ct, db => CatalogAsync(engine, db, ct));

    internal static async Task<DatabaseCatalogView> CatalogAsync(string engine, DbConnection db, CancellationToken ct)
    {
        CheckDatabase(engine, db);
        var pg = Postgres(engine);
        var relations = (await db.QueryAsync<(string Schema,string Name,string Type,int Count)>(Query(pg ? """
            SELECT t.table_schema, t.table_name, t.table_type, count(c.column_name)::int
            FROM information_schema.tables t LEFT JOIN information_schema.columns c
              ON c.table_schema=t.table_schema AND c.table_name=t.table_name
            WHERE t.table_schema NOT IN ('pg_catalog','information_schema') AND t.table_schema !~ '^pg_'
              AND t.table_type IN ('BASE TABLE','VIEW')
            GROUP BY t.table_schema,t.table_name,t.table_type ORDER BY 1,2
            """ : """
            SELECT t.table_schema,t.table_name,t.table_type,
                (SELECT count(*) FROM information_schema.columns c
                 WHERE BINARY c.table_schema=BINARY t.table_schema AND BINARY c.table_name=BINARY t.table_name)
            FROM information_schema.tables t
            WHERE BINARY t.table_schema=BINARY DATABASE() AND t.table_type IN ('BASE TABLE','VIEW')
            ORDER BY 1,2
            """, ct))).ToArray();
        var routines = await db.QueryAsync<(string Schema,string Name,string Type)>(Query(pg ? """
            SELECT n.nspname, p.proname, CASE WHEN p.prokind='p' THEN 'procedure'
                WHEN p.proretset THEN 'tableFunction' ELSE 'scalarFunction' END
            FROM pg_catalog.pg_proc p JOIN pg_catalog.pg_namespace n ON n.oid=p.pronamespace
            WHERE n.nspname !~ '^pg_' AND n.nspname <> 'information_schema' AND p.prokind IN ('f','p')
              AND has_schema_privilege(n.oid,'USAGE') AND has_function_privilege(p.oid,'EXECUTE')
              AND NOT EXISTS (SELECT 1 FROM pg_catalog.pg_depend d WHERE d.classid='pg_proc'::regclass
                AND d.objid=p.oid AND d.deptype='e')
            ORDER BY 1,2
            """ : """
            SELECT routine_schema, routine_name, CASE WHEN routine_type='PROCEDURE' THEN 'procedure' ELSE 'scalarFunction' END
            FROM information_schema.routines WHERE BINARY routine_schema=BINARY DATABASE() ORDER BY 1,2
            """, ct));
        DatabaseTypeView[] types = [];
        if (pg)
        {
            var rows = await db.QueryAsync<(string Schema,string Name,string Base,bool Nullable)>(Query("""
                SELECT n.nspname,t.typname,CASE WHEN t.typtype='e' THEN 'enum' ELSE format_type(t.typbasetype,t.typtypmod) END, NOT t.typnotnull
                FROM pg_catalog.pg_type t JOIN pg_catalog.pg_namespace n ON n.oid=t.typnamespace
                WHERE t.typtype IN ('d','e') AND n.nspname !~ '^pg_' AND n.nspname <> 'information_schema'
                  AND has_schema_privilege(n.oid,'USAGE') AND has_type_privilege(t.oid,'USAGE') ORDER BY 1,2
                """, ct));
            types = rows.Select(t => new DatabaseTypeView(t.Schema,t.Name,"userDefinedType",t.Base,t.Nullable)).ToArray();
        }
        return new(relations.Where(t=>t.Type=="BASE TABLE").Select(t=>new DatabaseTableView(t.Schema,t.Name,t.Count)).ToArray(),
            relations.Where(t=>t.Type=="VIEW").Select(t=>new DatabaseNamedObjectView(t.Schema,t.Name)).ToArray(),
            routines.Select(t=>new DatabaseRoutineView(t.Schema,t.Name,t.Type)).ToArray(), types, [], engine);
    }

    internal static Task<DatabaseRelationshipView[]> RelationshipsAsync(string engine, string connection, CancellationToken ct) =>
        ReadAsync(engine, connection, ct, async db =>
        {
            var rows = await db.QueryAsync<(string Key,string FromSchema,string FromTable,string FromColumn,string ToSchema,string ToTable,string ToColumn)>(
                Query(Postgres(engine) ? """
                SELECT k.conname,ns.nspname,s.relname,sc.attname,nt.nspname,t.relname,tc.attname
                FROM pg_catalog.pg_constraint k
                JOIN pg_catalog.pg_class s ON s.oid=k.conrelid JOIN pg_catalog.pg_namespace ns ON ns.oid=s.relnamespace
                JOIN pg_catalog.pg_class t ON t.oid=k.confrelid JOIN pg_catalog.pg_namespace nt ON nt.oid=t.relnamespace
                CROSS JOIN LATERAL unnest(k.conkey,k.confkey) WITH ORDINALITY AS pair(src,dst,ord)
                JOIN pg_catalog.pg_attribute sc ON sc.attrelid=s.oid AND sc.attnum=pair.src
                JOIN pg_catalog.pg_attribute tc ON tc.attrelid=t.oid AND tc.attnum=pair.dst
                WHERE k.contype='f' AND has_table_privilege(s.oid,'SELECT') AND has_table_privilege(t.oid,'SELECT')
                ORDER BY 2,3,1,pair.ord
                """ : """
                SELECT constraint_name,table_schema,table_name,column_name,referenced_table_schema,referenced_table_name,referenced_column_name
                FROM information_schema.key_column_usage
                WHERE BINARY table_schema=BINARY DATABASE() AND BINARY referenced_table_schema=BINARY DATABASE() AND referenced_table_name IS NOT NULL
                ORDER BY table_schema,table_name,constraint_name,ordinal_position
                """, ct));
            return rows.Select(r=>new DatabaseRelationshipView(r.Key,r.FromSchema,r.FromTable,r.FromColumn,r.ToSchema,r.ToTable,r.ToColumn,false)).ToArray();
        });

    private static async Task<string?> KindAsync(string engine, DbConnection db, string schema, string name, CancellationToken ct)
    {
        if (!Postgres(engine) && schema != db.Database) return null;
        var found = (await db.QueryAsync<string>(Query(Postgres(engine) ? """
            SELECT CASE WHEN table_type='VIEW' THEN 'view' ELSE 'table' END FROM information_schema.tables
            WHERE table_schema=@schema AND table_name=@name
            UNION ALL
            SELECT CASE WHEN p.prokind='p' THEN 'procedure' WHEN p.proretset THEN 'tableFunction' ELSE 'scalarFunction' END
            FROM pg_catalog.pg_proc p JOIN pg_catalog.pg_namespace n ON p.pronamespace=n.oid
            WHERE n.nspname=@schema AND p.proname=@name AND p.prokind IN ('p','f') AND has_function_privilege(p.oid,'EXECUTE')
            """ : """
            SELECT CASE WHEN table_type='VIEW' THEN 'view' ELSE 'table' END FROM information_schema.tables
            WHERE BINARY table_schema=BINARY @schema AND BINARY table_name=BINARY @name
            UNION ALL
            SELECT CASE WHEN routine_type='PROCEDURE' THEN 'procedure' ELSE 'scalarFunction' END FROM information_schema.routines
            WHERE BINARY routine_schema=BINARY @schema AND BINARY routine_name=BINARY @name
            """,ct,new {schema,name}))).ToArray();
        if (found.Length > 1) throw new InvalidOperationException("This name has multiple objects or overloads. Select a unique object.");
        return found.SingleOrDefault();
    }

    internal static Task<DatabaseObjectDetailView?> ObjectAsync(string engine,string connection,string schema,string name,CancellationToken ct) =>
        ReadAsync<DatabaseObjectDetailView?>(engine,connection,ct,async db =>
        {
            var type = await KindAsync(engine, db, schema, name, ct);
            if (type is null) return null;
            var pg = Postgres(engine);
            DatabaseColumnView[] columns = [];
            DatabaseParameterView[] parameters = [];
            if (type is "table" or "view")
            {
                var rows = await db.QueryAsync<(int Ordinal,string Name,string Type,bool Nullable,bool Identity,bool Computed)>(Query(pg ? """
                    SELECT a.attnum,a.attname,format_type(a.atttypid,a.atttypmod),NOT a.attnotnull,
                           a.attidentity<>'' OR pg_get_serial_sequence(format('%I.%I',n.nspname,c.relname),a.attname) IS NOT NULL,
                           a.attgenerated<>''
                    FROM pg_catalog.pg_attribute a JOIN pg_catalog.pg_class c ON c.oid=a.attrelid
                    JOIN pg_catalog.pg_namespace n ON c.relnamespace=n.oid
                    WHERE n.nspname=@schema AND c.relname=@name AND a.attnum>0 AND NOT a.attisdropped
                      AND has_column_privilege(c.oid,a.attnum,'SELECT,INSERT,UPDATE,REFERENCES') ORDER BY a.attnum
                    """ : """
                    SELECT ordinal_position,column_name,column_type,is_nullable='YES',
                           extra LIKE '%auto_increment%',generation_expression<>''
                    FROM information_schema.columns WHERE BINARY table_schema=BINARY @schema AND BINARY table_name=BINARY @name ORDER BY ordinal_position
                    """,ct,new { schema,name }));
                columns = rows.Select(r=>new DatabaseColumnView(r.Ordinal,r.Name,r.Type,r.Nullable,r.Identity,r.Computed,r.Computed)).ToArray();
            }
            else
            {
                var rows = await db.QueryAsync<(int Ordinal,string? Name,string Type,bool Output,bool InputOutput)>(Query(pg ? """
                    SELECT p.ordinal_position,p.parameter_name,p.data_type,p.parameter_mode IN ('OUT','INOUT'),p.parameter_mode='INOUT'
                    FROM information_schema.parameters p JOIN information_schema.routines r
                    ON r.specific_schema=p.specific_schema AND r.specific_name=p.specific_name
                    WHERE r.routine_schema=@schema AND r.routine_name=@name ORDER BY p.ordinal_position
                    """ : """
                    SELECT ordinal_position,parameter_name,dtd_identifier,COALESCE(parameter_mode IN ('OUT','INOUT'),0),COALESCE(parameter_mode='INOUT',0)
                    FROM information_schema.parameters WHERE BINARY specific_schema=BINARY @schema AND BINARY specific_name=BINARY @name ORDER BY ordinal_position
                    """,ct,new {schema,name}));
                parameters = rows.Select(r=>new DatabaseParameterView(r.Ordinal,r.Name,r.Type,r.Output,r.InputOutput)).ToArray();
            }
            string? definition = null;
            if (type != "table")
            {
                try { definition = await DefinitionAsync(engine,db,schema,name,type,ct); }
                catch (DbException) when (!ct.IsCancellationRequested) { /* descriptive metadata is still useful */ }
            }
            var truncated = definition?.Length > DefinitionLimit;
            return new(schema,name,type,truncated ? definition![..DefinitionLimit] : definition,truncated,columns,parameters);
        });

    internal static async Task<string> DefinitionAsync(string engine, DbConnection db, string schema, string name, string type, CancellationToken ct)
    {
        var pg = Postgres(engine);
        var qualified = NativeSql.Quote(engine,schema) + "." + NativeSql.Quote(engine,name);
        var keyword = Keyword(type);
        if (!pg)
        {
            if (schema != db.Database) throw new InvalidOperationException("Select the source database first.");
            await using var command = db.CreateCommand();
            command.CommandTimeout = 20;
            command.CommandText = $"SHOW CREATE {keyword} {qualified}";
            await using var rows = await command.ExecuteReaderAsync(ct);
            var ordinal = type is "view" or "table" ? 1 : 2;
            if (!await rows.ReadAsync(ct) || rows.IsDBNull(ordinal)) throw new InvalidOperationException(Failure);
            var sql = rows.GetString(ordinal);
            // Do not export the owner's login or volatile next identity value.
            if (type == "table")
            {
                // AUTO_INCREMENT is a live counter, not part of schema identity.
                sql = Regex.Replace(sql, @"(?<=\) ENGINE=[A-Za-z0-9_]+) AUTO_INCREMENT=\d+\b", "");
            }
            else
            {
                sql = Regex.Replace(sql, @"^(CREATE (?:ALGORITHM=\w+ )?)DEFINER=`(?:``|[^`])*`@`(?:``|[^`])*` ", "$1", RegexOptions.IgnoreCase);
                if (type == "view") sql = StripDatabase(sql, NativeSql.Quote(engine,schema));
            }
            return sql.TrimEnd().TrimEnd(';') + ";";
        }
        if (type == "table") return await PostgresTableAsync(db,schema,name,qualified,ct);
        if (type == "view")
        {
            var view = await db.QuerySingleAsync<(string Sql,string Columns,string? Options)>(Query("""
                SELECT pg_get_viewdef(c.oid,false),
                    (SELECT string_agg(quote_ident(a.attname), ', ' ORDER BY a.attnum)
                     FROM pg_catalog.pg_attribute a WHERE a.attrelid=c.oid AND a.attnum>0 AND NOT a.attisdropped),
                    array_to_string(c.reloptions, ', ')
                FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON c.relnamespace=n.oid
                WHERE n.nspname=@schema AND c.relname=@name AND c.relkind='v'
                """,ct,new {schema,name}));
            // Explicit columns preserve aliases and reloptions retain security_invoker,
            // security_barrier and check_option rather than accidentally widening access.
            var options = string.IsNullOrEmpty(view.Options) ? "" : $" WITH ({view.Options})";
            return $"CREATE OR REPLACE VIEW {qualified} ({view.Columns}){options} AS\n{view.Sql.TrimEnd().TrimEnd(';')};";
        }
        var rowsPg = await db.QueryAsync<string>(Query("""
            SELECT pg_get_functiondef(p.oid) FROM pg_catalog.pg_proc p
            JOIN pg_catalog.pg_namespace n ON n.oid=p.pronamespace WHERE n.nspname=@schema AND p.proname=@name
              AND p.prokind IN ('f','p') AND has_function_privilege(p.oid,'EXECUTE')
            """,ct,new {schema,name}));
        return rowsPg.Single().TrimEnd().TrimEnd(';') + ";";
    }

    private static string StripDatabase(string sql, string database) =>
        Regex.Replace(sql, @"'(?:''|\\.|[^'\\])*'|`(?:``|[^`])*`\.(?=`(?:``|[^`])*`)|`(?:``|[^`])*`", m =>
            m.Value == database + "." ? "" : m.Value);

    private static string Keyword(string type) => type switch
    {
        "table" => "TABLE", "view" => "VIEW", "procedure" => "PROCEDURE",
        "scalarFunction" or "tableFunction" => "FUNCTION",
        _ => throw new InvalidOperationException("Unsupported native object type.")
    };

    internal static Task<DatabaseObjectScriptView?> ScriptAsync(string engine,string connection,string schema,string name,string action,CancellationToken ct) =>
        ReadAsync<DatabaseObjectScriptView?>(engine,connection,ct,async db =>
        {
            var type = await KindAsync(engine,db,schema,name,ct);
            if (type is null) return null;
            var qualified = NativeSql.Quote(engine,schema)+"."+NativeSql.Quote(engine,name);
            string sql;
            if (action == "drop")
            {
                if (Postgres(engine) && type is "procedure" or "scalarFunction" or "tableFunction")
                {
                    var args = await db.QuerySingleAsync<string>(Query("""
                        SELECT pg_get_function_identity_arguments(p.oid) FROM pg_catalog.pg_proc p
                        JOIN pg_catalog.pg_namespace n ON n.oid=p.pronamespace
                        WHERE n.nspname=@schema AND p.proname=@name AND p.prokind IN ('p','f')
                        """,ct,new {schema,name}));
                    qualified += $"({args})";
                }
                sql = $"DROP {Keyword(type)} {qualified};";
            }
            else
            {
                sql = await DefinitionAsync(engine,db,schema,name,type,ct);
                if (action == "create") sql = Regex.Replace(sql, "^CREATE OR REPLACE ", "CREATE ");
                else if (type == "table" || (!Postgres(engine) && type != "view"))
                    throw new InvalidOperationException("Use Create or Drop for this object.");
                else if (!Postgres(engine)) sql = Regex.Replace(sql, "^CREATE ", "CREATE OR REPLACE ");
            }
            return new(schema,name,type,sql);
        });

    private static async Task<string> PostgresTableAsync(DbConnection db,string schema,string name,string qualified,CancellationToken ct)
    {
        var args = new {schema,name};
        var table = await db.QuerySingleAsync<(long Id,bool Complex,bool Unlogged)>(Query("""
            SELECT c.oid::bigint,c.relkind<>'r' OR c.relispartition OR c.relhassubclass OR c.relrowsecurity
                OR EXISTS (SELECT 1 FROM pg_catalog.pg_inherits i WHERE i.inhrelid=c.oid), c.relpersistence='u'
            FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON c.relnamespace=n.oid
            WHERE n.nspname=@schema AND c.relname=@name AND has_table_privilege(c.oid,'SELECT')
            """,ct,args));
        if (table.Complex) throw new InvalidOperationException("Partitioned, inherited and row-secured tables need a manual schema export.");
        var rel = new { id=table.Id };
        // Preserve the declared sequence options but never its live counter.
        // Serial columns own an independent sequence. Identity columns create
        // their sequence as part of the column declaration.
        var serials = (await db.QueryAsync<(string Create, string Attach)>(Query("""
            SELECT format('CREATE SEQUENCE %I.%I AS %s INCREMENT BY %s MINVALUE %s MAXVALUE %s START WITH %s CACHE %s %s;',
                       n.nspname, c.relname, s.seqtypid::regtype, s.seqincrement, s.seqmin, s.seqmax, s.seqstart, s.seqcache,
                       CASE WHEN s.seqcycle THEN 'CYCLE' ELSE 'NO CYCLE' END),
                   format('ALTER SEQUENCE %I.%I OWNED BY %I.%I.%I;', n.nspname, c.relname, @schema, @name, a.attname)
            FROM pg_catalog.pg_depend d JOIN pg_catalog.pg_sequence s ON s.seqrelid=d.objid
            JOIN pg_catalog.pg_class c ON c.oid=s.seqrelid JOIN pg_catalog.pg_namespace n ON n.oid=c.relnamespace
            JOIN pg_catalog.pg_attribute a ON a.attrelid=d.refobjid AND a.attnum=d.refobjsubid
            WHERE d.classid='pg_class'::regclass AND d.refclassid='pg_class'::regclass
              AND d.deptype='a' AND d.refobjid=CAST(@id AS oid)
            ORDER BY a.attnum,c.relname
            """,ct,new {id=table.Id,schema,name}))).ToArray();
        var parts = (await db.QueryAsync<string>(Query("""
            SELECT quote_ident(a.attname) || ' ' || format_type(a.atttypid,a.atttypmod)
                || CASE WHEN a.attcollation<>t.typcollation AND a.attcollation<>0 THEN ' COLLATE '||a.attcollation::regcollation::text ELSE '' END
                || CASE WHEN a.attidentity<>'' THEN
                          format(' GENERATED %s AS IDENTITY (SEQUENCE NAME %I.%I INCREMENT BY %s MINVALUE %s MAXVALUE %s START WITH %s CACHE %s %s)',
                            CASE WHEN a.attidentity='a' THEN 'ALWAYS' ELSE 'BY DEFAULT' END,
                            n.nspname,c.relname,s.seqincrement,s.seqmin,s.seqmax,s.seqstart,s.seqcache,
                            CASE WHEN s.seqcycle THEN 'CYCLE' ELSE 'NO CYCLE' END)
                        WHEN a.attgenerated<>'' THEN ' GENERATED ALWAYS AS ('||pg_get_expr(d.adbin,d.adrelid)||') '||
                          CASE WHEN a.attgenerated='v' THEN 'VIRTUAL' ELSE 'STORED' END
                        WHEN d.oid IS NOT NULL THEN ' DEFAULT '||pg_get_expr(d.adbin,d.adrelid)
                        ELSE '' END
                || CASE WHEN a.attnotnull THEN ' NOT NULL' ELSE '' END
            FROM pg_catalog.pg_attribute a JOIN pg_catalog.pg_type t ON t.oid=a.atttypid
            LEFT JOIN pg_catalog.pg_attrdef d ON d.adrelid=a.attrelid AND d.adnum=a.attnum
            LEFT JOIN pg_catalog.pg_sequence s ON a.attidentity<>'' AND s.seqrelid=pg_get_serial_sequence(format('%I.%I',@schema,@name),a.attname)::regclass
            LEFT JOIN pg_catalog.pg_class c ON c.oid=s.seqrelid LEFT JOIN pg_catalog.pg_namespace n ON n.oid=c.relnamespace
            WHERE a.attrelid=CAST(@id AS oid) AND a.attnum>0 AND NOT a.attisdropped ORDER BY a.attnum
            """,ct,new {id=table.Id,schema,name}))).ToList();
        parts.AddRange(await db.QueryAsync<string>(Query("""
            SELECT 'CONSTRAINT '||quote_ident(conname)||' '||pg_get_constraintdef(oid,false)
            FROM pg_catalog.pg_constraint WHERE conrelid=CAST(@id AS oid) AND contype IN ('p','u','c','f','x')
            ORDER BY conname
            """,ct,rel)));
        var indexes = await db.QueryAsync<string>(Query("""
            SELECT pg_get_indexdef(i.indexrelid)||';' FROM pg_catalog.pg_index i
            WHERE i.indrelid=CAST(@id AS oid) AND NOT EXISTS
                (SELECT 1 FROM pg_catalog.pg_constraint k WHERE k.conindid=i.indexrelid AND k.conrelid=i.indrelid)
            ORDER BY 1
            """,ct,rel));
        return string.Join("\n", serials.Select(s => s.Create)
            .Append($"CREATE {(table.Unlogged ? "UNLOGGED " : "")}TABLE {qualified} (\n  {string.Join(",\n  ",parts)}\n);")
            .Concat(serials.Select(s => s.Attach)).Concat(indexes));
    }
}
