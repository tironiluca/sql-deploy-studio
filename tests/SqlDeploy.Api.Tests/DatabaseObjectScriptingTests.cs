using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;
using SqlDatabase = SqlDeploy.Api.Tests.MigrationIntegritySqlTests.Database;

namespace SqlDeploy.Api.Tests;

public sealed class DatabaseObjectScriptingTests
{
    private static string? Configured => Environment.GetEnvironmentVariable("SQLDEPLOY_TEST_SQL_CONNECTION");

    private static DatabaseObjectDetailView Item(string type, string definition, string schema = "dbo", string name = "Example",
        bool ansiNulls = true, bool quotedIdentifier = true, bool truncated = false)
        => new(schema, name, type, definition, truncated, [], [], ansiNulls, quotedIdentifier);

    [Theory]
    [InlineData("alter", "ALTER")]
    [InlineData("create", "CREATE")]
    [InlineData("createOrAlter", "CREATE OR ALTER")]
    public void TheDeclarationKeywordsAreReplacedAndTheBodyAndCommentsAreKept(string action, string keyword)
    {
        var script = DatabaseObjectScripting.Build(Item("procedure",
            "-- keeps this comment\nCREATE PROCEDURE dbo.Example @Id int\nAS\nSELECT 'CREATE PROCEDURE dbo.Example' AS [Text], @Id; -- ALTER"), action);
        Assert.Equal($"SET ANSI_NULLS ON;\nGO\nSET QUOTED_IDENTIFIER ON;\nGO\n-- keeps this comment\n{keyword} PROCEDURE [dbo].[Example] @Id int\nAS\nSELECT 'CREATE PROCEDURE dbo.Example' AS [Text], @Id; -- ALTER\nGO\n", script);
    }

    [Theory]
    [InlineData("create  OR\r\n  ALTER function dbo.Example() returns int as begin return 1 end", "scalarFunction", "ALTER  function [dbo].[Example]() returns int as begin return 1 end")]
    [InlineData("CREATE OR ALTER VIEW dbo.Example AS SELECT 1 AS A", "view", "ALTER VIEW [dbo].[Example] AS SELECT 1 AS A")]
    [InlineData("CREATE /* OR ALTER */ VIEW dbo.Example AS SELECT 1 AS A", "view", "ALTER /* OR ALTER */ VIEW [dbo].[Example] AS SELECT 1 AS A")]
    public void ADefinitionStoredAsCreateOrAlterIsNotDoubled(string definition, string type, string expected)
        => Assert.Equal($"SET ANSI_NULLS ON;\nGO\nSET QUOTED_IDENTIFIER ON;\nGO\n{expected}\nGO\n", DatabaseObjectScripting.Build(Item(type, definition), "alter"));

    [Fact]
    public void TheCurrentNameReplacesTheNameStoredInTheDefinitionAfterARename()
    {
        var script = DatabaseObjectScripting.Build(Item("view", "CREATE VIEW [dbo].[OldName] AS SELECT 1 AS A", "sales", "New]Name"), "alter");
        Assert.Contains("ALTER VIEW [sales].[New]]Name] AS SELECT 1 AS A", script);
        Assert.DoesNotContain("OldName", script);
    }

    [Fact]
    public void SessionSettingsFollowTheStoredModuleOptions()
    {
        var script = DatabaseObjectScripting.Build(Item("view", "CREATE VIEW dbo.Example AS SELECT \"x\" AS A", ansiNulls:false, quotedIdentifier:false), "createOrAlter");
        Assert.StartsWith("SET ANSI_NULLS OFF;\nGO\nSET QUOTED_IDENTIFIER OFF;\nGO\nCREATE OR ALTER VIEW", script);
    }

    [Fact]
    public void DropNeedsNoDefinitionAndTablesAndTypesCannotBeScripted()
    {
        Assert.Equal("DROP PROCEDURE [dbo].[Ex]]ample];\nGO\n", DatabaseObjectScripting.Build(Item("procedure", "", name:"Ex]ample"), "drop"));
        Assert.Equal("DROP FUNCTION [dbo].[Example];\nGO\n", DatabaseObjectScripting.Build(Item("tableFunction", ""), "drop"));
        foreach (var type in new[] { "table", "tableType", "userDefinedType" })
            Assert.Throws<InvalidOperationException>(() => DatabaseObjectScripting.Build(Item(type, "CREATE TABLE dbo.Example (Id int)"), "drop"));
    }

