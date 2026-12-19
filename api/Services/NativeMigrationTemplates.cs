using System.Text.Json;
using Dapper;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

// Inputs are checked by MigrationTemplates.Build before any interpolation.
// MySQL scripts always operate in the target's selected database.
internal static class NativeMigrationTemplates
{
    internal static SchemaMigrationDraftView Build(MigrationTemplateRequest request)
    {
        var pg = request.Engine == DatabaseEngines.PostgreSql;
        string Q(string value) => NativeSql.Quote(request.Engine, value);
        var table = pg ? $"{Q(request.Schema)}.{Q(request.Table)}" : Q(request.Table);
        var column = Q(request.Column);
        var type = request.Type switch
        {
            "bit" => "boolean",
            "uniqueidentifier" => pg ? "uuid" : "char(36)",
            "datetime2(7)" => pg ? "timestamp(6)" : "datetime(6)",
            "nvarchar(200)" => "varchar(200)",
            "nvarchar(4000)" => "varchar(4000)",
            _ => request.Type
        };
        var drop = $"ALTER TABLE {table} DROP COLUMN {column};";
        var warnings = new List<string>();
        var external = !pg || request.Kind == "Backfill";
        string up, down = "";
        switch (request.Kind)
        {
            case "Expand":
                up = $"ALTER TABLE {table} ADD COLUMN {column} {type} NULL;";
                down = drop;
                warnings.Add("The Down script drops the new column and its data. Check readers and writers first.");
                break;
            case "Contract":
                up = drop;
                warnings.Add("This change permanently drops the column and has no Down script. Verify the backup and all dependencies first.");
                break;
            default:
                var key = Q(request.KeyColumn!);
                var source = Q(request.SourceColumn!);
                var hash = ReleaseService.Hash(JsonSerializer.Serialize(request));
                up = pg ? PostgresBackfill(request, table, column, source, key, hash)
                    : MySqlBackfill(request, table, column, source, key, hash);
                warnings.Add("Each chunk commits with a checkpoint. Preserve the ID, migration definition and key values. Coordinate writes, reconcile interrupted work and verify the data before contract. There is no automatic Down.");
                if (!pg) warnings.Add("MySQL requires InnoDB and routine privileges. If interrupted, inspect the generated procedure and remove it before resuming.");
                break;
        }
        if (external) warnings.Add("External mode cannot be transaction simulated. A failed operation may require reconciliation.");
        var text = (external ? "-- +migrate Transaction External\n" : "") + $"-- +migrate Up\n{up}\n\n-- +migrate Down\n{down}\n";
        return new($"{request.Version}_{request.Kind.ToLowerInvariant()}.sql", request.Version, text, 1, warnings.ToArray());
    }

