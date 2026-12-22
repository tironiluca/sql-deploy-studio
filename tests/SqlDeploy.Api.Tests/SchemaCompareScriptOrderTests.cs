using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class SchemaCompareScriptOrderTests
{
    private static readonly SchemaCompareOptions Strict = new(false, false, false, false, "dbo", false);
    private static readonly SchemaCompareOptions IgnoreCollation = Strict with { IgnoreColumnCollation = true };

    private static SchemaSnapshotObject Module(string type, string schema, string name, string sql) => new($"{type}|{schema}|{name}", schema, name, type, sql, sql);
    private static SchemaSnapshotObject Schema(string name) => new($"Schema||{name}", "", name, "Schema", $"SCHEMA [{name}] AUTHORIZATION [dbo]", $"CREATE SCHEMA [{name}] AUTHORIZATION [dbo];");
    private static SchemaSnapshotObject Table(string schema, string name, string[] columns, string[]? keys = null, string[]? checks = null, string[]? foreignKeys = null, string[]? indexes = null)
    {
        var parts = new SchemaCompareService.TableParts(columns.Select(column => new SchemaSnapshotColumn(column[1..column.IndexOf(']')], column)).ToList(),
            (keys ?? []).ToList(), (checks ?? []).ToList(), (foreignKeys ?? []).ToList(), (indexes ?? []).ToList());
        return new($"Table|{schema}|{name}", schema, name, "Table", SchemaCompareService.TableDefinition(schema, name, parts), SchemaCompareService.TableCreateScript(schema, name, parts),
            parts.Columns, parts.Keys, parts.Checks, parts.ForeignKeys, parts.Indexes);
    }
    private static Dictionary<string, SchemaSnapshotObject> Catalog(params SchemaSnapshotObject[] items) => items.ToDictionary(item => item.Key, StringComparer.OrdinalIgnoreCase);
    private static string Script(Dictionary<string, SchemaSnapshotObject> source, Dictionary<string, SchemaSnapshotObject> destination, bool includeDrops = false, SchemaCompareOptions? options = null)
        => SchemaCompareService.BuildUpdateScript(source, destination, null, includeDrops, options ?? Strict);
    private static int At(string script, string text)
    {
        var index = script.IndexOf(text, StringComparison.Ordinal);
        Assert.True(index >= 0, $"'{text}' is not in the script:\n{script}");
        return index;
    }

    [Theory]
    [InlineData("-- =============================================\n-- Author: someone\n-- =============================================\nCREATE PROCEDURE [dbo].[P] AS SELECT 1")]
    [InlineData("/* header\n   /* nested */ */\r\n\r\nCREATE   PROC dbo.P AS SELECT 1")]
    [InlineData("\n  -- one\n  /* two */ -- three\nALTER PROCEDURE dbo.P AS SELECT 1")]
    [InlineData("create or alter procedure dbo.P as select 1")]
    [InlineData("CREATE PROCEDURE dbo.P AS SELECT 1")]
    public void ProgrammableObjectsAreAlwaysScriptedAsCreateOrAlter(string definition)
    {
        var source = Catalog(Module("StoredProcedure", "dbo", "P", definition));
        var existing = Catalog(Module("StoredProcedure", "dbo", "P", "CREATE PROCEDURE dbo.P AS SELECT 0"));
        foreach (var script in new[] { Script(source, existing), Script(source, Catalog()) })
        {
            Assert.Matches(@"(?i)CREATE OR ALTER\s+PROC", script);
            Assert.DoesNotMatch(@"(?im)^\s*CREATE\s+PROC", script);
            Assert.DoesNotMatch(@"(?im)^\s*ALTER\s+PROC", script);
        }
    }

    [Fact]
    public void TheHeaderCommentOfAProgrammableObjectIsKept()
    {
        var script = Script(Catalog(Module("View", "dbo", "V", "-- Author: someone\nCREATE VIEW dbo.V AS SELECT 1 AS Id")), Catalog());
        Assert.True(At(script, "-- Author: someone") < At(script, "CREATE OR ALTER VIEW dbo.V"));
    }

    // The stored definition is the whole batch, and CREATE OR ALTER is stored with
    // its spaces left behind. Neither may make a deployed object look different.
    [Fact]
    public void AnObjectIsIdenticalToItsSourceAfterTheScriptHasRun()
    {
        var source = Module("View", "dbo", "V", "-- Author: someone\nCREATE VIEW dbo.V AS SELECT 1 AS Id");
        var script = Script(Catalog(source), Catalog(Module("View", "dbo", "V", "CREATE VIEW dbo.V AS SELECT 0 AS Id")));
        var stored = SqlBatchSplitter.Split(script).Single(batch => batch.Contains("CREATE OR ALTER VIEW")).Replace("CREATE OR ALTER VIEW", "CREATE   VIEW");
        Assert.Equal("Identical", Assert.Single(SchemaCompareService.Compare(Catalog(source), Catalog(Module("View", "dbo", "V", stored)), null)).Status);
        Assert.Equal("Different", Assert.Single(SchemaCompareService.Compare(Catalog(source), Catalog(Module("View", "dbo", "V", stored.Replace("SELECT 1", "SELECT  1"))), null)).Status);
    }

    [Fact]
    public void ObjectsAreScriptedAfterTheObjectsTheyUse()
    {
        var customers = Table("app", "Customers", ["[Id] int NOT NULL"], ["CONSTRAINT [PK_Customers] PRIMARY KEY CLUSTERED ([Id] ASC)"]);
        var orders = Table("app", "Orders", ["[Id] int NOT NULL", "[CustomerId] int NOT NULL", "[Tax] int NOT NULL CONSTRAINT [DF_Orders_Tax] DEFAULT ([app].[fnTax]())"],
            ["CONSTRAINT [PK_Orders] PRIMARY KEY CLUSTERED ([Id] ASC)"], null,
            ["CONSTRAINT [FK_Orders_Customers] FOREIGN KEY ([CustomerId]) REFERENCES [app].[Customers] ([Id]) ON DELETE NO ACTION ON UPDATE NO ACTION"],
            ["NONCLUSTERED INDEX [IX_Orders_Customer] ([CustomerId] ASC)"]);
        var source = Catalog(
            Module("StoredProcedure", "dbo", "aReport", "CREATE PROCEDURE [dbo].[aReport] AS SELECT * FROM dbo.vOrders"),
            Module("View", "dbo", "vOrders", "CREATE VIEW [dbo].[vOrders] AS SELECT o.Id FROM app.Orders o"),
            Module("Function", "app", "fnTax", "CREATE FUNCTION [app].[fnTax]() RETURNS int AS BEGIN RETURN 1 END"),
            Module("Trigger", "app", "trOrders", "CREATE TRIGGER [app].[trOrders] ON [app].[Orders] AFTER INSERT AS SET NOCOUNT ON"),
            orders, customers, Schema("app"));
        var script = Script(source, Catalog());

        var order = new[] { "CREATE SCHEMA [app]", "CREATE OR ALTER FUNCTION [app].[fnTax]", "CREATE TABLE [app].[Orders]", "CREATE OR ALTER VIEW [dbo].[vOrders]",
            "CREATE OR ALTER PROCEDURE [dbo].[aReport]" }.Select(text => At(script, text)).ToArray();
        Assert.Equal(order.Order(), order);
        Assert.True(At(script, "CREATE TABLE [app].[Orders]") < At(script, "CREATE OR ALTER TRIGGER [app].[trOrders]"));

        // Indexes come before foreign keys, which can reference a standalone unique index.
        var foreignKey = At(script, "ALTER TABLE [app].[Orders] ADD CONSTRAINT [FK_Orders_Customers]");
        Assert.True(foreignKey > At(script, "CREATE TABLE [app].[Customers]") && foreignKey > At(script, "CREATE OR ALTER PROCEDURE [dbo].[aReport]"));
        Assert.True(At(script, "CREATE NONCLUSTERED INDEX [IX_Orders_Customer] ON [app].[Orders] ([CustomerId] ASC);") < foreignKey);
        Assert.DoesNotContain("FOREIGN KEY", script[..At(script, "-- Primary, unique and foreign key changes")]);
    }

    [Fact]
    public void AnExistingTableGetsItsForeignKeyAfterTheNewReferencedUniqueIndex()
    {
        var parent = Table("dbo", "ZParent", ["[Code] int NOT NULL"], indexes: ["UNIQUE NONCLUSTERED INDEX [UX_Parent_Code] ([Code] ASC)"]);
        var current = Table("dbo", "AChild", ["[Code] int NOT NULL"]);
        var child = current with { ForeignKeys = ["CONSTRAINT [FK_Child_Parent] FOREIGN KEY ([Code]) REFERENCES [dbo].[ZParent] ([Code])"] };
        var script = Script(Catalog(child, parent), Catalog(current));
        Assert.True(At(script, "CREATE UNIQUE NONCLUSTERED INDEX [UX_Parent_Code]") < At(script, "ADD CONSTRAINT [FK_Child_Parent]"));
        var childOnly = SchemaCompareService.BuildUpdateScript(Catalog(child, parent), Catalog(current), [child.Key], false, Strict);
        Assert.Contains("-- Review the referenced table", childOnly);
        Assert.DoesNotContain("BEGIN TRANSACTION", childOnly);
    }

    [Fact]
    public void AForeignKeyKeptByUpIsNotAddedAgainByDown()
    {
        var parent = Table("dbo", "Parent", ["[Id] int NOT NULL"], keys: ["CONSTRAINT [PK_Parent] PRIMARY KEY CLUSTERED ([Id] ASC)"]);
        var current = Table("dbo", "Child", ["[Id] int NOT NULL", "[OldParentId] int NULL", "[NewParentId] int NULL"],
            foreignKeys: ["CONSTRAINT [FK_Old] FOREIGN KEY ([OldParentId]) REFERENCES [dbo].[Parent] ([Id])"]);
        var wanted = current with { ForeignKeys = ["CONSTRAINT [FK_New] FOREIGN KEY ([NewParentId]) REFERENCES [dbo].[Parent] ([Id])"] };
        var draft = SchemaMigrationDraftBuilder.Build(Catalog(wanted, parent), Catalog(current, parent), [current.Key], false, Strict, null,
            "Source", "Destination", "test", DateTime.UtcNow, null, null);
        var blocks = draft.Content.Split("-- +migrate Down");
        Assert.Contains("ADD CONSTRAINT [FK_New]", blocks[0]);
        Assert.DoesNotContain("DROP CONSTRAINT [FK_Old]", blocks[0]);
        Assert.Contains("DROP CONSTRAINT [FK_New]", blocks[1]);
        Assert.DoesNotContain("ADD CONSTRAINT [FK_Old]", blocks[1]);
    }

    [Fact]
    public void ANameInACommentOrAStringIsNotADependency()
    {
        var plain = Catalog(
            Module("StoredProcedure", "dbo", "P1", "CREATE PROCEDURE [dbo].[P1] AS -- calls dbo.P2\nSELECT 'dbo.P2' /* dbo.P2 */"),
            Module("StoredProcedure", "dbo", "P2", "CREATE PROCEDURE [dbo].[P2] AS SELECT 1"));
        var script = Script(plain, Catalog());
        Assert.True(At(script, "[dbo].[P1]") < At(script, "[dbo].[P2]"));

        var calls = Catalog(
            Module("StoredProcedure", "dbo", "P1", "CREATE PROCEDURE [dbo].[P1] AS EXEC [dbo].[P2]"),
            Module("StoredProcedure", "dbo", "P2", "CREATE PROCEDURE [dbo].[P2] AS SELECT 1"));
        script = Script(calls, Catalog());
        Assert.True(At(script, "CREATE OR ALTER PROCEDURE [dbo].[P2]") < At(script, "CREATE OR ALTER PROCEDURE [dbo].[P1]"));
    }

    [Fact]
    public void AnUnqualifiedNameMeansTheObjectsOwnSchemaBeforeDbo()
    {
        var source = Catalog(Schema("app"),
            Module("StoredProcedure", "app", "p", "CREATE PROCEDURE [app].[p] AS EXEC q"),
            Module("StoredProcedure", "app", "q", "CREATE PROCEDURE [app].[q] AS SELECT 1"),
            Module("StoredProcedure", "dbo", "q", "CREATE PROCEDURE [dbo].[q] AS SELECT 2"));
        var script = Script(source, Catalog());
        Assert.True(At(script, "CREATE OR ALTER PROCEDURE [app].[q]") < At(script, "CREATE OR ALTER PROCEDURE [app].[p]"));
    }

    [Fact]
    public void ACircularReferenceIsReportedAndStillScripted()
    {
        var source = Catalog(
            Module("StoredProcedure", "dbo", "A", "CREATE PROCEDURE [dbo].[A] AS EXEC [dbo].[B]"),
            Module("StoredProcedure", "dbo", "B", "CREATE PROCEDURE [dbo].[B] AS EXEC [dbo].[A]"),
            Module("StoredProcedure", "dbo", "Recursive", "CREATE PROCEDURE [dbo].[Recursive] AS EXEC [dbo].[Recursive]"));
        var script = Script(source, Catalog());
        Assert.Matches(@"-- Warning: Circular dependency between StoredProcedure \[dbo\]\.\[A\], StoredProcedure \[dbo\]\.\[B\]\.", script);
        Assert.Equal(1, Regex.Matches(script, "-- Warning:").Count);
        foreach (var name in new[] { "A", "B", "Recursive" }) At(script, $"CREATE OR ALTER PROCEDURE [dbo].[{name}]");
        Assert.Equal(script, Script(source, Catalog()));
    }

    [Fact]
    public void DropsComeAfterTheChangesAndGoDependentsFirst()
    {
        var parent = Table("dbo", "Parent", ["[Id] int NOT NULL"], ["CONSTRAINT [PK_Parent] PRIMARY KEY CLUSTERED ([Id] ASC)"]);
        var child = Table("dbo", "Child", ["[Id] int NOT NULL", "[ParentId] int NOT NULL"], ["CONSTRAINT [PK_Child] PRIMARY KEY CLUSTERED ([Id] ASC)"], null,
            ["CONSTRAINT [FK_Child_Parent] FOREIGN KEY ([ParentId]) REFERENCES [dbo].[Parent] ([Id]) ON DELETE NO ACTION ON UPDATE NO ACTION"]);
        var keeper = Table("dbo", "Keeper", ["[Id] int NOT NULL", "[ParentId] int NULL"], ["CONSTRAINT [PK_Keeper] PRIMARY KEY CLUSTERED ([Id] ASC)"]);
        var keeperToday = Table("dbo", "Keeper", ["[Id] int NOT NULL", "[ParentId] int NULL"], ["CONSTRAINT [PK_Keeper] PRIMARY KEY CLUSTERED ([Id] ASC)"], null,
            ["CONSTRAINT [FK_Keeper_Parent] FOREIGN KEY ([ParentId]) REFERENCES [dbo].[Parent] ([Id]) ON DELETE NO ACTION ON UPDATE NO ACTION"]);
        var view = Module("View", "dbo", "vParent", "CREATE VIEW [dbo].[vParent] AS SELECT Id FROM dbo.Parent");
        var script = Script(Catalog(keeper), Catalog(parent, child, keeperToday, view), includeDrops: true);

        Assert.True(At(script, "-- Table [dbo].[Keeper] (update)") < At(script, "-- Exists only in destination"));
        var order = new[] { "DROP VIEW [dbo].[vParent]", "DROP TABLE [dbo].[Child]", "ALTER TABLE [dbo].[Keeper] DROP CONSTRAINT [FK_Keeper_Parent]", "DROP TABLE [dbo].[Parent]" }
            .Select(text => At(script, text)).ToArray();
        Assert.Equal(order.Order(), order);
        // Child is dropped first, which removes its key; only the table that stays needs its key dropped.
        Assert.DoesNotContain("DROP CONSTRAINT [FK_Child_Parent]", script);
        Assert.DoesNotContain("DROP TABLE", Script(Catalog(keeper), Catalog(parent, child, keeperToday, view)));
    }

    [Fact]
    public void ATableWithoutCatalogPartsKeepsItsWholeCreateScript()
    {
        var legacy = new SchemaSnapshotObject("Table|dbo|Old", "dbo", "Old", "Table", "TABLE [dbo].[Old]", "CREATE TABLE [dbo].[Old] (\n  [Id] int NOT NULL COLLATE Latin1_General_CI_AS\n);\nALTER TABLE [dbo].[Old] ADD CONSTRAINT [FK] FOREIGN KEY ([Id]) REFERENCES [dbo].[Other] ([Id]);");
        var script = Script(Catalog(legacy), Catalog());
        Assert.Contains(legacy.CreateScript, script);
        Assert.DoesNotContain("foreign keys and indexes (create)", script);
    }

    [Fact]
    public void IgnoringCollationKeepsItOutOfTheGeneratedSql()
    {
        var columns = new[]
        {
            "[Id] int NOT NULL",
            "[Name] nvarchar(40) COLLATE Latin1_General_CI_AS NOT NULL",
            "[Upper] AS (UPPER([Name]) COLLATE Latin1_General_CI_AS) PERSISTED",
            "[Note] nvarchar(10) COLLATE SQL_Latin1_General_CP1_CI_AS NULL CONSTRAINT [DF_Note] DEFAULT (N'COLLATE Keep')"
        };
        var table = Table("dbo", "People", columns, ["CONSTRAINT [PK_People] PRIMARY KEY CLUSTERED ([Id] ASC)"]);

        var created = Script(Catalog(table), Catalog(), options: IgnoreCollation);
        Assert.DoesNotContain("COLLATE Latin1_General_CI_AS NOT NULL", created);
        Assert.DoesNotContain("COLLATE SQL_Latin1_General_CP1_CI_AS", created);
        Assert.Contains("[Name] nvarchar(40) NOT NULL", created);
        Assert.Contains("[Upper] AS (UPPER([Name]) COLLATE Latin1_General_CI_AS) PERSISTED", created);
        Assert.Contains("DEFAULT (N'COLLATE Keep')", created);
        Assert.Contains("COLLATE Latin1_General_CI_AS NOT NULL", Script(Catalog(table), Catalog(), options: Strict));

        var existing = Table("dbo", "People", ["[Id] int NOT NULL"], ["CONSTRAINT [PK_People] PRIMARY KEY CLUSTERED ([Id] ASC)"]);
        var added = Script(Catalog(table), Catalog(existing), options: IgnoreCollation);
        Assert.Contains("ALTER TABLE [dbo].[People] ADD [Name] nvarchar(40) NOT NULL", added.Replace("-- Review data migration before adding: ", string.Empty));
        Assert.DoesNotContain("COLLATE SQL_Latin1_General_CP1_CI_AS", added);
        Assert.Contains("COLLATE Latin1_General_CI_AS NOT NULL", Script(Catalog(table), Catalog(existing), options: Strict));
    }

    [Theory]
    [InlineData("[Name] nvarchar(40) COLLATE Latin1_General_CI_AS NULL", "[Name] nvarchar(40) NULL")]
    [InlineData("[Name] nvarchar(40) collate [Latin1_General_CI_AS] NOT NULL", "[Name] nvarchar(40) NOT NULL")]
    [InlineData("[Name] nvarchar(40) /* COLLATE Fake */ COLLATE Latin1_General_CI_AS NULL", "[Name] nvarchar(40) /* COLLATE Fake */ NULL")]
    [InlineData("[COLLATE] nvarchar(40) NULL", "[COLLATE] nvarchar(40) NULL")]
    [InlineData("[Name] AS ([A] COLLATE Latin1_General_CI_AS) PERSISTED", "[Name] AS ([A] COLLATE Latin1_General_CI_AS) PERSISTED")]
    [InlineData("[Name] nvarchar(5) NULL CONSTRAINT [DF] DEFAULT (N'x' COLLATE Latin1_General_CI_AS)", "[Name] nvarchar(5) NULL CONSTRAINT [DF] DEFAULT (N'x' COLLATE Latin1_General_CI_AS)")]
    public void OnlyTheColumnsOwnCollateClauseIsRemoved(string definition, string expected) => Assert.Equal(expected, SchemaCompareSql.RemoveColumnCollation(definition));

    [Fact]
    public void NameChainsIgnoreCommentsAndLiteralsAndKeepEscapedNames()
    {
        var chains = SchemaCompareSql.NameChains("SELECT * FROM [dbo].[Orders] o JOIN app.Lines l ON o.Id = l.OrderId -- dbo.Z\nWHERE x = 'dbo.Y' /* dbo.W */ AND [a]]b].c = N'q.r'")
            .Select(chain => string.Join(".", chain)).ToArray();
        Assert.Contains("dbo.Orders", chains); Assert.Contains("app.Lines", chains); Assert.Contains("o.Id", chains); Assert.Contains("a]b.c", chains);
        Assert.DoesNotContain(chains, chain => chain is "dbo.Z" or "dbo.Y" or "dbo.W" or "q.r");
    }

    // Opt in with SQLDEPLOY_TEST_SQL_CONNECTION. Creates and drops only its own uniquely named databases.
    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task AGeneratedScriptRunsInOrderAndLeavesBothDatabasesIdentical()
    {
        var configured = SqlServerQualification.Connection;
        var builder = new SqlConnectionStringBuilder(configured) { InitialCatalog = "master", Pooling = false };
        var suffix = Guid.NewGuid().ToString("N");
        string sourceName = "SqlDeploy_ScriptSrc_" + suffix, destinationName = "SqlDeploy_ScriptDst_" + suffix;
        await using var master = new SqlConnection(builder.ConnectionString); await master.OpenAsync();
        await Run(master, $"CREATE DATABASE [{sourceName}]; CREATE DATABASE [{destinationName}];");
        try
        {
            string Connection(string database) { builder.InitialCatalog = database; return builder.ConnectionString; }
            await using var source = new SqlConnection(Connection(sourceName)); await source.OpenAsync();
            await using var destination = new SqlConnection(Connection(destinationName)); await destination.OpenAsync();

            // Named so that sorting by name puts every object before the objects it needs.
            await RunBatches(source, """
                CREATE SCHEMA app AUTHORIZATION dbo;
                GO
                CREATE TYPE dbo.Code FROM varchar(10) NOT NULL;
                GO
                CREATE FUNCTION app.fnTax() RETURNS int AS BEGIN RETURN 5 END;
                GO
                CREATE TABLE app.Customers (Id int NOT NULL CONSTRAINT PK_Customers PRIMARY KEY, Name nvarchar(40) COLLATE Latin1_General_100_CI_AS_SC NOT NULL);
                CREATE TABLE app.Orders (Id int NOT NULL CONSTRAINT PK_Orders PRIMARY KEY, CustomerId int NOT NULL, Ref dbo.Code NULL,
                    Tax int NOT NULL CONSTRAINT DF_Orders_Tax DEFAULT (app.fnTax()),
                    CONSTRAINT FK_Orders_Customers FOREIGN KEY (CustomerId) REFERENCES app.Customers(Id));
                CREATE INDEX IX_Orders_Customer ON app.Orders(CustomerId DESC);
                CREATE UNIQUE INDEX IX_Orders_Ref ON app.Orders(Ref) WHERE Ref IS NOT NULL;
                CREATE TABLE dbo.Keeper (Id int NOT NULL CONSTRAINT PK_Keeper PRIMARY KEY, ParentId int NULL);
                GO
                -- Reports orders.
                CREATE VIEW dbo.vOrders AS SELECT Id, CustomerId FROM app.Orders;
                GO
                -- =====
                -- Author: someone
                -- =====
                CREATE PROCEDURE dbo.aOrderReport AS SELECT * FROM dbo.vOrders;
                GO
                CREATE TRIGGER app.trOrders ON app.Orders AFTER INSERT AS SET NOCOUNT ON;
                """);
            await RunBatches(destination, """
                CREATE SCHEMA app AUTHORIZATION dbo;
                GO
                CREATE VIEW dbo.vOrders AS SELECT 1 AS Id, 2 AS CustomerId;
                GO
                -- Older version.
                CREATE PROCEDURE dbo.aOrderReport AS SELECT 0 AS Nothing;
                GO
                CREATE TABLE dbo.LegacyParent (Id int NOT NULL CONSTRAINT PK_LegacyParent PRIMARY KEY);
                CREATE TABLE dbo.LegacyChild (Id int NOT NULL CONSTRAINT PK_LegacyChild PRIMARY KEY, ParentId int NOT NULL CONSTRAINT FK_LegacyChild_Parent REFERENCES dbo.LegacyParent(Id));
                CREATE TABLE dbo.Keeper (Id int NOT NULL CONSTRAINT PK_Keeper PRIMARY KEY, ParentId int NULL CONSTRAINT FK_Keeper_Parent REFERENCES dbo.LegacyParent(Id));
                GO
                CREATE VIEW dbo.vLegacy AS SELECT Id FROM dbo.LegacyParent;
                """);

            // SQL Server keeps the comment line above each CREATE in the stored text and rewrites CREATE OR ALTER, so compare without comments and spacing.
            var options = IgnoreCollation with { IgnoreComments = true, IgnoreWhitespace = true };
            var script = SchemaCompareService.BuildUpdateScript(await SchemaCompareService.CaptureSchemaAsync(Connection(sourceName), null),
                await SchemaCompareService.CaptureSchemaAsync(Connection(destinationName), null), null, true, options);
            try { await RunBatches(destination, script); }
            catch (SqlException exception) { throw new InvalidOperationException(exception.Message + Environment.NewLine + script, exception); }

            var after = await SchemaCompareService.CaptureSchemaAsync(Connection(destinationName), null);
            var comparison = SchemaCompareService.Compare(await SchemaCompareService.CaptureSchemaAsync(Connection(sourceName), null), after, options);
            Assert.All(comparison, item => Assert.True(item.Status == "Identical", $"{item.Key} is {item.Status} after the script ran:\n{script}"));
            Assert.Contains("SELECT * FROM dbo.vOrders", after["StoredProcedure|dbo|aOrderReport"].Definition);
            Assert.Equal(0, comparison.Count(item => item.Key.Contains("Legacy", StringComparison.Ordinal)));
            Assert.NotEqual("Latin1_General_100_CI_AS_SC", await Scalar(destination, "SELECT collation_name FROM sys.columns WHERE object_id = OBJECT_ID('app.Customers') AND name = 'Name';"));
        }
        finally
        {
            await Run(master, $"ALTER DATABASE [{sourceName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{sourceName}]; ALTER DATABASE [{destinationName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{destinationName}];");
        }
    }

    private static async Task RunBatches(SqlConnection connection, string script)
    {
        foreach (var batch in SqlBatchSplitter.Split(script)) await Run(connection, batch);
    }
    private static async Task Run(SqlConnection connection, string sql)
    {
        await using var command = connection.CreateCommand(); command.CommandText = sql; command.CommandTimeout = 60;
        await command.ExecuteNonQueryAsync();
    }
    private static async Task<string?> Scalar(SqlConnection connection, string sql)
    {
        await using var command = connection.CreateCommand(); command.CommandText = sql;
        return Convert.ToString(await command.ExecuteScalarAsync());
    }
}
