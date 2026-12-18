using Microsoft.SqlServer.TransactSql.ScriptDom;
using System.Text.RegularExpressions;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class SchemaCompareTableChangesTests
{
    private static SchemaSnapshotObject Table(SchemaSnapshotColumn[]? columns = null, string[]? checks = null, string[]? foreignKeys = null)
    {
        var parts = new SchemaCompareService.TableParts((columns ?? [new("Id", "[Id] int NOT NULL"), new("Type", "[Type] nvarchar(20) NULL")]).ToList(),
            [], (checks ?? []).ToList(), (foreignKeys ?? []).ToList(), []);
        return new("Table|dbo|QC_PAR", "dbo", "QC_PAR", "Table", SchemaCompareService.TableDefinition("dbo", "QC_PAR", parts),
            SchemaCompareService.TableCreateScript("dbo", "QC_PAR", parts), parts.Columns, parts.Keys, parts.Checks, parts.ForeignKeys, parts.Indexes);
    }
    private static Dictionary<string, SchemaSnapshotObject> Schema(SchemaSnapshotObject table) => new() { [table.Key] = table };
    private static string Update(SchemaSnapshotObject source, SchemaSnapshotObject destination, bool drops = false, SchemaCompareOptions? options = null)
    {
        var script = SchemaCompareService.BuildUpdateScript(Schema(source), Schema(destination), null, drops, options);
        new TSql160Parser(true).Parse(new StringReader(script), out var errors);
        Assert.Empty(errors);
        foreach (Match batch in Regex.Matches(script, @"EXEC sys\.sp_executesql N'((?:[^']|'')*)';"))
        {
            new TSql160Parser(true).Parse(new StringReader(batch.Groups[1].Value.Replace("''", "'")), out errors);
            Assert.Empty(errors);
        }
        return script;
    }
    private static readonly SchemaCompareOptions Options = new(false, true, false, true, "dbo", false, IgnoreCheckConstraintValueOrder: true);

    [Theory]
    [InlineData("TRG_RECIEVED_DATE", "datetime", "(getutcdate())")]
    [InlineData("IS_ACTIVE", "bit", "((1))")]
    [InlineData("CREATED_AT_UTC", "datetime2(0)", "(sysutcdatetime())")]
    public void MissingDefaultsOnExistingColumnsUseExecutableAddConstraint(string name, string type, string expression)
    {
        var definition = $"[{name}] {type} NOT NULL";
        var source = Table([new(name, $"{definition} CONSTRAINT [DF_{name}] DEFAULT {expression}")]);
        var destination = Table([new(name, definition)]);
        var script = Update(source, destination);

        Assert.Contains($"\nALTER TABLE [dbo].[QC_PAR] ADD CONSTRAINT [DF_{name}] DEFAULT {expression} FOR [{name}];", script);
        Assert.DoesNotContain("ALTER COLUMN", script);
    }

    [Fact]
    public void DefaultUpdatesKeepLiteralsAndSeparateTheColumnDefinitionForReview()
    {
        const string definition = "[Type] nvarchar(40) NOT NULL";
        const string expression = "(N' CONSTRAINT [x] DEFAULT (''keep me'')')";
        var source = Table([new("Type", $"{definition} CONSTRAINT [Bob's DEFAULT name]]x] DEFAULT {expression}")]);
        var destination = Table([new("Type", "[Type] nvarchar(20) NULL DEFAULT (N'old')")]);
        var script = Update(source, destination);

        Assert.Contains($"-- Review data and dependencies before applying: ALTER TABLE [dbo].[QC_PAR] ALTER COLUMN {definition};", script);
        Assert.Contains("FROM sys.default_constraints", script);
        Assert.Contains("QUOTENAME(@defaultName)", script);
        Assert.Contains($"ADD CONSTRAINT [Bob's DEFAULT name]]x] DEFAULT {expression} FOR [Type];", script.Replace("''", "'"));
    }

    [Fact]
    public void ScreenshotCaseScriptsExtraComputedColumnAndTrustWithoutReplacingEquivalentCheck()
    {
        var source = Table(checks: ["CONSTRAINT [CH_QCP_DISPLAY_TYPE] CHECK ([Type]='image' OR [Type]='bool' OR [Type]='text')"],
            foreignKeys: ["CONSTRAINT [FK_QCP_QCD] FOREIGN KEY ([Id]) REFERENCES [dbo].[QCD] ([Id])"]);
        var destination = Table([.. source.Columns!, new("QCP_TYPE", "[QCP_TYPE] AS (CASE [Type] WHEN 'bool' THEN 'numeric' WHEN 'text' THEN 'text' END)")],
            ["CONSTRAINT [CH_QCP_DISPLAY_TYPE] CHECK NOT TRUSTED ([Type]='text' OR [Type]='bool' OR [Type]='image')"],
            ["CONSTRAINT [FK_QCP_QCD] FOREIGN KEY NOT TRUSTED ([Id]) REFERENCES [dbo].[QCD] ([Id])"]);
        var compared = Assert.Single(SchemaCompareService.Compare(Schema(source), Schema(destination), Options));
        Assert.Equal("Different", compared.Status);
        Assert.False(compared.ColumnOrderMismatch!.CanReorder);
        Assert.Contains("Destination only: [QCP_TYPE]", compared.ColumnOrderMismatch.Reason);
        var script = Update(source, destination, true, Options);
        Assert.Contains("DROP COLUMN [QCP_TYPE];", script);
        Assert.Contains("is_computed = 1", script);
        Assert.Contains("WITH CHECK CHECK CONSTRAINT [CH_QCP_DISPLAY_TYPE]", script);
        Assert.Contains("WITH CHECK CHECK CONSTRAINT [FK_QCP_QCD]", script);
        Assert.DoesNotContain("DROP CONSTRAINT", script);
        Assert.DoesNotContain("ALTER COLUMN", script);
        Assert.DoesNotContain("DROP COLUMN", Update(source, destination, false, Options));
        var ignoredTrust = Options with { IgnoreWithNocheckOnCheckConstraints = true, IgnoreWithNocheckOnForeignKeys = true };
        Assert.DoesNotContain("CHECK CONSTRAINT", Update(source, destination, false, ignoredTrust));
    }

    [Theory]
    [InlineData("[Value] AS (CASE WHEN [Id]>0 THEN ' NOT NULL IDENTITY(1,1)' END)")]
    [InlineData("[Value] AS ([Id]*2) PERSISTED NOT NULL")]
    public void MissingComputedColumnsUseAddAndDoNotTreatExpressionsAsColumnMetadata(string definition)
    {
        var destination = Table(); var source = Table([new("Value", definition), .. destination.Columns!]);
        Assert.Contains($"\nALTER TABLE [dbo].[QC_PAR] ADD {definition};", Update(source, destination));
    }

    [Fact]
    public void ChangedComputedExpressionsUseTransactionalDropAddAndReverseInDown()
    {
        var source = Table([new("Id", "[Id] int NOT NULL"), new("Value", "[Value] AS ([Id]*2) PERSISTED")]);
        var destination = Table([new("Id", "[Id] int NOT NULL"), new("Value", "[Value] AS ([Id]+1)")]);
        var script = Update(source, destination);
        Assert.Contains("BEGIN TRANSACTION", script); Assert.Contains("ROLLBACK TRANSACTION", script);
        Assert.Contains("DROP COLUMN [Value]", script); Assert.Contains("ADD [Value] AS ([Id]*2) PERSISTED", script);
        Assert.DoesNotContain("ALTER COLUMN", script);
        var draft = SchemaMigrationDraftBuilder.Build(Schema(source), Schema(destination), [source.Key], false, Options, null, "Dev", "QA", "test", DateTime.UtcNow, null, null);
        var blocks = draft.Content.Split("-- +migrate Down");
        Assert.Contains("ADD [Value] AS ([Id]*2) PERSISTED", blocks[0]);
        Assert.Contains("ADD [Value] AS ([Id]+1)", blocks[1]);
        Assert.DoesNotContain(draft.Warnings, warning => warning.Contains("comments"));
    }

    [Fact]
    public void DownDoesNotReaddAnExtraComputedColumnThatUpRetained()
    {
        var source = Table();
        var destination = Table([.. source.Columns!, new("Extra", "[Extra] AS ([Id]*2)")]);
        foreach (var drops in new[] { false, true })
        {
            var draft = SchemaMigrationDraftBuilder.Build(Schema(source), Schema(destination), [source.Key], drops, Options, null, "Dev", "QA", "test", DateTime.UtcNow, null, null);
            var blocks = draft.Content.Split("-- +migrate Down");
            Assert.Equal(drops, blocks[0].Contains("DROP COLUMN [Extra]"));
            Assert.Equal(drops, blocks[1].Contains("ADD [Extra] AS ([Id]*2)"));
        }
    }

    [Fact]
    public void StoredComputedConversionsAndDependenciesOnDeferredColumnsRequireReview()
    {
        var destination = Table([new("Id", "[Id] int NOT NULL"), new("Value", "[Value] int NULL")]);
        var script = Update(Table([new("Id", "[Id] int NOT NULL"), new("Value", "[Value] AS ([Id]*2)")]), destination);
        Assert.Contains("-- Review data migration", script); Assert.DoesNotContain("ALTER COLUMN", script); Assert.DoesNotContain("DROP COLUMN", script);
        var source = Table([new("Required", "[Required] int NOT NULL"), new("Value", "[Value] AS ([Required]*2)")], ["CONSTRAINT [CK_Value] CHECK ([Value]>0)"]);
        script = Update(source, Table([]));
        Assert.Contains("-- Review data migration before adding: ALTER TABLE [dbo].[QC_PAR] ADD [Value]", script);
        Assert.Contains("-- Review column changes before applying this CHECK constraint.", script);
    }

    [Fact]
    public void IdentityChangesWithADifferentSeedOrDependentIndexStayInReview()
    {
        var current = Table([new("Id", "[Id] int IDENTITY(1,1) NOT NULL")]);
        var wider = Table([new("Id", "[Id] bigint IDENTITY(1,1) NOT NULL")]);
        var seedChanged = Table([new("Id", "[Id] bigint IDENTITY(2,1) NOT NULL")]);
        var script = Update(seedChanged, current);
        Assert.Contains("-- Review the identity column change in a dedicated migration.", script);
        Assert.DoesNotContain("ALTER COLUMN", script);

        script = Update(wider, current with { Indexes = ["NONCLUSTERED INDEX [IX_Id] ([Id] ASC)"] });
        Assert.Contains("-- ALTER TABLE [dbo].[QC_PAR] ALTER COLUMN [Id] bigint NOT NULL;", script);
        Assert.DoesNotContain("BEGIN TRANSACTION", script);

        script = Update(current, wider);
        Assert.Contains("-- ALTER TABLE [dbo].[QC_PAR] ALTER COLUMN [Id] int NOT NULL;", script);
        Assert.DoesNotContain("BEGIN TRANSACTION", script);
    }

    [Theory]
    [InlineData("CHECK ([Id]>0)", "CHECK NOT TRUSTED ([Id]>0)", "WITH CHECK CHECK")]
    [InlineData("CHECK NOT TRUSTED ([Id]>0)", "CHECK ([Id]>0)", "WITH NOCHECK CHECK")]
    [InlineData("CHECK NOT TRUSTED DISABLED ([Id]>0)", "CHECK ([Id]>0)", "NOCHECK")]
    [InlineData("FOREIGN KEY ([Id]) REFERENCES [dbo].[Parent] ([Id])", "FOREIGN KEY NOT TRUSTED ([Id]) REFERENCES [dbo].[Parent] ([Id])", "WITH CHECK CHECK")]
    [InlineData("FOREIGN KEY NOT TRUSTED ([Id]) REFERENCES [dbo].[Parent] ([Id])", "FOREIGN KEY ([Id]) REFERENCES [dbo].[Parent] ([Id])", "WITH NOCHECK CHECK")]
    public void ConstraintStateChangesDoNotDropAndRecreateTheConstraint(string sourceBody, string destinationBody, string action)
    {
        SchemaSnapshotObject With(string body) => body.StartsWith("CHECK") ? Table(checks: [$"CONSTRAINT [Bob's]]constraint] {body}"])
            : Table(foreignKeys: [$"CONSTRAINT [Bob's]]constraint] {body}"]);
        var script = Update(With(sourceBody), With(destinationBody));
        Assert.Contains($"{action} CONSTRAINT [Bob's]]constraint]", script.Replace("''", "'"));
        Assert.DoesNotContain("DROP CONSTRAINT", script); Assert.DoesNotContain("ADD CONSTRAINT", script);
    }

    [Fact]
    public void ChangedCheckDefinitionsAreReplacedAtomicallyAndRespectIgnoredTrust()
    {
        var source = Table(checks: ["CONSTRAINT [CK_Type] CHECK NOT TRUSTED ([Type]='text' OR [Type]='bool')"]);
        var destination = Table(checks: ["CONSTRAINT [CK_Type] CHECK ([Type]='text')"]);
        var script = Update(source, destination);
        Assert.Contains("DROP CONSTRAINT [CK_Type]", script);
        Assert.Contains("WITH NOCHECK ADD CONSTRAINT [CK_Type] CHECK", script);
        Assert.Contains("ROLLBACK TRANSACTION", script);
        Assert.DoesNotContain("WITH NOCHECK ADD", Update(source, destination, options: Options with { IgnoreWithNocheckOnCheckConstraints = true }));
    }

    [Fact]
    public void TrustChangesUseTheRealDestinationNameForAnIgnoredNamePair()
    {
        var source = Table(checks: ["CONSTRAINT [CK_Source] CHECK ([Type]='bool' OR [Type]='text')"]);
        var destination = Table(checks: ["CONSTRAINT [CK_Destination] CHECK NOT TRUSTED ([Type]='text' OR [Type]='bool')"]);
        var overrides = new SchemaCompareService.ConstraintNameOverrides([(source.Key, "CK_Source"), (source.Key, "CK_Destination")]);
        var script = SchemaCompareService.BuildUpdateScript(Schema(source), Schema(destination), null, false, Options, overrides);
        Assert.Contains("WITH CHECK CHECK CONSTRAINT [CK_Destination]", script);
        Assert.DoesNotContain("sp_rename", script); Assert.DoesNotContain("ADD CONSTRAINT", script);
        Assert.DoesNotContain("<ignored name>", script);
    }

    [Fact]
    public void NewTablesTranslateTrustAndDisabledMarkersToValidSqlAndPreserveReplication()
    {
        var source = Table(checks: ["CONSTRAINT [CK_Id] CHECK NOT TRUSTED DISABLED NOT FOR REPLICATION ([Id]>0)"],
            foreignKeys: ["CONSTRAINT [FK_Id] FOREIGN KEY NOT TRUSTED DISABLED ([Id]) REFERENCES [dbo].[Parent] ([Id]) NOT FOR REPLICATION"]);
        var script = SchemaCompareService.BuildUpdateScript(Schema(source), new Dictionary<string, SchemaSnapshotObject>(), null, false, null);
        Assert.Contains("WITH NOCHECK ADD CONSTRAINT [CK_Id] CHECK NOT FOR REPLICATION", script);
        Assert.Contains("WITH NOCHECK ADD CONSTRAINT [FK_Id] FOREIGN KEY", script);
        Assert.Contains("NOCHECK CONSTRAINT [CK_Id]", script); Assert.Contains("NOCHECK CONSTRAINT [FK_Id]", script);
        Assert.DoesNotContain("NOT TRUSTED", script); Assert.DoesNotContain("DISABLED", script);
        new TSql160Parser(true).Parse(new StringReader(script), out var errors); Assert.Empty(errors);
        new TSql160Parser(true).Parse(new StringReader(source.CreateScript), out errors); Assert.Empty(errors);
    }
}