    private static string PostgresBackfill(MigrationTemplateRequest r, string table, string column, string source, string key, string hash) => $$"""
DO $sqldeploy$
DECLARE
    v_id uuid := '{{r.BackfillId}}';
    v_last bigint; v_upper bigint; v_next bigint; v_rows bigint; v_hash text;
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_catalog.pg_index i JOIN pg_catalog.pg_attribute a ON a.attrelid=i.indrelid AND a.attnum=i.indkey[0]
        WHERE i.indrelid='{{table}}'::regclass AND i.indisunique AND i.indisvalid AND i.indnkeyatts=1 AND i.indpred IS NULL
          AND a.attname='{{r.KeyColumn}}' AND a.attnotnull AND a.atttypid IN ('smallint'::regtype,'integer'::regtype,'bigint'::regtype)
    ) THEN RAISE EXCEPTION 'A nonnullable unique integer key is required'; END IF;
    IF NOT EXISTS (
        SELECT 1 FROM pg_catalog.pg_attribute s JOIN pg_catalog.pg_attribute d ON d.attrelid=s.attrelid
        WHERE s.attrelid='{{table}}'::regclass AND s.attname='{{r.SourceColumn}}' AND d.attname='{{r.Column}}'
          AND s.atttypid=d.atttypid AND s.atttypmod=d.atttypmod AND d.attgenerated='' AND d.attidentity='' AND NOT d.attnotnull
    ) THEN RAISE EXCEPTION 'Columns must match with a nullable writable destination'; END IF;
    CREATE TABLE IF NOT EXISTS public.__sql_deploy_backfills(
        id uuid PRIMARY KEY, definition_hash text NOT NULL, upper_key bigint, last_key bigint,
        rows_changed bigint NOT NULL DEFAULT 0, status text NOT NULL, updated_at timestamp NOT NULL DEFAULT (clock_timestamp() AT TIME ZONE 'UTC'));
    INSERT INTO public.__sql_deploy_backfills(id,definition_hash,upper_key,status)
        SELECT v_id,'{{hash}}',max({{key}}),'Running' FROM {{table}} ON CONFLICT(id) DO NOTHING;
    LOOP
        SELECT last_key,upper_key,definition_hash INTO STRICT v_last,v_upper,v_hash
            FROM public.__sql_deploy_backfills WHERE id=v_id FOR UPDATE;
        IF v_hash <> '{{hash}}' THEN RAISE EXCEPTION 'Backfill definition changed'; END IF;
        SELECT max(batch.k) INTO v_next FROM (
            SELECT t.{{key}} AS k FROM {{table}} t WHERE (v_last IS NULL OR t.{{key}}>v_last)
                AND t.{{key}}<=v_upper ORDER BY t.{{key}} LIMIT {{r.BatchSize}} FOR UPDATE) batch;
        IF v_next IS NULL THEN
            UPDATE public.__sql_deploy_backfills SET status='Completed',updated_at=clock_timestamp() AT TIME ZONE 'UTC' WHERE id=v_id;
            EXIT;
        END IF;
        UPDATE {{table}} AS t SET {{column}}=t.{{source}}
            WHERE (v_last IS NULL OR t.{{key}}>v_last) AND t.{{key}}<=v_next AND t.{{column}} IS NULL;
        GET DIAGNOSTICS v_rows = ROW_COUNT;
        UPDATE public.__sql_deploy_backfills SET last_key=v_next,rows_changed=rows_changed+v_rows,
            updated_at=clock_timestamp() AT TIME ZONE 'UTC' WHERE id=v_id;
        COMMIT;
    END LOOP;
END
$sqldeploy$;
""";

