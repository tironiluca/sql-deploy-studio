using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class SchemaCompareUpdateRenameTests
{
    private static SchemaSnapshotObject Table(string name = "Orders", string[]? keys = null, string[]? checks = null,
        string[]? foreignKeys = null, SchemaSnapshotColumn[]? columns = null)
    {
        var parts = new SchemaCompareService.TableParts((columns ?? [new("Id", "[Id] int NOT NULL")]).ToList(),
            (keys ?? []).ToList(), (checks ?? []).ToList(), (foreignKeys ?? []).ToList(), []);
        return new($"Table|dbo|{name}", "dbo", name, "Table", SchemaCompareService.TableDefinition("dbo", name, parts),
            SchemaCompareService.TableCreateScript("dbo", name, parts), parts.Columns, parts.Keys, parts.Checks, parts.ForeignKeys, parts.Indexes);
    }

    private static Dictionary<string, SchemaSnapshotObject> Schema(params SchemaSnapshotObject[] tables) =>
        tables.ToDictionary(table => table.Key, StringComparer.OrdinalIgnoreCase);

    [Theory]
    [InlineData("PRIMARY KEY", "PRIMARY KEY CLUSTERED ([Id] ASC)", "PK")]
    [InlineData("UNIQUE", "UNIQUE NONCLUSTERED ([Id] ASC)", "UQ")]
    [InlineData("CHECK", "CHECK ([Id]>(0))", "C")]
    [InlineData("FOREIGN KEY", "FOREIGN KEY ([Id]) REFERENCES [dbo].[Parent] ([Id]) ON DELETE NO ACTION ON UPDATE NO ACTION", "F")]
    public void UpdateRenamesMatchingConstraintsToSourceNames(string kind, string body, string objectType)
    {
        SchemaSnapshotObject WithConstraint(string name) => kind switch
        {
            "CHECK" => Table(checks: [$"CONSTRAINT [{name}] {body}"]),
            "FOREIGN KEY" => Table(foreignKeys: [$"CONSTRAINT [{name}] {body}"]),
            _ => Table(keys: [$"CONSTRAINT [{name}] {body}"])
        };
        var source = Schema(WithConstraint("SourceName")); var destination = Schema(WithConstraint("DestinationName"));
        foreach (var includeDrops in new[] { false, true })
        {
            var script = SchemaCompareService.BuildUpdateScript(source, destination, null, includeDrops, null);
            Assert.Contains("EXEC sp_rename N'[dbo].[DestinationName]', N'SourceName', N'OBJECT';", script);
            Assert.Contains($"IF OBJECT_ID(N'[dbo].[DestinationName]', N'{objectType}') IS NOT NULL", script);
            Assert.Contains("parent_object_id = OBJECT_ID(N'[dbo].[Orders]', N'U')", script);
            Assert.Contains("IF OBJECT_ID(N'[dbo].[SourceName]') IS NOT NULL", script);
            Assert.DoesNotContain("DROP CONSTRAINT", script);
            Assert.DoesNotContain("ADD CONSTRAINT", script);
            new TSql160Parser(true).Parse(new StringReader(script), out var errors);
            Assert.Empty(errors);
        }
    }

    [Fact]
    public void DefaultRenamePreservesExpressionsAndDoesNotSuggestAnAlterColumn()
    {
        const string expression = "(N'CONSTRAINT [DF_Destination] DEFAULT (keep me)')";
        SchemaSnapshotObject WithDefault(string name) => Table(columns:
            [new("Id", $"[Id] nvarchar(100) NOT NULL CONSTRAINT [{name}] DEFAULT {expression}", name)]);
        var script = SchemaCompareService.BuildUpdateScript(Schema(WithDefault("DF_Source")), Schema(WithDefault("DF_Destination")), null, false, null);
        Assert.Contains("EXEC sp_rename N'[dbo].[DF_Destination]', N'DF_Source', N'OBJECT';", script);
        Assert.DoesNotContain("ALTER COLUMN", script);
        Assert.Equal($"[Id] nvarchar(100) NOT NULL CONSTRAINT [DF_Source] DEFAULT {expression}",
            SchemaCompareSql.RenameColumnDefaultConstraint(WithDefault("DF_Destination").Columns![0].Definition, "DF_Source"));
    }

    [Fact]
    public void RenamesEscapeNamesAndKeepOtherColumnChangesForReview()
    {
        var source = Table(keys: ["CONSTRAINT [PK_Bob's]]Orders] PRIMARY KEY CLUSTERED ([Id] ASC)"], columns: [new("Id", "[Id] bigint NOT NULL")]);
        var destination = Table(keys: ["CONSTRAINT [PK_Old's]]Orders] PRIMARY KEY CLUSTERED ([Id] ASC)"]);
        var script = SchemaCompareService.BuildUpdateScript(Schema(source), Schema(destination), null, false, null);
        Assert.Contains("EXEC sp_rename N'[dbo].[PK_Old''s]]Orders]', N'PK_Bob''s]Orders', N'OBJECT';", script);
        Assert.Contains("-- Review data and dependencies before applying: ALTER TABLE [dbo].[Orders] ALTER COLUMN [Id] bigint NOT NULL;", script);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IgnoredPairsAreNotRenamedEvenWhenOtherChangesRemain(bool ignoreBoth)
    {
        var source = Table(keys: ["CONSTRAINT [PK_Source] PRIMARY KEY ([Id] ASC)"], columns: [new("Id", "[Id] bigint NOT NULL")]);
        var destination = Table(keys: ["CONSTRAINT [PK_Destination] PRIMARY KEY ([Id] ASC)"]);
        var entries = new List<(string, string)> { (source.Key, "PK_Source") };
        if (ignoreBoth) entries.Add((source.Key, "PK_Destination"));
        var script = SchemaCompareService.BuildUpdateScript(Schema(source), Schema(destination), null, false, null, new(entries));
        Assert.Equal(!ignoreBoth, script.Contains("EXEC sp_rename"));
        Assert.Contains("ALTER COLUMN", script);
    }

    [Fact]
    public void StructuralDifferencesAndAmbiguousConstraintsAreNotRenamedDespiteIgnoreOptions()
    {
        var source = Table(checks: ["CONSTRAINT [CK_Source] CHECK ([Id]>(0))"]);
        var destination = Table(checks: ["CONSTRAINT [CK_Destination] CHECK NOT TRUSTED ([Id]>(0))"]);
        var options = new SchemaCompareOptions(true, true, true, true, "dbo", true, IgnoreWithNocheckOnCheckConstraints: true);
        Assert.DoesNotContain("EXEC sp_rename", SchemaCompareService.BuildUpdateScript(Schema(source), Schema(destination), null, false, options));
        source = Table(keys: ["CONSTRAINT [UQ_SourceA] UNIQUE ([Id] ASC)", "CONSTRAINT [UQ_SourceB] UNIQUE ([Id] ASC)"]);
        destination = Table(keys: ["CONSTRAINT [UQ_Destination] UNIQUE ([Id] ASC)"]);
        Assert.DoesNotContain("EXEC sp_rename", SchemaCompareService.BuildUpdateScript(Schema(source), Schema(destination), null, false, null));
        source = Table(columns: [new("Id", "[Id] int NOT NULL CONSTRAINT [DF_Source] DEFAULT ((0))", "DF_Source")]);
        destination = Table(columns: [new("Id", "[Id] int NOT NULL CONSTRAINT [DF_Destination] DEFAULT ((1))", "DF_Destination")]);
        Assert.DoesNotContain("EXEC sp_rename", SchemaCompareService.BuildUpdateScript(Schema(source), Schema(destination), null, false, null));
    }

    [Fact]
    public void SelectionAndLegacySnapshotsDoNotAddUnrequestedRenames()
    {
        var source = Table(keys: ["CONSTRAINT [PK_Source] PRIMARY KEY ([Id] ASC)"]);
        var destination = Table(keys: ["CONSTRAINT [PK_Destination] PRIMARY KEY ([Id] ASC)"]);
        Assert.DoesNotContain("EXEC sp_rename", SchemaCompareService.BuildUpdateScript(Schema(source), Schema(destination), [], false, null));
        Assert.DoesNotContain("EXEC sp_rename", SchemaCompareService.BuildUpdateScript(Schema(source with { Keys = null }), Schema(destination), null, false, null));
        Assert.DoesNotContain("EXEC sp_rename", SchemaCompareService.BuildUpdateScript(Schema(source), Schema(source), null, false, null));
    }

    [Fact]
    public void ForeignKeyDropsUseTheNameAfterRenaming()
    {
        const string body = "FOREIGN KEY ([Id]) REFERENCES [dbo].[Parent] ([Id])";
        var source = Table(foreignKeys: [$"CONSTRAINT [FK_Source] {body}"]);
        var destination = Table(foreignKeys: [$"CONSTRAINT [FK_Destination] {body}"]);
        var script = SchemaCompareService.BuildUpdateScript(Schema(source), Schema(destination, Table("Parent")), null, true, null);
        Assert.Contains("ALTER TABLE [dbo].[Orders] DROP CONSTRAINT [FK_Source];", script);
        Assert.DoesNotContain("DROP CONSTRAINT [FK_Destination]", script);
    }

    [Fact]
    public void MigrationRenamesAreReversedInDown()
    {
        var source = Table(keys: ["CONSTRAINT [PK_Source] PRIMARY KEY ([Id] ASC)"]);
        var destination = Table(keys: ["CONSTRAINT [PK_Destination] PRIMARY KEY ([Id] ASC)"]);
        var draft = SchemaMigrationDraftBuilder.Build(Schema(source), Schema(destination), [source.Key], false, null, null,
            "Dev", "Prod", "test", new DateTime(2026, 10, 21), null, null);
        var blocks = draft.Content.Split("-- +migrate Down");
        Assert.Contains("EXEC sp_rename N'[dbo].[PK_Destination]', N'PK_Source', N'OBJECT';", blocks[0]);
        Assert.Contains("EXEC sp_rename N'[dbo].[PK_Source]', N'PK_Destination', N'OBJECT';", blocks[1]);
    }
}
