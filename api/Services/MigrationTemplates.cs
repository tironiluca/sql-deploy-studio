using SqlDeploy.Api.Models;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SqlDeploy.Api.Services;

public sealed record MigrationTemplateRequest(string Kind,string Version,string Schema,string Table,string Column,string Type="nvarchar(200)",string? KeyColumn=null,string? SourceColumn=null,Guid? BackfillId=null,int BatchSize=1000, string Engine=DatabaseEngines.SqlServer);
public static class MigrationTemplates
{
    private static readonly string[] Types=["int","bigint","bit","nvarchar(200)","nvarchar(4000)","decimal(18,2)","datetime2(7)","uniqueidentifier"];
    public static SchemaMigrationDraftView Build(MigrationTemplateRequest request)
    {
        if(request.Kind is not ("Expand" or "Contract" or "Backfill") || request.Version is null || !Regex.IsMatch(request.Version,"^[A-Za-z0-9.-]{1,64}\\z")
            || new[]{request.Schema,request.Table,request.Column}.Any(s=>s is null || !Regex.IsMatch(s,"^[A-Za-z_][A-Za-z0-9_]{0,127}\\z")))
            throw new InvalidOperationException("Choose Expand, Contract or Backfill, a portable version, and simple SQL identifiers (letters, digits, underscores).");
        if (!DatabaseEngines.IsSupported(request.Engine)) throw new InvalidOperationException("Choose a supported database engine.");
        if (request.Engine != DatabaseEngines.SqlServer &&
            new[] { request.Schema, request.Table, request.Column, request.KeyColumn, request.SourceColumn }.Any(name => name?.Length > 63))
            throw new InvalidOperationException("Use native template identifiers of up to 63 characters.");
        var table=$"[{request.Schema}].[{request.Table}]";
        var column=$"[{request.Column}]";
        string up,down;string[] warnings;
        if(request.Kind=="Expand") {
            if(!Types.Contains(request.Type))throw new InvalidOperationException("Choose a supported nullable column type.");
            if (request.Engine != DatabaseEngines.SqlServer) return NativeMigrationTemplates.Build(request);
            up=$"IF OBJECT_ID(N'{table}',N'U') IS NULL THROW 51000, 'Expand table is missing.', 1;\nIF COL_LENGTH(N'{table}',N'{request.Column}') IS NOT NULL THROW 51000, 'Expand column already exists. Review its definition.', 1;\nALTER TABLE {table} ADD {column} {request.Type} NULL;";
            down=$"ALTER TABLE {table} DROP COLUMN {column};";
            warnings=["Deploy compatible application readers and writers before backfilling. Down drops this new column and its data; review dependent objects first."];
        }else if(request.Kind=="Contract") {
            if (request.Engine != DatabaseEngines.SqlServer) return NativeMigrationTemplates.Build(request);
            up=$"IF COL_LENGTH(N'{table}',N'{request.Column}') IS NULL THROW 51000, 'Contract column is missing.', 1;\nALTER TABLE {table} DROP COLUMN {column};";
            down="";
            warnings=["Contract permanently drops the selected column and has no automatic Down. Confirm all readers, writers, constraints and modules have migrated, validate the backfill, and verify a recovery backup before approval."];
        }else {
            if(request.BackfillId is null || request.BackfillId==Guid.Empty || request.BatchSize is <1 or >10000
                || new[]{request.KeyColumn,request.SourceColumn}.Any(s=>s is null || !Regex.IsMatch(s,"^[A-Za-z_][A-Za-z0-9_]{0,127}\\z"))
                || new[]{request.KeyColumn,request.SourceColumn,request.Column}.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=3)
                throw new InvalidOperationException("Backfills require a stable ID, distinct integer key/source/destination columns and a chunk size of 1–10000.");
            if (request.Engine != DatabaseEngines.SqlServer) return NativeMigrationTemplates.Build(request);
            up=Backfill(request,table,column);down="";
            warnings=["External transaction mode commits each chunk with its target checkpoint. Transaction simulation and automatic Down are unavailable. Interrupted work requires journal reconciliation and a new reviewed run of the identical script to resume.",
                "Supported scope: ordinary tables, a nonnullable unique integer key and matching source/nullable destination types. The fixed initial key ceiling excludes later inserts above that key. Coordinate application writes, keep keys stable and validate completion before contract."];
        }
        var sql=(request.Kind=="Backfill"?"-- +migrate Transaction External\n":"")+"-- +migrate Up\n"+up+"\n\n-- +migrate Down\n"+down+"\n";
        return new($"{request.Version}_{request.Kind.ToLowerInvariant()}.sql",request.Version,sql,1,warnings);
    }