    [Theory]
    [InlineData("procedure", "CREATE VIEW dbo.Example AS SELECT 1 AS A")]
    [InlineData("view", "CREATE PROCEDURE dbo.Example AS SELECT 1")]
    [InlineData("procedure", "CREATE PROCEDURE dbo.Example AS SELECT 1\nGO\nCREATE PROCEDURE dbo.Other AS SELECT 2")]
    [InlineData("procedure", "CREATE PROCEDURE dbo.Example AS SELEC 1")]
    [InlineData("procedure", "")]
    [InlineData("procedure", "   ")]
    public void DefinitionsThatCannotBeRewrittenSafelyAreRefused(string type, string definition)
        => Assert.Throws<InvalidOperationException>(() => DatabaseObjectScripting.Build(Item(type, definition), "alter"));

    [Fact]
    public void ATruncatedDefinitionIsNeverScriptedAsAPartialObject()
        => Assert.Throws<InvalidOperationException>(() => DatabaseObjectScripting.Build(Item("procedure", "CREATE PROCEDURE dbo.Example AS SELECT 1", truncated:true), "alter"));

    [Theory]
    [InlineData("create", true)]
    [InlineData("alter", true)]
    [InlineData("createOrAlter", true)]
    [InlineData("drop", true)]
    [InlineData("truncate", false)]
    [InlineData("", false)]
    [InlineData("ALTER", false)]
    public void OnlyTheFourDocumentedActionsAreAccepted(string action, bool expected)
        => Assert.Equal(expected, DatabaseObjectScripting.IsAction(action));

    [Fact]
    public async Task TheCatalogSeparatesRoutinesAndListsTypesAndSynonymsAndGeneratedScriptsRunBack()
    {
        if (string.IsNullOrEmpty(Configured)) return;
        await using var database = await SqlDatabase.CreateAsync(Configured);
        await database.ExecuteAsync("CREATE TABLE dbo.Orders (Id int NOT NULL);");
        await database.ExecuteAsync("CREATE TYPE dbo.Email FROM nvarchar(200) NOT NULL;");
        await database.ExecuteAsync("CREATE TYPE dbo.OrderIds AS TABLE (OrderId int NOT NULL, Note nvarchar(50) NULL);");
        await database.ExecuteAsync("CREATE TYPE dbo.Orders2 AS TABLE (Id bigint NOT NULL);");
        await database.ExecuteAsync("CREATE SYNONYM dbo.RemoteOrders FOR dbo.Orders;");
        await database.ExecuteAsync("CREATE PROCEDURE dbo.PurgeOrders @Days int AS DELETE dbo.Orders;");
        await database.ExecuteAsync("CREATE FUNCTION dbo.OrderCount() RETURNS int AS BEGIN RETURN 1; END;");
        await database.ExecuteAsync("CREATE FUNCTION dbo.GetOrders(@Id int) RETURNS TABLE AS RETURN (SELECT @Id AS OrderId);");

        var explorer = new DatabaseExplorerService();
        var catalog = await explorer.GetCatalogAsync(database.ConnectionString);
        Assert.Equal(["GetOrders:tableFunction", "OrderCount:scalarFunction", "PurgeOrders:procedure"],
            catalog.Routines.OrderBy(r => r.Name, StringComparer.Ordinal).Select(r => $"{r.Name}:{r.Type}"));
        Assert.Equal(["Email:userDefinedType:nvarchar(200):False", "OrderIds:tableType::False", "Orders2:tableType::False"],
            catalog.UserDefinedTypes.OrderBy(t => t.Name, StringComparer.Ordinal).Select(t => $"{t.Name}:{t.Type}:{t.BaseType}:{t.IsNullable}"));
        var synonym = Assert.Single(catalog.Synonyms);
        Assert.Equal("RemoteOrders=[dbo].[Orders]", $"{synonym.Name}={synonym.BaseObjectName}");

        var tableType = await explorer.GetTypeAsync(database.ConnectionString, "dbo", "OrderIds");
        Assert.Equal("tableType", tableType!.Type);
        Assert.Equal(["OrderId int", "Note nvarchar(50)"], tableType.Columns.Select(c => $"{c.Name} {c.Type}"));
        Assert.Empty((await explorer.GetTypeAsync(database.ConnectionString, "dbo", "Email"))!.Columns);
        Assert.Null(await explorer.GetTypeAsync(database.ConnectionString, "dbo", "Orders"));

        foreach (var name in new[] { "PurgeOrders", "OrderCount", "GetOrders" })
            foreach (var action in new[] { "alter", "createOrAlter", "drop" })
            {
                var detail = (await explorer.GetObjectAsync(database.ConnectionString, "dbo", name))!;
                foreach (var batch in SqlBatchSplitter.Split(DatabaseObjectScripting.Build(detail, action)))
                    await database.ExecuteAsync(batch);
                if (action == "drop")
                {
                    Assert.Null(await explorer.GetObjectAsync(database.ConnectionString, "dbo", name));
                    await database.ExecuteAsync(detail.Definition!);
                }
            }
    }
}
