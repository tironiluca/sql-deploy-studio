using Microsoft.Data.SqlClient;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

// Opt in with SQLDEPLOY_TEST_SQL_CONNECTION. Creates and removes only its own
// uniquely named database, regardless of the configured connection's catalog.
public sealed class SchemaCompareSqlIntegrationTests
{
    [Fact]
    public async Task WideningQueueIdentityPreservesItsCounterAndAddsTheReplyForeignKey()
    {
        var configured = Environment.GetEnvironmentVariable("SQLDEPLOY_TEST_SQL_CONNECTION");
        if (string.IsNullOrEmpty(configured)) return;
        var builder = new SqlConnectionStringBuilder(configured) { InitialCatalog = "master", Pooling = false };
        var database = "SqlDeploy_IdentityChanges_" + Guid.NewGuid().ToString("N");
        await using var master = new SqlConnection(builder.ConnectionString); await master.OpenAsync();
        await Execute(master, $"CREATE DATABASE [{database}];");
        try
        {
            builder.InitialCatalog = database;
            await using var connection = new SqlConnection(builder.ConnectionString); await connection.OpenAsync();
            await Execute(connection, """
                CREATE TABLE dbo.L2_TRIGGER_QUEUE (
                    TRG_ID int IDENTITY(1,1) NOT NULL CONSTRAINT PK_L2_TRIGGER_QUEUE PRIMARY KEY CLUSTERED,
                    TRG_PAYLOAD nvarchar(max) NULL
                );
                CREATE TABLE dbo.L2_TRIGGER_QUEUE_REPLY (
                    TRR_ID bigint IDENTITY(1,1) NOT NULL PRIMARY KEY,
                    TRR_TRG_ID bigint NOT NULL
                );
                CREATE INDEX IX_TRR_TRG_ID ON dbo.L2_TRIGGER_QUEUE_REPLY (TRR_TRG_ID);
                INSERT dbo.L2_TRIGGER_QUEUE (TRG_PAYLOAD) VALUES (N'keep me');
                INSERT dbo.L2_TRIGGER_QUEUE_REPLY (TRR_TRG_ID) VALUES (1);
                DBCC CHECKIDENT ('dbo.L2_TRIGGER_QUEUE', RESEED, 50) WITH NO_INFOMSGS;
                """);
            var before = await SchemaCompareService.CaptureSchemaAsync(builder.ConnectionString, ["Table"]);
            var queue = before["Table|dbo|L2_TRIGGER_QUEUE"];
            var reply = before["Table|dbo|L2_TRIGGER_QUEUE_REPLY"];
            var desired = new Dictionary<string, SchemaSnapshotObject>(before)
            {
                [queue.Key] = queue with { Columns = queue.Columns!.Select(column => column.Name == "TRG_ID"
                    ? column with { Definition = "[TRG_ID] bigint IDENTITY(1,1) NOT NULL" } : column).ToArray() },
                [reply.Key] = reply with { ForeignKeys = ["CONSTRAINT [FK_TRR_TRG_ID] FOREIGN KEY ([TRR_TRG_ID]) REFERENCES [dbo].[L2_TRIGGER_QUEUE] ([TRG_ID]) ON DELETE CASCADE ON UPDATE NO ACTION"] }
            };
            var script = SchemaCompareService.BuildUpdateScript(desired, before, [queue.Key, reply.Key], false, null);
            Assert.DoesNotContain("Review column changes before applying this foreign key", script);
            Assert.DoesNotContain("ALTER COLUMN [TRG_ID] bigint IDENTITY", script);

            // An index added after comparison must not leave the primary key dropped if ALTER fails.
            await Execute(connection, "CREATE INDEX IX_Queue_SinceCompare ON dbo.L2_TRIGGER_QUEUE (TRG_ID);");
            await Assert.ThrowsAsync<SqlException>(() => ExecuteBatches(connection, script));
            var afterFailure = await SchemaCompareService.CaptureSchemaAsync(builder.ConnectionString, ["Table"]);
            Assert.Equal(queue.Keys!, afterFailure[queue.Key].Keys!);
            Assert.Equal(queue.Columns!, afterFailure[queue.Key].Columns!);
            Assert.Equal("0", await Scalar(connection, "SELECT @@TRANCOUNT;"));
            await Execute(connection, "DROP INDEX IX_Queue_SinceCompare ON dbo.L2_TRIGGER_QUEUE;");

            await ExecuteBatches(connection, script);
            var after = await SchemaCompareService.CaptureSchemaAsync(builder.ConnectionString, ["Table"]);
            Assert.All(SchemaCompareService.Compare(desired, after, null), item => Assert.Equal("Identical", item.Status));
            Assert.Equal("1", await Scalar(connection, "SELECT COUNT(*) FROM dbo.L2_TRIGGER_QUEUE WHERE TRG_ID = 1 AND TRG_PAYLOAD = N'keep me';"));
            Assert.Equal("1", await Scalar(connection, "SELECT COUNT(*) FROM dbo.L2_TRIGGER_QUEUE_REPLY WHERE TRR_TRG_ID = 1;"));
            await Execute(connection, "INSERT dbo.L2_TRIGGER_QUEUE (TRG_PAYLOAD) VALUES (N'next');");
            Assert.Equal("51", await Scalar(connection, "SELECT TRG_ID FROM dbo.L2_TRIGGER_QUEUE WHERE TRG_PAYLOAD = N'next';"));
            await Execute(connection, "DELETE dbo.L2_TRIGGER_QUEUE WHERE TRG_ID = 1;");
            Assert.Equal("0", await Scalar(connection, "SELECT COUNT(*) FROM dbo.L2_TRIGGER_QUEUE_REPLY;"));
        }
        finally
        {
            await Execute(master, $"ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}];");
        }
    }