    private static string MySqlBackfill(MigrationTemplateRequest r, string table, string column, string source, string key, string hash) => $$"""
CREATE TABLE IF NOT EXISTS __sql_deploy_backfills(
    id char(36) PRIMARY KEY, definition_hash char(64) NOT NULL, upper_key bigint, last_key bigint,
    rows_changed bigint NOT NULL DEFAULT 0, status varchar(20) NOT NULL, updated_at datetime(6) NOT NULL) ENGINE=InnoDB;
CREATE PROCEDURE __sql_deploy_fill_{{r.BackfillId:N}}()
SQL SECURITY INVOKER
BEGIN
    DECLARE v_last,v_upper,v_next,v_rows bigint;
    DECLARE v_hash char(64);
    DECLARE EXIT HANDLER FOR SQLEXCEPTION BEGIN ROLLBACK; RESIGNAL; END;
    IF NOT EXISTS (
        SELECT 1 FROM information_schema.columns c JOIN information_schema.statistics s
            ON s.table_schema=c.table_schema AND s.table_name=c.table_name AND s.column_name=c.column_name
        JOIN information_schema.tables t ON t.table_schema=c.table_schema AND t.table_name=c.table_name
        WHERE c.table_schema=DATABASE() AND c.table_name='{{r.Table}}' AND c.column_name='{{r.KeyColumn}}' AND t.engine='InnoDB'
            AND c.is_nullable='NO' AND c.data_type IN ('tinyint','smallint','mediumint','int','bigint') AND c.column_type NOT LIKE '%unsigned%'
            AND s.non_unique=0 AND s.seq_in_index=1 AND NOT EXISTS (
                SELECT 1 FROM information_schema.statistics x WHERE x.table_schema=s.table_schema AND x.table_name=s.table_name
                    AND x.index_name=s.index_name AND x.seq_in_index>1)
    ) THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='InnoDB and a unique signed integer key are required'; END IF;
    IF NOT EXISTS (
        SELECT 1 FROM information_schema.columns s JOIN information_schema.columns d ON d.table_schema=s.table_schema AND d.table_name=s.table_name
        WHERE s.table_schema=DATABASE() AND s.table_name='{{r.Table}}' AND s.column_name='{{r.SourceColumn}}' AND d.column_name='{{r.Column}}'
            AND s.column_type=d.column_type AND s.collation_name <=> d.collation_name AND d.is_nullable='YES' AND d.generation_expression=''
    ) THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Columns must match with a nullable writable destination'; END IF;
    INSERT INTO __sql_deploy_backfills(id,definition_hash,upper_key,status,updated_at)
        SELECT '{{r.BackfillId}}','{{hash}}',max({{key}}),'Running',UTC_TIMESTAMP(6) FROM {{table}}
        ON DUPLICATE KEY UPDATE id=__sql_deploy_backfills.id;
    chunks: LOOP
        START TRANSACTION;
        SELECT last_key,upper_key,definition_hash INTO v_last,v_upper,v_hash
            FROM __sql_deploy_backfills WHERE id='{{r.BackfillId}}' FOR UPDATE;
        IF v_hash IS NULL OR v_hash <> '{{hash}}' THEN SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='Backfill definition changed'; END IF;
        SELECT max(batch.k) INTO v_next FROM (
            SELECT t.{{key}} AS k FROM {{table}} t WHERE (v_last IS NULL OR t.{{key}}>v_last)
                AND t.{{key}}<=v_upper ORDER BY t.{{key}} LIMIT {{r.BatchSize}} FOR UPDATE) batch;
        IF v_next IS NULL THEN
            UPDATE __sql_deploy_backfills SET status='Completed',updated_at=UTC_TIMESTAMP(6) WHERE id='{{r.BackfillId}}';
            COMMIT;
            LEAVE chunks;
        END IF;
        UPDATE {{table}} t SET t.{{column}}=t.{{source}}
            WHERE (v_last IS NULL OR t.{{key}}>v_last) AND t.{{key}}<=v_next AND t.{{column}} IS NULL;
        SET v_rows=ROW_COUNT();
        UPDATE __sql_deploy_backfills SET last_key=v_next,rows_changed=rows_changed+v_rows,updated_at=UTC_TIMESTAMP(6) WHERE id='{{r.BackfillId}}';
        COMMIT;
    END LOOP;
END;
CALL __sql_deploy_fill_{{r.BackfillId:N}}();
DROP PROCEDURE __sql_deploy_fill_{{r.BackfillId:N}};
""";

    internal static async Task<object[]> CheckpointsAsync(string engine, string value, CancellationToken ct)
    {
        await using var db = TargetConnections.Create(engine, value);
        await db.OpenAsync(ct);
        var pg = engine == DatabaseEngines.PostgreSql;
        var exists = pg ? "SELECT pg_catalog.to_regclass('public.__sql_deploy_backfills') IS NOT NULL"
            : "SELECT EXISTS(SELECT 1 FROM information_schema.tables WHERE table_schema=DATABASE() AND table_name='__sql_deploy_backfills')";
        if (!await db.ExecuteScalarAsync<bool>(new CommandDefinition(exists, commandTimeout:30, cancellationToken:ct))) return [];
        var table = pg ? "public.__sql_deploy_backfills" : "__sql_deploy_backfills";
        var entries = await db.QueryAsync<(string Id, string Hash, long? Upper, long? Last, long Changed, string Status, DateTime Updated)>(
            new CommandDefinition($"SELECT CAST(id AS {(pg ? "text" : "CHAR(36)")}),definition_hash,upper_key,last_key,rows_changed,status,updated_at FROM {table} ORDER BY updated_at DESC LIMIT 200",
                commandTimeout:30, cancellationToken:ct));
        return entries.Select(e => new { id=e.Id, definitionHash=e.Hash, upperKey=e.Upper, lastKey=e.Last,
            rowsChanged=e.Changed, status=e.Status, updatedAtUtc=DateTime.SpecifyKind(e.Updated, DateTimeKind.Utc) }).ToArray();
    }
}
