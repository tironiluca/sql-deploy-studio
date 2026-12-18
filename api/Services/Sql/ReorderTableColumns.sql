-- Requires SQL Server 2017+ and database VIEW DEFINITION permission.
-- Unsupported features need a dedicated migration; nothing is silently omitted.
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_PADDING ON;
SET ANSI_WARNINGS ON;
SET ARITHABORT ON;
SET CONCAT_NULL_YIELDS_NULL ON;
SET NUMERIC_ROUNDABORT OFF;
DECLARE @qualified nvarchar(517) = QUOTENAME(@schema) + N'.' + QUOTENAME(@table);
DECLARE @id int = OBJECT_ID(@qualified, N'U');
IF @id IS NULL THROW 50000, N'Table not found on this database. Compare again.', 1;
IF ISNULL(HAS_PERMS_BY_NAME(DB_NAME(), N'DATABASE', N'VIEW DEFINITION'), 0) <> 1
    THROW 50000, N'Database VIEW DEFINITION is required to inspect all dependencies.', 1;
DECLARE @temporary sysname = N'__SqlDeploy_Reorder_' + REPLACE(CONVERT(nvarchar(36), NEWID()), N'-', N'');
DECLARE @replacement nvarchar(517) = QUOTENAME(@schema) + N'.' + QUOTENAME(@temporary);
DECLARE @sql nvarchar(max), @rows bigint, @copied bigint, @identityOn bit = 0;
BEGIN TRY
    BEGIN TRANSACTION;
    SET @sql = N'SELECT @count = COUNT_BIG(*) FROM ' + @qualified + N' WITH (TABLOCKX, HOLDLOCK);';
    EXEC sys.sp_executesql @sql, N'@count bigint OUTPUT', @count = @rows OUTPUT;

    IF OBJECT_ID(@qualified, N'U') <> @id
        OR EXISTS (SELECT name FROM @desired EXCEPT SELECT name FROM sys.columns WHERE object_id = @id)
        OR EXISTS (SELECT name FROM sys.columns WHERE object_id = @id EXCEPT SELECT name FROM @desired EXCEPT SELECT name FROM @removed)
        OR EXISTS (SELECT name, isComputed FROM @removed EXCEPT SELECT name, is_computed FROM sys.columns WHERE object_id = @id)
        THROW 50000, N'Column sets changed or differ. Compare again before rebuilding.', 1;
    IF @blockColumnDataLoss = 1 AND @rows > 0 AND EXISTS (SELECT 1 FROM @removed WHERE isComputed = 0)
        THROW 50000, N'Rows were detected in a table with columns to drop. The rebuild is terminating because data loss might occur.', 1;
    IF NOT EXISTS (SELECT 1 FROM @removed)
        AND NOT EXISTS (SELECT 1 FROM (SELECT name, ROW_NUMBER() OVER (ORDER BY column_id) ordinal FROM sys.columns WHERE object_id = @id) c
        JOIN @desired d ON d.name = c.name WHERE d.ordinal <> c.ordinal)
    BEGIN
        COMMIT TRANSACTION;
        PRINT N'Column order already matches; no rebuild needed.';
        RETURN;
    END;

    IF EXISTS (SELECT 1 FROM sys.tables WHERE object_id = @id AND
        (temporal_type <> 0 OR is_memory_optimized = 1 OR is_filetable = 1 OR is_tracked_by_cdc = 1
        OR is_replicated = 1 OR is_merge_published = 1 OR is_sync_tran_subscribed = 1 OR is_schema_published = 1
        OR is_remote_data_archive_enabled = 1 OR is_node = 1 OR is_edge = 1 OR large_value_types_out_of_row = 1
        OR lock_on_bulk_load = 1 OR uses_ansi_nulls = 0 OR lock_escalation_desc <> N'TABLE' OR text_in_row_limit <> 0))
        OR EXISTS (SELECT 1 FROM sys.change_tracking_tables WHERE object_id = @id)
        OR EXISTS (SELECT 1 FROM sys.external_tables WHERE object_id = @id)
        THROW 50000, N'This table uses unsupported table features. Use a dedicated migration.', 1;
    -- Ledger was introduced after SQL Server 2017; inspect its flag only when available.
    IF COL_LENGTH(N'sys.tables', N'ledger_type') IS NOT NULL
    BEGIN
        DECLARE @ledger int;
        EXEC sys.sp_executesql N'SELECT @value = ledger_type FROM sys.tables WHERE object_id = @object;',
            N'@object int, @value int OUTPUT', @object = @id, @value = @ledger OUTPUT;
        IF @ledger <> 0 THROW 50000, N'Ledger tables require a dedicated migration.', 1;
    END;
    IF EXISTS (SELECT 1 FROM sys.columns c JOIN sys.types t ON t.user_type_id = c.user_type_id WHERE c.object_id = @id AND
        (c.is_sparse = 1 OR c.is_column_set = 1 OR c.is_filestream = 1 OR c.generated_always_type <> 0 OR c.is_hidden = 1
        OR c.encryption_type IS NOT NULL OR c.xml_collection_id <> 0 OR t.system_type_id = 189 OR t.is_assembly_type = 1
        OR (t.is_user_defined = 0 AND t.name NOT IN (N'bigint', N'binary', N'bit', N'char', N'date', N'datetime', N'datetime2', N'datetimeoffset',
            N'decimal', N'float', N'image', N'int', N'money', N'nchar', N'ntext', N'numeric', N'nvarchar', N'real', N'smalldatetime',
            N'smallint', N'smallmoney', N'sql_variant', N'sysname', N'text', N'time', N'tinyint', N'uniqueidentifier', N'varbinary', N'varchar', N'xml'))
        OR c.rule_object_id <> 0 OR (c.default_object_id <> 0 AND NOT EXISTS (SELECT 1 FROM sys.default_constraints dc WHERE dc.object_id = c.default_object_id))
        OR (c.is_ansi_padded = 0 AND t.system_type_id IN (165, 167, 173, 175))))
        OR EXISTS (SELECT 1 FROM sys.masked_columns WHERE object_id = @id AND is_masked = 1)
        THROW 50000, N'Unsupported column metadata (including rowversion). Use a dedicated migration.', 1;
    -- Alias-type columns inherit their type's collation. A database collation change can leave existing columns with an older collation.
    IF EXISTS (SELECT 1 FROM sys.columns c JOIN sys.types t ON t.user_type_id = c.user_type_id
        WHERE c.object_id = @id AND c.is_computed = 0 AND t.is_user_defined = 1 AND c.collation_name <> t.collation_name)
        THROW 50000, N'Alias-type columns with a different collation from their type require a dedicated migration.', 1;
    -- Triggers, extended properties and permissions on the table and its columns are captured below and put back after the rebuild.
    IF EXISTS (SELECT 1 FROM sys.extended_properties WHERE class = 7 AND major_id = @id)
        OR EXISTS (SELECT 1 FROM sys.objects WHERE (object_id = @id OR parent_object_id = @id) AND principal_id IS NOT NULL)
        OR EXISTS (SELECT 1 FROM sys.security_predicates WHERE target_object_id = @id)
        OR EXISTS (SELECT 1 FROM sys.sql_expression_dependencies WHERE referenced_id = @id AND is_schema_bound_reference = 1 AND referencing_id <> @id
            AND referencing_id NOT IN (SELECT object_id FROM sys.check_constraints WHERE parent_object_id = @id))
        OR EXISTS (SELECT 1 FROM sys.fulltext_indexes WHERE object_id = @id)
        THROW 50000, N'Index extended properties, owner overrides, security policies, full text or schema-bound dependencies require a dedicated migration.', 1;
    IF EXISTS (SELECT 1 FROM sys.triggers t LEFT JOIN sys.sql_modules m ON m.object_id = t.object_id WHERE t.parent_id = @id AND (t.type <> N'TR' OR m.definition IS NULL))
        OR EXISTS (SELECT 1 FROM sys.trigger_events te JOIN sys.triggers t ON t.object_id = te.object_id WHERE t.parent_id = @id AND (te.is_first = 1 OR te.is_last = 1))
        THROW 50000, N'Encrypted or CLR triggers, and triggers with a set firing order, require a dedicated migration.', 1;
    IF EXISTS (SELECT 1 FROM sys.database_permissions WHERE class = 1 AND major_id = @id AND grantor_principal_id <> 1)
        THROW 50000, N'Permissions granted by a principal other than dbo require a dedicated migration.', 1;
    IF EXISTS (SELECT 1 FROM sys.partitions WHERE object_id = @id AND (partition_number <> 1 OR data_compression <> 0))
        OR EXISTS (SELECT 1 FROM sys.indexes i LEFT JOIN sys.data_spaces ds ON ds.data_space_id = i.data_space_id
            WHERE i.object_id = @id AND (i.type NOT IN (0, 1, 2) OR i.is_hypothetical = 1 OR ds.type <> N'FG'
                OR (i.type = 1 AND i.is_disabled = 1)))
        OR EXISTS (SELECT 1 FROM sys.stats WHERE object_id = @id AND user_created = 1)
        THROW 50000, N'Partitioning, compression, special indexes or user-created statistics require a dedicated migration.', 1;
    IF EXISTS (SELECT 1 FROM sys.indexes i JOIN sys.key_constraints kc ON kc.parent_object_id = i.object_id AND kc.unique_index_id = i.index_id
        WHERE i.object_id = @id AND i.name <> kc.name)
        OR (EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = @id AND type IN (1, 2) AND fill_factor = 0)
            AND EXISTS (SELECT 1 FROM sys.configurations WHERE name = N'fill factor (%)' AND CONVERT(int, value_in_use) <> 0))
        THROW 50000, N'Index naming or server fill factor settings require a dedicated migration.', 1;
    DECLARE @advancedIndex bit = 0;
    IF COL_LENGTH(N'sys.indexes', N'optimize_for_sequential_key') IS NOT NULL
    BEGIN
        EXEC sys.sp_executesql N'SELECT @value = CASE WHEN EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = @object AND optimize_for_sequential_key = 1) THEN 1 ELSE 0 END;',
            N'@object int, @value bit OUTPUT', @object = @id, @value = @advancedIndex OUTPUT;
        IF @advancedIndex = 1 THROW 50000, N'Sequential key index options require a dedicated migration.', 1;
    END;
    IF COL_LENGTH(N'sys.indexes', N'suppress_dup_key_messages') IS NOT NULL
    BEGIN
        EXEC sys.sp_executesql N'SELECT @value = CASE WHEN EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = @object AND suppress_dup_key_messages = 1) THEN 1 ELSE 0 END;',
            N'@object int, @value bit OUTPUT', @object = @id, @value = @advancedIndex OUTPUT;
        IF @advancedIndex = 1 THROW 50000, N'Duplicate key index options require a dedicated migration.', 1;
    END;
    IF EXISTS (SELECT 1 FROM sys.indexes i JOIN sys.extended_properties ep ON ep.class = 7 AND ep.major_id = i.object_id AND ep.minor_id = i.index_id WHERE i.object_id = @id)
        OR EXISTS (SELECT 1 FROM sys.objects o JOIN sys.extended_properties ep ON ep.class = 1 AND ep.major_id = o.object_id
            WHERE o.parent_object_id = @id OR o.object_id IN (SELECT object_id FROM sys.foreign_keys WHERE referenced_object_id = @id))
        OR EXISTS (SELECT 1 FROM sys.objects o JOIN sys.database_permissions p ON p.class = 1 AND p.major_id = o.object_id
            WHERE o.parent_object_id = @id OR o.object_id IN (SELECT object_id FROM sys.foreign_keys WHERE referenced_object_id = @id))
        THROW 50000, N'Dependency metadata requires a dedicated migration.', 1;

    -- Validate the indexes named in the comparison before omitting any of them.
    IF EXISTS (SELECT 1 FROM @removedIndexes r WHERE NOT EXISTS (
        SELECT 1 FROM sys.indexes i WHERE i.object_id = @id AND i.name = r.name
            AND i.type IN (1, 2) AND i.is_primary_key = 0 AND i.is_unique_constraint = 0
            AND ((r.filterDefinition IS NOT NULL AND i.filter_definition COLLATE Latin1_General_100_BIN2 = r.filterDefinition COLLATE Latin1_General_100_BIN2)
                OR EXISTS (SELECT 1 FROM sys.index_columns ix
                    JOIN sys.columns c ON c.object_id = ix.object_id AND c.column_id = ix.column_id
                    JOIN @removed dropped ON dropped.name = c.name
                    WHERE ix.object_id = i.object_id AND ix.index_id = i.index_id))))
        THROW 50000, N'An index marked for removal is missing or no longer uses a column being removed. Compare again.', 1;
    IF EXISTS (SELECT 1 FROM sys.columns c JOIN @removed r ON r.name = c.name WHERE c.object_id = @id AND
        (EXISTS (SELECT 1 FROM sys.extended_properties ep WHERE ep.class = 1 AND ep.major_id = @id AND ep.minor_id = c.column_id)
        OR EXISTS (SELECT 1 FROM sys.database_permissions p WHERE p.class = 1 AND p.major_id = @id AND p.minor_id = c.column_id)))
        THROW 50000, N'A column to remove has extended properties or explicit permissions. Use a dedicated migration.', 1;

    DECLARE @columns nvarchar(max), @copyColumns nvarchar(max), @filegroup sysname, @lobFilegroup sysname;
    SELECT @filegroup = ds.name FROM sys.indexes i JOIN sys.data_spaces ds ON ds.data_space_id = i.data_space_id
        WHERE i.object_id = @id AND i.index_id IN (0, 1);
    SELECT @lobFilegroup = ds.name FROM sys.tables t JOIN sys.data_spaces ds ON ds.data_space_id = t.lob_data_space_id
        WHERE t.object_id = @id AND EXISTS (SELECT 1 FROM sys.columns c JOIN @desired d ON d.name = c.name
            WHERE c.object_id = @id AND (c.max_length = -1 OR c.system_type_id IN (34, 35, 99, 241)));
    SELECT @columns = STRING_AGG(CONVERT(nvarchar(max), QUOTENAME(c.name) + CASE WHEN cc.object_id IS NOT NULL
        THEN N' AS ' + cc.definition + CASE WHEN cc.is_persisted = 1 THEN N' PERSISTED' + CASE WHEN c.is_nullable = 0 THEN N' NOT NULL' ELSE N'' END ELSE N'' END
        ELSE N' ' + CASE WHEN ty.is_user_defined = 1 THEN QUOTENAME(SCHEMA_NAME(ty.schema_id)) + N'.' ELSE N'' END + QUOTENAME(ty.name)
        + CASE WHEN ty.is_user_defined = 1 THEN N''
            WHEN ty.name IN (N'varchar', N'char', N'varbinary', N'binary') THEN N'(' + CASE WHEN c.max_length = -1 THEN N'MAX' ELSE CONVERT(nvarchar(10), c.max_length) END + N')'
            WHEN ty.name IN (N'nvarchar', N'nchar') THEN N'(' + CASE WHEN c.max_length = -1 THEN N'MAX' ELSE CONVERT(nvarchar(10), c.max_length / 2) END + N')'
            WHEN ty.name IN (N'decimal', N'numeric') THEN N'(' + CONVERT(nvarchar(10), c.precision) + N',' + CONVERT(nvarchar(10), c.scale) + N')'
            WHEN ty.name IN (N'datetime2', N'datetimeoffset', N'time') THEN N'(' + CONVERT(nvarchar(10), c.scale) + N')' ELSE N'' END
        + CASE WHEN ty.is_user_defined = 0 AND c.collation_name IS NOT NULL THEN N' COLLATE ' + c.collation_name ELSE N'' END
        + CASE WHEN ic.object_id IS NOT NULL THEN N' IDENTITY(' + CONVERT(nvarchar(100), ic.seed_value) + N',' + CONVERT(nvarchar(100), ic.increment_value) + N')'
            + CASE WHEN ic.is_not_for_replication = 1 THEN N' NOT FOR REPLICATION' ELSE N'' END ELSE N'' END
        + CASE WHEN c.is_rowguidcol = 1 THEN N' ROWGUIDCOL' ELSE N'' END
        + CASE WHEN c.is_nullable = 1 THEN N' NULL' ELSE N' NOT NULL' END END), N',' + NCHAR(10)) WITHIN GROUP (ORDER BY d.ordinal)
    FROM @desired d JOIN sys.columns c ON c.object_id = @id AND c.name = d.name
    JOIN sys.types ty ON ty.user_type_id = c.user_type_id
    LEFT JOIN sys.computed_columns cc ON cc.object_id = c.object_id AND cc.column_id = c.column_id
    LEFT JOIN sys.identity_columns ic ON ic.object_id = c.object_id AND ic.column_id = c.column_id;
    SELECT @copyColumns = STRING_AGG(CONVERT(nvarchar(max), QUOTENAME(c.name)), N', ') WITHIN GROUP (ORDER BY d.ordinal)
        FROM @desired d JOIN sys.columns c ON c.object_id = @id AND c.name = d.name WHERE c.is_computed = 0;
    IF @copyColumns IS NULL THROW 50000, N'The table has no writable columns.', 1;

    -- Capture metadata from the database being changed, never from the reference side.
    DECLARE @after TABLE (stage int NOT NULL, sql nvarchar(max) NOT NULL);
    INSERT @after SELECT 1, N'ALTER TABLE ' + @qualified + N' ADD CONSTRAINT ' + QUOTENAME(dc.name) + N' DEFAULT ' + dc.definition + N' FOR ' + QUOTENAME(c.name) + N';'
        FROM sys.default_constraints dc JOIN sys.columns c ON c.object_id = dc.parent_object_id AND c.column_id = dc.parent_column_id
        JOIN @desired d ON d.name = c.name WHERE dc.parent_object_id = @id;
    INSERT @after SELECT 3, N'ALTER TABLE ' + @qualified + CASE WHEN is_not_trusted = 1 THEN N' WITH NOCHECK' ELSE N' WITH CHECK' END
        + N' ADD CONSTRAINT ' + QUOTENAME(name) + N' CHECK ' + CASE WHEN is_not_for_replication = 1 THEN N'NOT FOR REPLICATION ' ELSE N'' END + definition + N';'
        + CASE WHEN is_disabled = 1 THEN N'ALTER TABLE ' + @qualified + N' NOCHECK CONSTRAINT ' + QUOTENAME(name) + N';' ELSE N'' END
        FROM sys.check_constraints WHERE parent_object_id = @id;
    INSERT @after
    SELECT 2, CASE WHEN kc.object_id IS NOT NULL THEN N'ALTER TABLE ' + @qualified + N' ADD CONSTRAINT ' + QUOTENAME(kc.name)
        + CASE WHEN kc.type = N'PK' THEN N' PRIMARY KEY ' ELSE N' UNIQUE ' END + i.type_desc + N' (' + keys.names + N')'
        ELSE N'CREATE ' + CASE WHEN i.is_unique = 1 THEN N'UNIQUE ' ELSE N'' END + i.type_desc + N' INDEX ' + QUOTENAME(i.name)
        + N' ON ' + @qualified + N' (' + keys.names + N')' + CASE WHEN included.names IS NOT NULL THEN N' INCLUDE (' + included.names + N')' ELSE N'' END
        + CASE WHEN i.has_filter = 1 THEN N' WHERE ' + i.filter_definition ELSE N'' END END
        + N' WITH (PAD_INDEX = ' + CASE WHEN i.is_padded = 1 THEN N'ON' ELSE N'OFF' END
        + CASE WHEN i.fill_factor <> 0 THEN N', FILLFACTOR = ' + CONVERT(nvarchar(3), i.fill_factor) ELSE N'' END
        + N', IGNORE_DUP_KEY = ' + CASE WHEN i.ignore_dup_key = 1 THEN N'ON' ELSE N'OFF' END
        + N', STATISTICS_NORECOMPUTE = ' + CASE WHEN st.no_recompute = 1 THEN N'ON' ELSE N'OFF' END
        + N', ALLOW_ROW_LOCKS = ' + CASE WHEN i.allow_row_locks = 1 THEN N'ON' ELSE N'OFF' END
        + N', ALLOW_PAGE_LOCKS = ' + CASE WHEN i.allow_page_locks = 1 THEN N'ON' ELSE N'OFF' END + N') ON ' + QUOTENAME(ds.name) + N';'
        + CASE WHEN i.is_disabled = 1 THEN N'ALTER INDEX ' + QUOTENAME(i.name) + N' ON ' + @qualified + N' DISABLE;' ELSE N'' END
    FROM sys.indexes i JOIN sys.data_spaces ds ON ds.data_space_id = i.data_space_id
    JOIN sys.stats st ON st.object_id = i.object_id AND st.stats_id = i.index_id
    LEFT JOIN sys.key_constraints kc ON kc.parent_object_id = i.object_id AND kc.unique_index_id = i.index_id
    CROSS APPLY (SELECT STRING_AGG(CONVERT(nvarchar(max), QUOTENAME(c.name) + CASE WHEN ix.is_descending_key = 1 THEN N' DESC' ELSE N' ASC' END), N', ')
        WITHIN GROUP (ORDER BY ix.key_ordinal) names FROM sys.index_columns ix JOIN sys.columns c ON c.object_id = ix.object_id AND c.column_id = ix.column_id
        WHERE ix.object_id = i.object_id AND ix.index_id = i.index_id AND ix.key_ordinal > 0) keys
    OUTER APPLY (SELECT STRING_AGG(CONVERT(nvarchar(max), QUOTENAME(c.name)), N', ') WITHIN GROUP (ORDER BY ix.index_column_id) names
        FROM sys.index_columns ix JOIN sys.columns c ON c.object_id = ix.object_id AND c.column_id = ix.column_id
        WHERE ix.object_id = i.object_id AND ix.index_id = i.index_id AND ix.is_included_column = 1) included
    WHERE i.object_id = @id AND i.type IN (1, 2) AND NOT EXISTS (SELECT 1 FROM @removedIndexes r WHERE r.name = i.name);

    DECLARE @triggers TABLE (seq int IDENTITY(1, 1) PRIMARY KEY, schemaName sysname NOT NULL, name sysname NOT NULL, definition nvarchar(max) NOT NULL,
        ansiNulls bit NOT NULL, quotedIdentifier bit NOT NULL, isDisabled bit NOT NULL);
    INSERT @triggers (schemaName, name, definition, ansiNulls, quotedIdentifier, isDisabled)
        SELECT SCHEMA_NAME(o.schema_id), t.name, m.definition, m.uses_ansi_nulls, m.uses_quoted_identifier, t.is_disabled
        FROM sys.triggers t JOIN sys.objects o ON o.object_id = t.object_id JOIN sys.sql_modules m ON m.object_id = t.object_id
        WHERE t.parent_id = @id AND t.parent_class = 1 ORDER BY SCHEMA_NAME(o.schema_id), t.name;
    DECLARE @properties TABLE (seq int IDENTITY(1, 1) PRIMARY KEY, columnName sysname NULL, name sysname NOT NULL, value sql_variant NULL);
    INSERT @properties (columnName, name, value)
        SELECT c.name, ep.name, ep.value FROM sys.extended_properties ep
        LEFT JOIN sys.columns c ON c.object_id = ep.major_id AND c.column_id = ep.minor_id AND ep.minor_id > 0
        WHERE ep.class = 1 AND ep.major_id = @id ORDER BY ep.minor_id, ep.name;
    DECLARE @permissions TABLE (seq int IDENTITY(1, 1) PRIMARY KEY, columnName sysname NULL, permission nvarchar(128) NOT NULL, state char(1) NOT NULL, grantee sysname NOT NULL);
    INSERT @permissions (columnName, permission, state, grantee)
        SELECT c.name, p.permission_name, p.state, dp.name FROM sys.database_permissions p
        JOIN sys.database_principals dp ON dp.principal_id = p.grantee_principal_id
        LEFT JOIN sys.columns c ON c.object_id = p.major_id AND c.column_id = p.minor_id AND p.minor_id > 0
        WHERE p.class = 1 AND p.major_id = @id ORDER BY p.minor_id, dp.name, p.permission_name;

    DECLARE @foreignKeys TABLE (dropSql nvarchar(max), createSql nvarchar(max));
    INSERT @foreignKeys
    SELECT N'ALTER TABLE ' + parent.name + N' DROP CONSTRAINT ' + QUOTENAME(fk.name) + N';',
        N'ALTER TABLE ' + parent.name + CASE WHEN fk.is_not_trusted = 1 THEN N' WITH NOCHECK' ELSE N' WITH CHECK' END
        + N' ADD CONSTRAINT ' + QUOTENAME(fk.name) + N' FOREIGN KEY (' + cols.parentColumns + N') REFERENCES '
        + QUOTENAME(OBJECT_SCHEMA_NAME(fk.referenced_object_id)) + N'.' + QUOTENAME(OBJECT_NAME(fk.referenced_object_id)) + N' (' + cols.referencedColumns + N')'
        + N' ON DELETE ' + REPLACE(fk.delete_referential_action_desc, N'_', N' ') + N' ON UPDATE ' + REPLACE(fk.update_referential_action_desc, N'_', N' ')
        + CASE WHEN fk.is_not_for_replication = 1 THEN N' NOT FOR REPLICATION' ELSE N'' END + N';'
        + CASE WHEN fk.is_disabled = 1 THEN N'ALTER TABLE ' + parent.name + N' NOCHECK CONSTRAINT ' + QUOTENAME(fk.name) + N';' ELSE N'' END
    FROM sys.foreign_keys fk
    CROSS APPLY (SELECT QUOTENAME(OBJECT_SCHEMA_NAME(fk.parent_object_id)) + N'.' + QUOTENAME(OBJECT_NAME(fk.parent_object_id)) name) parent
    CROSS APPLY (SELECT STRING_AGG(CONVERT(nvarchar(max), QUOTENAME(pc.name)), N', ') WITHIN GROUP (ORDER BY fkc.constraint_column_id) parentColumns,
        STRING_AGG(CONVERT(nvarchar(max), QUOTENAME(rc.name)), N', ') WITHIN GROUP (ORDER BY fkc.constraint_column_id) referencedColumns
        FROM sys.foreign_key_columns fkc JOIN sys.columns pc ON pc.object_id = fkc.parent_object_id AND pc.column_id = fkc.parent_column_id
        JOIN sys.columns rc ON rc.object_id = fkc.referenced_object_id AND rc.column_id = fkc.referenced_column_id WHERE fkc.constraint_object_id = fk.object_id) cols
    WHERE fk.parent_object_id = @id OR fk.referenced_object_id = @id;
    INSERT @after SELECT 4, createSql FROM @foreignKeys;

    DECLARE @lastIdentity nvarchar(100), @hasIdentity bit = 0;
    SELECT @lastIdentity = CONVERT(nvarchar(100), ic.last_value), @hasIdentity = 1
        FROM sys.identity_columns ic JOIN @desired d ON d.name = ic.name WHERE ic.object_id = @id;
    SET @sql = N'CREATE TABLE ' + @replacement + N' (' + @columns + N') ON ' + QUOTENAME(@filegroup)
        + CASE WHEN @lobFilegroup IS NOT NULL THEN N' TEXTIMAGE_ON ' + QUOTENAME(@lobFilegroup) ELSE N'' END + N';';
    EXEC sys.sp_executesql @sql;
    SET @identityOn = @hasIdentity;
    -- IDENTITY_INSERT must be set in the same dynamic execution scope as INSERT.
    SET @sql = CASE WHEN @identityOn = 1 THEN N'SET IDENTITY_INSERT ' + @replacement + N' ON;' ELSE N'' END
        + N'INSERT ' + @replacement + N' (' + @copyColumns + N') SELECT ' + @copyColumns + N' FROM ' + @qualified + N';'
        + N'SELECT @count = COUNT_BIG(*) FROM ' + @replacement + N';'
        + CASE WHEN @identityOn = 1 THEN N'SET IDENTITY_INSERT ' + @replacement + N' OFF;' ELSE N'' END;
    EXEC sys.sp_executesql @sql, N'@count bigint OUTPUT', @count = @copied OUTPUT;
    SET @identityOn = 0;
    IF @rows <> @copied THROW 50000, N'Row count verification failed; rebuild cancelled.', 1;
    -- An empty but previously used identity table has special reseed behavior.
    -- Refuse it rather than changing the next generated identity value.
    IF @rows = 0 AND @lastIdentity IS NOT NULL
        THROW 50000, N'An empty previously used identity table requires a dedicated reseed migration.', 1;
    IF @lastIdentity IS NOT NULL
    BEGIN
        SET @sql = N'DBCC CHECKIDENT (' + QUOTENAME(@replacement, N'''') + N', RESEED, ' + @lastIdentity + N') WITH NO_INFOMSGS;';
        EXEC sys.sp_executesql @sql;
    END;
    SELECT @sql = STRING_AGG(CONVERT(nvarchar(max), dropSql), NCHAR(10)) FROM @foreignKeys;
    IF @sql IS NOT NULL EXEC sys.sp_executesql @sql;
    SET @sql = N'DROP TABLE ' + @qualified + N';'; EXEC sys.sp_executesql @sql;
    EXEC sys.sp_rename @objname = @replacement, @newname = @table, @objtype = N'OBJECT';
    -- Clustered indexes must be created before other indexes and foreign keys.
    SELECT @sql = STRING_AGG(CONVERT(nvarchar(max), sql), NCHAR(10)) WITHIN GROUP (ORDER BY stage, CASE WHEN sql LIKE N'% CLUSTERED %' THEN 0 ELSE 1 END) FROM @after;
    IF @sql IS NOT NULL EXEC sys.sp_executesql @sql;

    -- Dropping the old table took its triggers, extended properties and permissions with it; put them back on the rebuilt one.
    DECLARE @seq int = 0, @item sysname, @itemSchema sysname, @itemColumn sysname, @definition nvarchar(max), @ansiNulls bit, @quotedIdentifier bit, @isDisabled bit,
        @propertyValue sql_variant, @permission nvarchar(128), @state char(1);
    WHILE 1 = 1
    BEGIN
        SELECT TOP (1) @seq = seq, @itemSchema = schemaName, @item = name, @definition = definition, @ansiNulls = ansiNulls, @quotedIdentifier = quotedIdentifier, @isDisabled = isDisabled
            FROM @triggers WHERE seq > @seq ORDER BY seq;
        IF @@ROWCOUNT = 0 BREAK;
        -- CREATE TRIGGER has to open its batch, so the SET options are applied by an enclosing batch that the definition inherits.
        SET @sql = N'SET ANSI_NULLS ' + CASE WHEN @ansiNulls = 1 THEN N'ON' ELSE N'OFF' END
            + N'; SET QUOTED_IDENTIFIER ' + CASE WHEN @quotedIdentifier = 1 THEN N'ON' ELSE N'OFF' END + N'; EXEC sys.sp_executesql @definition;';
        EXEC sys.sp_executesql @sql, N'@definition nvarchar(max)', @definition = @definition;
        IF @isDisabled = 1
        BEGIN
            SET @sql = N'DISABLE TRIGGER ' + QUOTENAME(@itemSchema) + N'.' + QUOTENAME(@item) + N' ON ' + @qualified + N';';
            EXEC sys.sp_executesql @sql;
        END;
    END;
    SET @seq = 0;
    WHILE 1 = 1
    BEGIN
        SELECT TOP (1) @seq = seq, @item = name, @propertyValue = value, @itemColumn = columnName FROM @properties WHERE seq > @seq ORDER BY seq;
        IF @@ROWCOUNT = 0 BREAK;
        IF @itemColumn IS NULL
            EXEC sys.sp_addextendedproperty @name = @item, @value = @propertyValue,
                @level0type = N'SCHEMA', @level0name = @schema, @level1type = N'TABLE', @level1name = @table;
        ELSE
            EXEC sys.sp_addextendedproperty @name = @item, @value = @propertyValue,
                @level0type = N'SCHEMA', @level0name = @schema, @level1type = N'TABLE', @level1name = @table, @level2type = N'COLUMN', @level2name = @itemColumn;
    END;
    SET @seq = 0;
    WHILE 1 = 1
    BEGIN
        SELECT TOP (1) @seq = seq, @permission = permission, @state = state, @item = grantee, @itemColumn = columnName FROM @permissions WHERE seq > @seq ORDER BY seq;
        IF @@ROWCOUNT = 0 BREAK;
        SET @sql = CASE WHEN @state = 'D' THEN N'DENY ' ELSE N'GRANT ' END + @permission + N' ON OBJECT::' + @qualified
            + CASE WHEN @itemColumn IS NOT NULL THEN N' (' + QUOTENAME(@itemColumn) + N')' ELSE N'' END
            + N' TO ' + QUOTENAME(@item) + CASE WHEN @state = 'W' THEN N' WITH GRANT OPTION' ELSE N'' END + N';';
        EXEC sys.sp_executesql @sql;
    END;
    COMMIT TRANSACTION;
END TRY
BEGIN CATCH
    IF @identityOn = 1 AND OBJECT_ID(@replacement, N'U') IS NOT NULL
    BEGIN TRY
        SET @sql = N'SET IDENTITY_INSERT ' + @replacement + N' OFF;'; EXEC sys.sp_executesql @sql;
    END TRY
    BEGIN CATCH
        PRINT N'IDENTITY_INSERT cleanup failed; transaction will be rolled back.';
    END CATCH;
    IF XACT_STATE() <> 0 ROLLBACK TRANSACTION;
    THROW;
END CATCH;