    [Fact]
    public async Task ComputedColumnsAndConstraintStatesRoundTripAndFailedReplacementRollsBack()
    {
        var configured = Environment.GetEnvironmentVariable("SQLDEPLOY_TEST_SQL_CONNECTION");
        if (string.IsNullOrEmpty(configured)) return;
        var builder = new SqlConnectionStringBuilder(configured) { InitialCatalog = "master", Pooling = false };
        var database = "SqlDeploy_TableChanges_" + Guid.NewGuid().ToString("N");
        await using var master = new SqlConnection(builder.ConnectionString); await master.OpenAsync();
        await Execute(master, $"CREATE DATABASE [{database}];");
        try
        {
            builder.InitialCatalog = database;
            await using var connection = new SqlConnection(builder.ConnectionString); await connection.OpenAsync();
            await Execute(connection, """
                CREATE TABLE dbo.Parent (Id int NOT NULL PRIMARY KEY);
                INSERT dbo.Parent VALUES (1);
                CREATE TABLE dbo.QC_PAR (Id int NOT NULL, [Type] nvarchar(20) NULL,
                    QCP_TYPE AS (CASE [Type] WHEN 'bool' THEN 'numeric' WHEN 'text' THEN 'text' END));
                INSERT dbo.QC_PAR VALUES (1, 'bool');
                ALTER TABLE dbo.QC_PAR WITH NOCHECK ADD CONSTRAINT CK_Type CHECK NOT FOR REPLICATION ([Type]='text' OR [Type]='bool');
                ALTER TABLE dbo.QC_PAR WITH NOCHECK ADD CONSTRAINT FK_Parent FOREIGN KEY (Id) REFERENCES dbo.Parent(Id);
                """);
            var before = await SchemaCompareService.CaptureSchemaAsync(builder.ConnectionString, ["Table"]);
            var original = before["Table|dbo|QC_PAR"];
            Assert.Contains("NOT FOR REPLICATION", Assert.Single(original.Checks!));
            Assert.Contains("NOT TRUSTED", Assert.Single(original.ForeignKeys!));
            var desired = original with
            {
                Columns = original.Columns!.Where(column => column.Name != "QCP_TYPE").ToArray(),
                // SQL Server leaves NOT FOR REPLICATION constraints untrusted after validation.
                Checks = ["CONSTRAINT [CK_Type] CHECK NOT TRUSTED NOT FOR REPLICATION ([Type]='bool' OR [Type]='text')"],
                ForeignKeys = original.ForeignKeys!.Select(value => value.Replace(" NOT TRUSTED", "")).ToArray()
            };
            var reference = new Dictionary<string, SchemaSnapshotObject>(before) { [original.Key] = desired };
            var options = new SchemaCompareOptions(false, true, false, true, "dbo", false, IgnoreCheckConstraintValueOrder: true);
            var draft = SchemaMigrationDraftBuilder.Build(reference, before, [original.Key], true, options, null, "Reference", "Test", "test", DateTime.UtcNow, null, null);
            var blocks = draft.Content.Split("-- +migrate Down");
            await ExecuteBatches(connection, blocks[0]);
            Assert.Equal("1", await Scalar(connection, "SELECT COUNT(*) FROM dbo.QC_PAR WHERE Id=1 AND [Type]='bool';"));
            var after = await SchemaCompareService.CaptureSchemaAsync(builder.ConnectionString, ["Table"]);
            Assert.All(SchemaCompareService.Compare(reference, after, options), item => Assert.Equal("Identical", item.Status));
            await ExecuteBatches(connection, blocks[1]);
            var restored = await SchemaCompareService.CaptureSchemaAsync(builder.ConnectionString, ["Table"]);
            Assert.All(SchemaCompareService.Compare(before, restored, options), item => Assert.Equal("Identical", item.Status));
            Assert.Equal("numeric", await Scalar(connection, "SELECT QCP_TYPE FROM dbo.QC_PAR;"));
            // DDL compilation errors in a replacement must also roll back the DROP.
            var invalid = new Dictionary<string, SchemaSnapshotObject>(restored)
            {
                [original.Key] = original with { Columns = original.Columns!.Select(column => column.Name == "QCP_TYPE"
                    ? column with { Definition = "[QCP_TYPE] AS ([MissingColumn]*2)" } : column).ToArray() }
            };
            await Assert.ThrowsAsync<SqlException>(() => ExecuteBatches(connection, SchemaCompareService.BuildUpdateScript(invalid, restored, [original.Key], false, options)));
            Assert.Equal("numeric", await Scalar(connection, "SELECT QCP_TYPE FROM dbo.QC_PAR;"));
            Assert.Equal("0", await Scalar(connection, "SELECT @@TRANCOUNT;"));
        }
        finally
        {
            await Execute(master, $"ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}];");
        }
    }