    private static string Backfill(MigrationTemplateRequest r,string table,string column)
    {
        // Match the original SQL Server checkpoint hash, before the optional engine field was introduced.
        var definition=ReleaseService.Hash(JsonSerializer.Serialize(new { r.Kind, r.Version, r.Schema, r.Table, r.Column, r.Type,
            r.KeyColumn, r.SourceColumn, r.BackfillId, r.BatchSize }));
        return $$"""
SET XACT_ABORT ON;
IF @@TRANCOUNT<>0 THROW 51000, 'Backfill requires External transaction mode.', 1;
DECLARE @object int=OBJECT_ID(N'{{table}}',N'U');
IF @object IS NULL OR EXISTS(SELECT 1 FROM sys.tables WHERE object_id=@object AND (temporal_type<>0 OR is_memory_optimized=1))
    THROW 51000, 'Backfill requires an ordinary table.', 1;
IF NOT EXISTS(SELECT 1 FROM sys.columns WHERE object_id=@object AND name=N'{{r.KeyColumn}}' AND is_nullable=0 AND system_type_id IN (48,52,56,127))
    THROW 51000, 'Backfill key must be a nonnullable integer.', 1;
IF NOT EXISTS(SELECT 1 FROM sys.indexes i JOIN sys.index_columns ic ON i.object_id=ic.object_id AND i.index_id=ic.index_id
    JOIN sys.columns c ON c.object_id=ic.object_id AND c.column_id=ic.column_id
    WHERE i.object_id=@object AND i.is_unique=1 AND i.has_filter=0 AND i.is_disabled=0 AND ic.key_ordinal=1 AND c.name=N'{{r.KeyColumn}}'
    AND NOT EXISTS(SELECT 1 FROM sys.index_columns x WHERE x.object_id=i.object_id AND x.index_id=i.index_id AND x.key_ordinal>1))
    THROW 51000, 'Backfill requires a unique unfiltered single-column key index.', 1;
IF NOT EXISTS(SELECT 1 FROM sys.columns s JOIN sys.columns d ON s.object_id=d.object_id
    WHERE s.object_id=@object AND s.name=N'{{r.SourceColumn}}' AND d.name=N'{{r.Column}}'
    AND d.is_nullable=1 AND d.is_computed=0 AND d.is_identity=0 AND d.generated_always_type=0
    AND s.system_type_id=d.system_type_id AND s.user_type_id=d.user_type_id AND s.max_length=d.max_length AND s.precision=d.precision AND s.scale=d.scale
    AND ISNULL(s.collation_name,N'')=ISNULL(d.collation_name,N'') AND d.system_type_id IN(36,40,41,42,43,48,52,56,58,59,60,61,62,104,106,108,122,127,165,167,173,175,231,239))
    THROW 51000, 'Backfill columns must have matching supported types and a writable nullable destination.', 1;
DECLARE @lock int, @id uniqueidentifier='{{r.BackfillId}}', @hash binary(32)=0x{{definition}};
EXEC @lock=sys.sp_getapplock @Resource=N'SQLDeploy:Backfills',@LockMode='Exclusive',@LockOwner='Session',@LockTimeout=30000;
IF @lock<0 THROW 51000, 'Backfill checkpoint lock unavailable.', 1;
BEGIN TRY
    IF OBJECT_ID(N'dbo.__sql_deploy_backfills',N'U') IS NULL
        CREATE TABLE dbo.__sql_deploy_backfills(id uniqueidentifier NOT NULL PRIMARY KEY, definition_hash binary(32) NOT NULL,
            upper_key bigint NULL,last_key bigint NULL,rows_changed bigint NOT NULL DEFAULT 0,status nvarchar(20) NOT NULL,updated_at datetime2 NOT NULL DEFAULT SYSUTCDATETIME());
    IF EXISTS(SELECT 1 FROM dbo.__sql_deploy_backfills WHERE id=@id AND definition_hash<>@hash)
        THROW 51000, 'Backfill ID belongs to another definition. Restore the reviewed script.', 1;
    IF NOT EXISTS(SELECT 1 FROM dbo.__sql_deploy_backfills WHERE id=@id)
    BEGIN
        BEGIN TRANSACTION;
        INSERT dbo.__sql_deploy_backfills(id,definition_hash,upper_key,status)
            SELECT @id,@hash,MAX(CONVERT(bigint,[{{r.KeyColumn}}])),N'Running' FROM {{table}} WITH(HOLDLOCK);
        COMMIT;
    END;
    DECLARE @keys TABLE(id bigint NOT NULL PRIMARY KEY);
    DECLARE @last bigint,@upper bigint,@changed bigint;
    WHILE EXISTS(SELECT 1 FROM dbo.__sql_deploy_backfills WHERE id=@id AND status<>N'Completed')
    BEGIN
        BEGIN TRANSACTION;
        SELECT @last=last_key,@upper=upper_key FROM dbo.__sql_deploy_backfills WITH(UPDLOCK,HOLDLOCK) WHERE id=@id;
        DELETE FROM @keys;
        INSERT @keys(id) SELECT TOP({{r.BatchSize}}) [{{r.KeyColumn}}] FROM {{table}} WITH(UPDLOCK)
            WHERE (@last IS NULL OR [{{r.KeyColumn}}]>@last) AND [{{r.KeyColumn}}]<=@upper ORDER BY [{{r.KeyColumn}}];
        IF NOT EXISTS(SELECT 1 FROM @keys)
            UPDATE dbo.__sql_deploy_backfills SET status=N'Completed',updated_at=SYSUTCDATETIME() WHERE id=@id;
        ELSE
        BEGIN
            UPDATE d SET {{column}}=d.[{{r.SourceColumn}}] FROM {{table}} d JOIN @keys k ON d.[{{r.KeyColumn}}]=k.id WHERE d.{{column}} IS NULL;
            SET @changed=@@ROWCOUNT;
            UPDATE dbo.__sql_deploy_backfills SET last_key=(SELECT MAX(id) FROM @keys),rows_changed=rows_changed+@changed,updated_at=SYSUTCDATETIME() WHERE id=@id;
        END;
        COMMIT;
        RAISERROR(N'Backfill chunk and checkpoint committed.',10,1) WITH NOWAIT;
    END;
    EXEC sys.sp_releaseapplock @Resource=N'SQLDeploy:Backfills',@LockOwner='Session';
END TRY
BEGIN CATCH
    IF @@TRANCOUNT>0 ROLLBACK;
    EXEC sys.sp_releaseapplock @Resource=N'SQLDeploy:Backfills',@LockOwner='Session';
    THROW;
END CATCH;
""";
    }
}
