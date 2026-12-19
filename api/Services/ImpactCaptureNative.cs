using System.Data.Common;
using Dapper;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

public sealed partial class ImpactCapture
{
    private static async Task<ImpactCaptureResult> CaptureNativeAsync(string engine,string value,bool blocking,CancellationToken ct)
    {
        await using var db=TargetConnections.Create(engine,value);
        await db.OpenAsync(ct);
        var pg=engine==DatabaseEngines.PostgreSql;
        var identity=await NativeMigrations.IdentityAsync(db,ct);
        CommandDefinition Query(string sql)=>new(sql,commandTimeout:30,cancellationToken:ct);
        var objects=(await db.QueryAsync<(string Schema,string Name,string Type)>(Query(pg ? """
            SELECT table_schema,table_name,CASE WHEN table_type='VIEW' THEN 'View' ELSE 'Table' END
            FROM information_schema.tables
            WHERE table_schema NOT IN ('pg_catalog','information_schema') AND left(table_schema,3)<>'pg_'
                AND table_type IN ('BASE TABLE','VIEW')
            UNION
            SELECT routine_schema,routine_name,CASE WHEN routine_type='PROCEDURE' THEN 'StoredProcedure' ELSE 'Function' END
            FROM information_schema.routines WHERE left(routine_schema,3)<>'pg_' AND routine_schema<>'information_schema'
            ORDER BY 1,2,3 LIMIT 5001
            """ : """
            SELECT table_schema,table_name,IF(table_type='VIEW','View','Table')
            FROM information_schema.tables WHERE BINARY table_schema=BINARY DATABASE()
            UNION ALL
            SELECT routine_schema,routine_name,IF(routine_type='PROCEDURE','StoredProcedure','Function')
            FROM information_schema.routines WHERE BINARY routine_schema=BINARY DATABASE()
            ORDER BY 1,2,3 LIMIT 5001
            """))).ToArray();
        var nodes=objects.Take(5000).Select(r=>new ImpactNode($"{r.Type}|{r.Schema}|{r.Name}",r.Schema,r.Name,r.Type))
            .ToDictionary(n=>n.Key,StringComparer.Ordinal);
        var refs=(await db.QueryAsync<(string Schema,string Name,string ToSchema,string ToName,string Kind)>(Query(pg ? """
            SELECT ns.nspname,s.relname,nt.nspname,t.relname,'ForeignKey'
            FROM pg_catalog.pg_constraint r
            JOIN pg_catalog.pg_class s ON s.oid=r.conrelid JOIN pg_catalog.pg_namespace ns ON ns.oid=s.relnamespace
            JOIN pg_catalog.pg_class t ON t.oid=r.confrelid JOIN pg_catalog.pg_namespace nt ON nt.oid=t.relnamespace
            WHERE r.contype='f' AND has_table_privilege(s.oid,'SELECT')
            UNION
            SELECT view_schema,view_name,table_schema,table_name,'View'
            FROM information_schema.view_table_usage WHERE left(view_schema,3)<>'pg_' AND view_schema<>'information_schema'
            ORDER BY 1,2,3,4 LIMIT 20001
            """ : """
            SELECT table_schema,table_name,referenced_table_schema,referenced_table_name,'ForeignKey'
            FROM information_schema.key_column_usage
            WHERE BINARY table_schema=BINARY DATABASE() AND referenced_table_name IS NOT NULL
            UNION
            SELECT view_schema,view_name,table_schema,table_name,'View'
            FROM information_schema.view_table_usage WHERE BINARY view_schema=BINARY DATABASE()
            ORDER BY 1,2,3,4 LIMIT 20001
            """))).ToArray();
        var edges=new List<ImpactEdge>();
        foreach (var r in refs.Take(20000))
        {
            var from=$"{(r.Kind=="View"?"View":"Table")}|{r.Schema}|{r.Name}";
            if (!nodes.ContainsKey(from)) continue;
            var to=$"Table|{r.ToSchema}|{r.ToName}";
            if (!nodes.ContainsKey(to)) to=$"View|{r.ToSchema}|{r.ToName}";
            if (!nodes.ContainsKey(to))
            {
                to=$"Unresolved|{r.ToSchema}|{r.ToName}";
                nodes.TryAdd(to,new(to,r.ToSchema,r.ToName,"Unknown",true,!pg && r.ToSchema!=identity.Database));
            }
            edges.Add(new(from,to,r.Kind));
        }
        var sizeStatus="AvailableApproximate";
        try
        {
            var sizes=await db.QueryAsync<(string Schema,string Name,long? Rows,long? Bytes)>(Query(pg ? """
                SELECT n.nspname,c.relname,CASE WHEN c.reltuples>=0 THEN c.reltuples::bigint END,
                    pg_catalog.pg_total_relation_size(c.oid)
                FROM pg_catalog.pg_class c JOIN pg_catalog.pg_namespace n ON n.oid=c.relnamespace
                WHERE c.relkind='r' AND left(n.nspname,3)<>'pg_' AND n.nspname<>'information_schema'
                    AND has_table_privilege(c.oid,'SELECT')
                ORDER BY 1,2 LIMIT 5000
                """ : """
                SELECT table_schema,table_name,table_rows,data_length+index_length
                FROM information_schema.tables WHERE BINARY table_schema=BINARY DATABASE() AND table_type='BASE TABLE'
                ORDER BY 1,2 LIMIT 5000
                """));
            foreach (var size in sizes)
            {
                var key=$"Table|{size.Schema}|{size.Name}";
                if (nodes.TryGetValue(key,out var node)) nodes[key]=node with {ApproximateRows=size.Rows,AllocatedBytes=size.Bytes};
            }
        }
        catch(DbException) when (!ct.IsCancellationRequested) { sizeStatus="Unavailable"; }
        var status=blocking?"Sampled":"NotRequested";
        var samples=new List<BlockingSample>();
        if (blocking)
        {
            try
            {
                var waits=await db.QueryAsync<(int Session,int Blocker,string Kind,long Ms)>(Query(pg ? """
                    SELECT a.pid,b.pid,coalesce(a.wait_event,'Lock'),
                        greatest(0,extract(epoch from (clock_timestamp()-l.waitstart))*1000)::bigint
                    FROM pg_catalog.pg_stat_activity a
                    CROSS JOIN LATERAL unnest(pg_catalog.pg_blocking_pids(a.pid)) AS b(pid)
                    LEFT JOIN pg_catalog.pg_locks l ON l.pid=a.pid AND NOT l.granted
                    WHERE a.datname=current_database() AND a.pid<>pg_backend_pid()
                    ORDER BY a.pid,b.pid LIMIT 101
                    """ : """
                    SELECT DISTINCT a.processlist_id,b.processlist_id,r.lock_type,
                        coalesce(a.processlist_time,0)*1000
                    FROM performance_schema.data_lock_waits w
                    JOIN performance_schema.data_locks r ON w.requesting_engine_lock_id=r.engine_lock_id AND w.engine=r.engine
                    JOIN performance_schema.threads a ON a.thread_id=w.requesting_thread_id
                    JOIN performance_schema.threads b ON b.thread_id=w.blocking_thread_id
                    WHERE BINARY r.object_schema=BINARY DATABASE() AND a.processlist_id IS NOT NULL AND b.processlist_id IS NOT NULL
                    ORDER BY 1,2 LIMIT 101
                    """));
                samples.AddRange(waits.Select(w=>new BlockingSample(w.Session,w.Blocker,w.Kind,w.Ms)));
                if (samples.Count>100) status="Truncated";
            }
            catch(DbException) when (!ct.IsCancellationRequested) { status="Unavailable"; }
        }
        return new(identity,new(nodes.Values.ToArray(),edges.Distinct().ToArray(),sizeStatus,status,
            samples.Take(100).ToArray(),objects.Length>5000 || refs.Length>20000));
    }
}