    [Fact]
    public async Task ReorderPreservesRowsIdentityConstraintsIndexesAndRollsBackUnsupportedTables()
    {
        var configured = Environment.GetEnvironmentVariable("SQLDEPLOY_TEST_SQL_CONNECTION");
        if (string.IsNullOrEmpty(configured)) return;
        var builder = new SqlConnectionStringBuilder(configured) { InitialCatalog = "master", Pooling = false };
        var database = "SqlDeploy_ReorderTests_" + Guid.NewGuid().ToString("N");
        await using var master = new SqlConnection(builder.ConnectionString); await master.OpenAsync();
        await Execute(master, $"CREATE DATABASE [{database}];");
        try
        {
            builder.InitialCatalog = database;
            await using var connection = new SqlConnection(builder.ConnectionString); await connection.OpenAsync();
            await Execute(connection, """
                CREATE TABLE dbo.Parent (Id int NOT NULL CONSTRAINT PK_Parent PRIMARY KEY);
                INSERT dbo.Parent VALUES (1);
                CREATE TABLE dbo.Orders (
                    Id int IDENTITY(10, 2) NOT NULL CONSTRAINT PK_Orders PRIMARY KEY CLUSTERED,
                    Code nvarchar(30) NOT NULL CONSTRAINT DF_Orders_Code DEFAULT (N'new'),
                    ParentId int NULL,
                    Qty int NOT NULL CONSTRAINT DF_Orders_Qty DEFAULT ((1)),
                    TwiceQty AS (Qty * 2) PERSISTED,
                    CONSTRAINT CK_Orders_Qty CHECK (Qty >= 0),
                    CONSTRAINT UQ_Orders_Code UNIQUE NONCLUSTERED (Code),
                    CONSTRAINT FK_Orders_Parent FOREIGN KEY (ParentId) REFERENCES dbo.Parent(Id)
                );
                CREATE INDEX IX_Orders_Parent ON dbo.Orders(ParentId DESC) INCLUDE (Qty) WHERE ParentId IS NOT NULL;
                CREATE TABLE dbo.Child (Id int PRIMARY KEY, OrderId int NOT NULL,
                    CONSTRAINT FK_Child_Orders FOREIGN KEY (OrderId) REFERENCES dbo.Orders(Id));
                INSERT dbo.Orders(Code, ParentId, Qty) VALUES (N'one', 1, 4), (N'two', 1, 5);
                INSERT dbo.Child VALUES (1, 10);
                ALTER TABLE dbo.Orders NOCHECK CONSTRAINT CK_Orders_Qty;
                ALTER TABLE dbo.Child NOCHECK CONSTRAINT FK_Child_Orders;
                DBCC CHECKIDENT ('dbo.Orders', RESEED, 50) WITH NO_INFOMSGS;
                """);
            var captured = await SchemaCompareService.CaptureSchemaAsync(builder.ConnectionString, ["Table"]);
            var target = captured["Table|dbo|Orders"];
            Assert.Contains("NOT TRUSTED DISABLED", Assert.Single(target.Checks!));
            Assert.Contains("NOT TRUSTED DISABLED", Assert.Single(captured["Table|dbo|Child"].ForeignKeys!));
            Assert.Contains("CONSTRAINT [DF_Orders_Code] DEFAULT", target.Columns!.Single(c => c.Name == "Code").Definition);
            Assert.Equal("DF_Orders_Code", target.Columns!.Single(c => c.Name == "Code").DefaultConstraintName);
            var reference = target with { Columns = target.Columns!.Reverse().ToArray() };
            var source = new Dictionary<string, SchemaSnapshotObject>(captured) { [target.Key] = reference };
            var script = SchemaCompareService.BuildColumnOrderScript(source, captured, [target.Key], "Destination", "Reference", "Test").Script;
            await ExecuteBatches(connection, script);
            Assert.Equal("TwiceQty,Qty,ParentId,Code,Id", await Scalar(connection, "SELECT STRING_AGG(name, ',') WITHIN GROUP (ORDER BY column_id) FROM sys.columns WHERE object_id = OBJECT_ID('dbo.Orders');"));
            Assert.Equal("2", await Scalar(connection, "SELECT COUNT(*) FROM dbo.Orders;"));
            Assert.Equal("18", await Scalar(connection, "SELECT SUM(TwiceQty) FROM dbo.Orders;"));
            Assert.Equal("50", await Scalar(connection, "SELECT CONVERT(varchar(30), IDENT_CURRENT('dbo.Orders'));"));
            Assert.Equal("1", await Scalar(connection, "SELECT COUNT(*) FROM sys.index_columns WHERE object_id = OBJECT_ID('dbo.Orders') AND is_included_column = 1;"));
            Assert.Equal("1", await Scalar(connection, "SELECT COUNT(*) FROM sys.indexes WHERE object_id = OBJECT_ID('dbo.Orders') AND has_filter = 1;"));
            Assert.Equal("1", await Scalar(connection, "SELECT CONVERT(int, is_disabled) FROM sys.foreign_keys WHERE name = 'FK_Child_Orders';"));
            Assert.Equal("1", await Scalar(connection, "SELECT CONVERT(int, is_disabled) FROM sys.check_constraints WHERE name = 'CK_Orders_Qty';"));
            Assert.Equal("2", await Scalar(connection, "SELECT COUNT(*) FROM sys.default_constraints WHERE parent_object_id = OBJECT_ID('dbo.Orders') AND name IN ('DF_Orders_Code','DF_Orders_Qty');"));
            await Execute(connection, "INSERT dbo.Orders(Code, ParentId) VALUES (N'three', 1);");
            Assert.Equal("52", await Scalar(connection, "SELECT Id FROM dbo.Orders WHERE Code = N'three';"));
            // A script is safe to re-run once the desired order is already present.
            var objectId = await Scalar(connection, "SELECT OBJECT_ID('dbo.Orders');");
            await ExecuteBatches(connection, script);
            Assert.Equal(objectId, await Scalar(connection, "SELECT OBJECT_ID('dbo.Orders');"));
            // Renames are also runnable, transactional and re-runnable.
            var renamed = reference with { Keys = reference.Keys!.Select(k => k.Replace("PK_Orders", "PK_Orders_Matched")).ToArray() };
            var rename = SchemaCompareService.BuildMatchingKeyRenameScript(new Dictionary<string, SchemaSnapshotObject> { [target.Key] = renamed },
                captured, [target.Key], "Destination", "Reference", "Test", [new(target.Key, "PK_Orders_Matched", "PK_Orders", "PK_Orders_Matched")]).Script;
            await ExecuteBatches(connection, rename); await ExecuteBatches(connection, rename);
            Assert.Equal("1", await Scalar(connection, "SELECT COUNT(*) FROM sys.key_constraints WHERE name = N'PK_Orders_Matched';"));
            // Index-level metadata cannot be carried over, so the rebuild refuses it (table and column properties are carried over).
            await Execute(connection, "EXEC sys.sp_addextendedproperty @name=N'Test', @value=N'Keep me', @level0type=N'SCHEMA', @level0name=N'dbo', @level1type=N'TABLE', @level1name=N'Orders', @level2type=N'INDEX', @level2name=N'IX_Orders_Parent';");
            var reverse = SchemaCompareService.BuildColumnOrderScript(captured, source, [target.Key], "Destination", "Reference", "Test").Script;
            await Assert.ThrowsAsync<SqlException>(() => ExecuteBatches(connection, reverse));
            Assert.Equal(objectId, await Scalar(connection, "SELECT OBJECT_ID('dbo.Orders');"));
            Assert.Equal("3", await Scalar(connection, "SELECT COUNT(*) FROM dbo.Orders;"));
            Assert.Equal("0", await Scalar(connection, "SELECT @@TRANCOUNT;"));
            Assert.Equal("0", await Scalar(connection, "SELECT COUNT(*) FROM sys.tables WHERE name LIKE '__SqlDeploy_Reorder_%';"));
            await Execute(connection, "CREATE TYPE dbo.AmountType FROM decimal(19,4) NULL;");
            await Execute(connection, """
                CREATE TABLE dbo.Variety (
                    Id int NOT NULL, Amount dbo.AmountType NULL, Payload nvarchar(max) NULL,
                    Document xml NULL, At datetime2(3) NULL, Bytes varbinary(12) NULL,
                    Guid uniqueidentifier ROWGUIDCOL NOT NULL CONSTRAINT DF_Variety_Guid DEFAULT (NEWID())
                );
                INSERT dbo.Variety (Id, Amount, Payload, Document, At, Bytes)
                    VALUES (1, 12.3456, N'keep me', N'<value>one</value>', '2026-10-12T12:34:56.123', 0x010203);
                """);
            var varietySchema = await SchemaCompareService.CaptureSchemaAsync(builder.ConnectionString, ["Table"]);
            var variety = varietySchema["Table|dbo|Variety"];
            var varietyReference = new Dictionary<string, SchemaSnapshotObject>(varietySchema) { [variety.Key] = variety with { Columns = variety.Columns!.Reverse().ToArray() } };
            await ExecuteBatches(connection, SchemaCompareService.BuildColumnOrderScript(varietyReference, varietySchema, [variety.Key], "Destination", "Ref", "Test").Script);
            Assert.Equal("Guid,Bytes,At,Document,Payload,Amount,Id", await Scalar(connection, "SELECT STRING_AGG(name, ',') WITHIN GROUP (ORDER BY column_id) FROM sys.columns WHERE object_id = OBJECT_ID('dbo.Variety');"));
            Assert.Equal("1", await Scalar(connection, "SELECT COUNT(*) FROM dbo.Variety WHERE Amount = 12.3456 AND Payload = N'keep me' AND At = '2026-10-12T12:34:56.123' AND Bytes = 0x010203 AND CONVERT(nvarchar(max), Document) = N'<value>one</value>';"));
            Assert.Equal("AmountType", await Scalar(connection, "SELECT TYPE_NAME(user_type_id) FROM sys.columns WHERE object_id = OBJECT_ID('dbo.Variety') AND name = N'Amount';"));
            // Metadata and row changes between compare and deployment cannot drop columns.
            await Execute(connection, "ALTER TABLE dbo.Variety ADD NewColumn int NULL;");
            await Assert.ThrowsAsync<SqlException>(() => ExecuteBatches(connection, SchemaCompareService.BuildColumnOrderScript(varietySchema, varietyReference, [variety.Key], "Destination", "Ref", "Test").Script));
            Assert.Equal("1", await Scalar(connection, "SELECT COUNT(*) FROM dbo.Variety;"));
            Assert.Equal("0", await Scalar(connection, "SELECT @@TRANCOUNT;"));
        }
        finally
        {
            await Execute(master, $"ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}];");
        }
    }

    [Fact]
    public async Task ReorderPreservesCharacterAliasTypesAndColumnCollations()
    {
        var configured = Environment.GetEnvironmentVariable("SQLDEPLOY_TEST_SQL_CONNECTION");
        if (string.IsNullOrEmpty(configured)) return;
        var builder = new SqlConnectionStringBuilder(configured) { InitialCatalog = "master", Pooling = false };
        var database = "SqlDeploy_ReorderCollation_" + Guid.NewGuid().ToString("N");
        await using var master = new SqlConnection(builder.ConnectionString); await master.OpenAsync();
        await Execute(master, $"CREATE DATABASE [{database}] COLLATE Latin1_General_100_CI_AS;");
        try
        {
            builder.InitialCatalog = database;
            await using var connection = new SqlConnection(builder.ConnectionString); await connection.OpenAsync();
            await Execute(connection, "CREATE SCHEMA app;");
            await Execute(connection, "CREATE TYPE app.LabelType FROM nvarchar(24) NULL;");
            await Execute(connection, """
                CREATE TABLE dbo.Labels (
                    Description app.LabelType NULL,
                    Code nvarchar(24) COLLATE Latin1_General_100_BIN2 NOT NULL
                );
                INSERT dbo.Labels (Description, Code) VALUES (N'Keep me', N'AbC');
                """);

            var captured = await SchemaCompareService.CaptureSchemaAsync(builder.ConnectionString, ["Table"]);
            var table = captured["Table|dbo|Labels"];
            var reordered = new Dictionary<string, SchemaSnapshotObject>(captured) { [table.Key] = table with { Columns = table.Columns!.Reverse().ToArray() } };
            var script = SchemaCompareService.BuildColumnOrderScript(captured, reordered, [table.Key], "Source", "Test", "Ref").Script;
            await ExecuteBatches(connection, script);

            const string columnOrder = "SELECT STRING_AGG(name, ',') WITHIN GROUP (ORDER BY column_id) FROM sys.columns WHERE object_id = OBJECT_ID('dbo.Labels');";
            const string description = "SELECT Description FROM dbo.Labels;";
            const string code = "SELECT Code FROM dbo.Labels;";
            const string descriptionCollation = "SELECT collation_name FROM sys.columns WHERE object_id = OBJECT_ID('dbo.Labels') AND name = N'Description';";
            Assert.Equal("Code,Description", await Scalar(connection, columnOrder));
            Assert.Equal("Keep me", await Scalar(connection, description));
            Assert.Equal("AbC", await Scalar(connection, code));
            Assert.Equal("1", await Scalar(connection, "SELECT COUNT(*) FROM sys.columns WHERE object_id = OBJECT_ID('dbo.Labels') AND name = N'Description' AND user_type_id = TYPE_ID(N'app.LabelType');"));
            Assert.Equal("Latin1_General_100_CI_AS", await Scalar(connection, descriptionCollation));
            Assert.Equal("Latin1_General_100_BIN2", await Scalar(connection, "SELECT collation_name FROM sys.columns WHERE object_id = OBJECT_ID('dbo.Labels') AND name = N'Code';"));

            // Changing the database default updates the type's collation but leaves existing columns alone.
            await connection.CloseAsync();
            await Execute(master, $"ALTER DATABASE [{database}] COLLATE Latin1_General_100_CS_AS;");
            await connection.OpenAsync();
            var reverse = SchemaCompareService.BuildColumnOrderScript(reordered, captured, [table.Key], "Source", "Test", "Ref").Script;
            var error = await Assert.ThrowsAsync<SqlException>(() => ExecuteBatches(connection, reverse));
            Assert.Contains("Alias-type columns with a different collation", error.Message);
            Assert.Equal("Code,Description", await Scalar(connection, columnOrder));
            Assert.Equal("Keep me", await Scalar(connection, description));
            Assert.Equal("AbC", await Scalar(connection, code));
            Assert.Equal("Latin1_General_100_CI_AS", await Scalar(connection, descriptionCollation));
            Assert.Equal("0", await Scalar(connection, "SELECT @@TRANCOUNT;"));
        }
        finally
        {
            await Execute(master, $"ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}];");
        }
    }

    [Fact]
    public async Task UpdateReplacesRelatedKeysLateAndRollsBackWhenExistingRowsFailValidation()
    {
        var configured = Environment.GetEnvironmentVariable("SQLDEPLOY_TEST_SQL_CONNECTION");
        if (string.IsNullOrEmpty(configured)) return;
        var builder = new SqlConnectionStringBuilder(configured) { InitialCatalog = "master", Pooling = false };
        var database = "SqlDeploy_KeyChanges_" + Guid.NewGuid().ToString("N");
        await using var master = new SqlConnection(builder.ConnectionString); await master.OpenAsync();
        await Execute(master, $"CREATE DATABASE [{database}];");
        try
        {
            builder.InitialCatalog = database;
            await using var connection = new SqlConnection(builder.ConnectionString); await connection.OpenAsync();
            await Execute(connection, """
                CREATE TABLE dbo.ZParent (
                    Id int NOT NULL CONSTRAINT PK_Parent PRIMARY KEY NONCLUSTERED,
                    Code int NOT NULL,
                    AlternateCode int NOT NULL CONSTRAINT UQ_Parent UNIQUE CLUSTERED
                );
                CREATE TABLE dbo.AChild (
                    ParentId int NOT NULL CONSTRAINT FK_Child_Parent REFERENCES dbo.ZParent(Id),
                    ParentCode int NOT NULL
                );
                INSERT dbo.ZParent VALUES (1, 10, 100);
                INSERT dbo.AChild VALUES (1, 99);
                """);
            var destination = await SchemaCompareService.CaptureSchemaAsync(builder.ConnectionString, ["Table"]);
            var parent = destination["Table|dbo|ZParent"];
            var child = destination["Table|dbo|AChild"];
            var source = new Dictionary<string, SchemaSnapshotObject>(destination)
            {
                [parent.Key] = parent with
                {
                    Keys = ["CONSTRAINT [PK_Parent] PRIMARY KEY CLUSTERED ([Code] ASC)", "CONSTRAINT [UQ_Parent] UNIQUE NONCLUSTERED ([AlternateCode] ASC)"]
                },
                [child.Key] = child with { ForeignKeys = ["CONSTRAINT [FK_Child_Parent] FOREIGN KEY ([ParentCode]) REFERENCES [dbo].[ZParent] ([Code]) ON DELETE CASCADE ON UPDATE NO ACTION"] }
            };
            var parentOnly = SchemaCompareService.BuildUpdateScript(source, destination, [parent.Key], false, null);
            var dependency = await Assert.ThrowsAsync<SqlException>(() => ExecuteBatches(connection, parentOnly));
            Assert.Contains("Another foreign key still references this primary or unique key", dependency.Message);
            var script = SchemaCompareService.BuildUpdateScript(source, destination, null, false, null);
            var rejected = await Assert.ThrowsAsync<SqlException>(() => ExecuteBatches(connection, script));
            Assert.Equal(547, rejected.Number);
            var afterFailure = await SchemaCompareService.CaptureSchemaAsync(builder.ConnectionString, ["Table"]);
            Assert.Equal(parent.Keys, afterFailure[parent.Key].Keys);
            Assert.Equal(child.ForeignKeys, afterFailure[child.Key].ForeignKeys);
            Assert.Equal("0", await Scalar(connection, "SELECT @@TRANCOUNT;"));

            await Execute(connection, "UPDATE dbo.AChild SET ParentCode = 10;");
            await ExecuteBatches(connection, script);
            var after = await SchemaCompareService.CaptureSchemaAsync(builder.ConnectionString, ["Table"]);
            Assert.All(SchemaCompareService.Compare(source, after, null), row => Assert.Equal("Identical", row.Status));
            Assert.Equal("1", await Scalar(connection, "SELECT COUNT(*) FROM dbo.AChild WHERE ParentId = 1 AND ParentCode = 10;"));
        }
        finally
        {
            await Execute(master, $"ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}];");
        }
    }

    [Fact]
    public async Task UpdateAppliesColumnDefaultsAndRestoresTheOriginalDefaultOnFailure()
    {
        var configured = Environment.GetEnvironmentVariable("SQLDEPLOY_TEST_SQL_CONNECTION");
        if (string.IsNullOrEmpty(configured)) return;
        var builder = new SqlConnectionStringBuilder(configured) { InitialCatalog = "master", Pooling = false };
        var database = "SqlDeploy_DefaultChanges_" + Guid.NewGuid().ToString("N");
        await using var master = new SqlConnection(builder.ConnectionString); await master.OpenAsync();
        await Execute(master, $"CREATE DATABASE [{database}];");
        try
        {
            builder.InitialCatalog = database;
            await using var connection = new SqlConnection(builder.ConnectionString); await connection.OpenAsync();
            await Execute(connection, """
                CREATE TABLE dbo.Defaults (
                    Id int NOT NULL,
                    IsActive bit NOT NULL CONSTRAINT DF_Defaults_IsActive DEFAULT ((0)),
                    CreatedAt datetime2(0) NOT NULL,
                    Retired int NULL CONSTRAINT DF_Defaults_Retired DEFAULT ((9))
                );
                INSERT dbo.Defaults (Id, CreatedAt) VALUES (1, '2026-10-12');
                """);
            var original = await SchemaCompareService.CaptureSchemaAsync(builder.ConnectionString, ["Table"]);
            await Execute(connection, """
                ALTER TABLE dbo.Defaults DROP CONSTRAINT DF_Defaults_IsActive, DF_Defaults_Retired;
                ALTER TABLE dbo.Defaults ADD CONSTRAINT DF_Defaults_ActiveNow DEFAULT ((1)) FOR IsActive;
                ALTER TABLE dbo.Defaults ADD CONSTRAINT DF_Defaults_CreatedAt DEFAULT (sysutcdatetime()) FOR CreatedAt;
                """);
            var desired = await SchemaCompareService.CaptureSchemaAsync(builder.ConnectionString, ["Table"]);
            var table = Assert.Single(desired.Values);
            var draft = SchemaMigrationDraftBuilder.Build(desired, original, [table.Key], false, null, null,
                "Reference", "Test", "test", DateTime.UtcNow, null, null);
            var blocks = draft.Content.Split("-- +migrate Down");
            Assert.Empty(draft.Warnings);
            await ExecuteBatches(connection, blocks[1]);
            var afterDown = await SchemaCompareService.CaptureSchemaAsync(builder.ConnectionString, ["Table"]);
            Assert.Equal("Identical", Assert.Single(SchemaCompareService.Compare(original, afterDown, null)).Status);

            // Simulate a constraint name taken after comparing the schemas.
            await Execute(connection, "CREATE TABLE dbo.Conflicting (Id int CONSTRAINT DF_Defaults_ActiveNow DEFAULT ((0)));");
            await Assert.ThrowsAsync<SqlException>(() => ExecuteBatches(connection, blocks[0]));
            await Execute(connection, "DROP TABLE dbo.Conflicting;");
            var afterFailure = await SchemaCompareService.CaptureSchemaAsync(builder.ConnectionString, ["Table"]);
            Assert.Equal("Identical", Assert.Single(SchemaCompareService.Compare(original, afterFailure, null)).Status);
            Assert.Equal("0", await Scalar(connection, "SELECT @@TRANCOUNT;"));

            await ExecuteBatches(connection, blocks[0]);
            var afterUp = await SchemaCompareService.CaptureSchemaAsync(builder.ConnectionString, ["Table"]);
            Assert.Equal("Identical", Assert.Single(SchemaCompareService.Compare(desired, afterUp, null)).Status);
            await Execute(connection, "INSERT dbo.Defaults (Id) VALUES (2);");
            Assert.Equal("1", await Scalar(connection, "SELECT COUNT(*) FROM dbo.Defaults WHERE Id = 2 AND IsActive = 1 AND CreatedAt IS NOT NULL AND Retired IS NULL;"));
            Assert.Equal("1", await Scalar(connection, "SELECT COUNT(*) FROM dbo.Defaults WHERE Id = 1 AND IsActive = 0 AND CreatedAt = '2026-10-12' AND Retired = 9;"));
        }
        finally
        {
            await Execute(master, $"ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}];");
        }
    }

    private static async Task ExecuteBatches(SqlConnection connection, string script)
    {
        foreach (var batch in SqlBatchSplitter.Split(script)) await Execute(connection, batch);
    }
    private static async Task Execute(SqlConnection connection, string sql)
    {
        await using var command = connection.CreateCommand(); command.CommandText = sql; command.CommandTimeout = 60;
        await command.ExecuteNonQueryAsync();
    }
    private static async Task<string> Scalar(SqlConnection connection, string sql)
    {
        await using var command = connection.CreateCommand(); command.CommandText = sql;
        return Convert.ToString(await command.ExecuteScalarAsync())!;
    }
}
