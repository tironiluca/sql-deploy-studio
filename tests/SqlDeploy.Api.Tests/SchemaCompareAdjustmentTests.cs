using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class SchemaCompareAdjustmentTests
{
    private static SchemaSnapshotObject Table(string name, string[] columns, string pk = "", string[]? foreignKeys = null, string[]? keys = null) =>
        new($"Table|dbo|{name}", "dbo", name, "Table", string.Join("\n", columns), "", columns.Select(c => new SchemaSnapshotColumn(c, $"[{c}] int NOT NULL")).ToArray(),
            keys ?? (pk.Length == 0 ? [] : [$"CONSTRAINT [{pk}] PRIMARY KEY CLUSTERED ([Id] ASC)"]), [], foreignKeys ?? [], []);
    private static Dictionary<string, SchemaSnapshotObject> Schema(params SchemaSnapshotObject[] tables) => tables.ToDictionary(t => t.Key, StringComparer.OrdinalIgnoreCase);

    [Theory]
    [InlineData("Source", "PK_Orders", "PK_Source", "Dev")]
    [InlineData("Destination", "PK_Orders", "PK_Destination", "Test")]
    public void BulkRenameChangesOnlyTheChosenSide(string side, string newName, string oldName, string label)
    {
        var source = Table("Orders", ["Id"], "PK_Source"); var destination = Table("Orders", ["Id"], "PK_Destination");
        var view = SchemaCompareService.BuildMatchingKeyRenameScript(Schema(source), Schema(destination), [source.Key], side, "Dev", "Test");
        Assert.Equal(side, view.TargetSide); Assert.Equal(label, view.TargetLabel);
        Assert.Equal(1, view.ObjectCount); Assert.Equal(1, view.ChangeCount);
        Assert.Contains($"EXEC sp_rename N'[dbo].[{oldName}]', N'{newName}', N'OBJECT';", view.Script);
        Assert.Contains("parent_object_id = OBJECT_ID(N'[dbo].[Orders]', N'U')", view.Script);
        Assert.Contains("ROLLBACK TRANSACTION", view.Script);
        Assert.Single(SqlBatchSplitter.Split(view.Script));
    }

    [Theory]
    [InlineData("Source", "PK_Source")]
    [InlineData("Destination", "PK_Destination")]
    public void BulkRenameUsesTheEditedProposalOnEitherSide(string side, string oldName)
    {
        var source = Table("Orders", ["Id"], "PK_Source"); var destination = Table("Orders", ["Id"], "PK_Destination");
        SchemaConstraintRenameProposal[] proposals = [new(source.Key, "PK_Source", "PK_Destination", " PK_Bob's]Orders ")];
        var view = SchemaCompareService.BuildMatchingKeyRenameScript(Schema(source), Schema(destination), [source.Key], side, "Dev", "Test", proposals);
        Assert.Contains($"EXEC sp_rename N'[dbo].[{oldName}]', N'PK_Bob''s]Orders', N'OBJECT';", view.Script);
    }

    [Fact]
    public void BulkRenameSkipsAConstraintThatAlreadyHasItsProposedName()
    {
        var source = Table("Orders", ["Id"], "PK_Orders"); var destination = Table("Orders", ["Id"], "PK_Destination");
        var view = SchemaCompareService.BuildMatchingKeyRenameScript(Schema(source), Schema(destination), [source.Key], "Source", "Dev", "Test");
        Assert.Equal(0, view.ChangeCount); Assert.Contains("already has this name", view.Script); Assert.DoesNotContain("EXEC sp_rename", view.Script);
    }

    [Theory]
    [InlineData("")]
    [InlineData("bad\nname")]
    public void BulkRenameValidatesEditedNames(string newName)
    {
        var source = Table("Orders", ["Id"], "PK_Source"); var destination = Table("Orders", ["Id"], "PK_Destination");
        Assert.Contains("not a valid constraint name", Assert.Throws<InvalidOperationException>(() => SchemaCompareService.BuildMatchingKeyRenameScript(
            Schema(source), Schema(destination), [source.Key], "Destination", "Dev", "Test", [new(source.Key, "PK_Source", "PK_Destination", newName)])).Message);
    }

    [Fact]
    public void BulkRenameRejectsStaleOrDuplicateProposals()
    {
        var source = Table("Orders", ["Id"], "PK_Source"); var destination = Table("Orders", ["Id"], "PK_Destination");
        SchemaConstraintRenameProposal proposal = new(source.Key, "PK_Source", "PK_Destination", "PK_Chosen");
        Assert.Contains("no longer matches", Assert.Throws<InvalidOperationException>(() => SchemaCompareService.BuildMatchingKeyRenameScript(
            Schema(source), Schema(destination), [source.Key], "Destination", "Dev", "Test", [proposal with { SourceName = "PK_Missing" }])).Message);
        Assert.Contains("more than one proposed name", Assert.Throws<InvalidOperationException>(() => SchemaCompareService.BuildMatchingKeyRenameScript(
            Schema(source), Schema(destination), [source.Key], "Destination", "Dev", "Test", [proposal, proposal])).Message);
    }

    [Fact]
    public void OnlyStructurallyIdenticalAndUnambiguousKeysAreMatched()
    {
        var source = Table("Orders", ["Id", "Other"], "PK_Source");
        var changed = Table("Orders", ["Id", "Other"], keys:["CONSTRAINT [PK_Destination] PRIMARY KEY CLUSTERED ([Other] ASC)"]);
        Assert.Empty(SchemaCompareService.FindMatchingConstraintRenames(source, changed));
        var duplicates = Table("Orders", ["Id"], keys:["CONSTRAINT [UQ_A] UNIQUE ([Id] ASC)", "CONSTRAINT [UQ_B] UNIQUE ([Id] ASC)"]);
        var destination = Table("Orders", ["Id"], keys:["CONSTRAINT [UQ_C] UNIQUE ([Id] ASC)"]);
        Assert.Empty(SchemaCompareService.FindMatchingConstraintRenames(duplicates, destination));
    }

    [Fact]
    public void BulkRenameHonorsSelectionAndRejectsCrossTableCollisions()
    {
        var a = Table("A", ["Id"], "PK_A_Old"); var b = Table("B", ["Id"], "PK_B_Old");
        var toA = Table("A", ["Id"], "PK_A"); var toB = Table("B", ["Id"], "PK_B");
        var view = SchemaCompareService.BuildMatchingKeyRenameScript(Schema(a, b), Schema(toA, toB), [a.Key, a.Key], "Source", "Dev", "Test");
        Assert.Equal(1, view.ChangeCount); Assert.DoesNotContain("PK_B_Old", view.Script);
        var collision = Table("Other", ["Id"], "PK_A");
        Assert.Contains("already used", Assert.Throws<InvalidOperationException>(() =>
            SchemaCompareService.BuildMatchingKeyRenameScript(Schema(a, collision), Schema(toA), [a.Key], "Source", "Dev", "Test")).Message);
    }

    [Fact]
    public void CompareReportsExplicitKeyRenamesEvenWhenNamesAreIgnored()
    {
        var source = Table("Orders", ["Id"], "PK__Orders__AAAAAAAA"); var destination = Table("Orders", ["Id"], "PK__Orders__BBBBBBBB");
        var overrides = new SchemaCompareService.ConstraintNameOverrides([(source.Key, "PK__Orders__AAAAAAAA"), (source.Key, "PK__Orders__BBBBBBBB")]);
        var view = Assert.Single(SchemaCompareService.Compare(Schema(source), Schema(destination), null, overrides));
        Assert.Single(view.RenameMismatches!);
    }

    [Fact]
    public void DefaultConstraintsAreMatchedByColumnAndExpression()
    {
        var source = Table("Orders", ["Id"]) with { Columns = [new("Id", "[Id] int NOT NULL DEFAULT ((0))", "DF_Source")] };
        var destination = source with { Columns = [new("Id", "[Id] int NOT NULL DEFAULT ((0))", "DF_Destination")] };
        Assert.Equal("DEFAULT", Assert.Single(SchemaCompareService.FindMatchingConstraintRenames(source, destination)).Kind);
        Assert.Empty(SchemaCompareService.FindMatchingConstraintRenames(source, destination with { Columns = [new("Id", "[Id] int NOT NULL DEFAULT ((1))", "DF_Destination")] }));
        Assert.Contains("N'D')", SchemaCompareService.BuildMatchingKeyRenameScript(Schema(source), Schema(destination), [source.Key], "Source", "Dev", "Test").Script);
    }

    [Theory]
    [InlineData("Source", "(1, N'Code'), (2, N'Id')")]
    [InlineData("Destination", "(1, N'Id'), (2, N'Code')")]
    public void ReorderUsesTheOtherSidesOrderAndRuntimeTargetDefinitions(string side, string desired)
    {
        var source = Table("Orders", ["Id", "Code"], "PK_Source"); var destination = Table("Orders", ["Code", "Id"], "PK_Destination");
        var mismatch = SchemaCompareService.FindColumnOrderMismatch(source, destination)!;
        Assert.True(mismatch.CanReorder);
        var view = SchemaCompareService.BuildColumnOrderScript(Schema(source), Schema(destination), [source.Key], side, "Dev", "Test");
        Assert.Equal(1, view.ObjectCount); Assert.Contains(desired, view.Script);
        Assert.Contains("TABLOCKX, HOLDLOCK", view.Script); Assert.Contains("@rows <> @copied", view.Script);
        Assert.Contains("ROLLBACK TRANSACTION", view.Script); Assert.Contains("sys.default_constraints", view.Script);
        Assert.Contains("fk.referenced_object_id = @id", view.Script); Assert.Contains("ix.is_included_column = 1", view.Script);
        Assert.Contains("DBCC CHECKIDENT", view.Script); Assert.Contains("IDENTITY_INSERT", view.Script);
        Assert.Contains("sys.database_permissions", view.Script); Assert.Contains("sys.extended_properties", view.Script);
        Assert.DoesNotContain("PK_Source", view.Script); Assert.DoesNotContain("PK_Destination", view.Script);
        Assert.Single(SqlBatchSplitter.Split(view.Script));
    }

    [Fact]
    public void MissingColumnsLegacySnapshotsAndAlreadyMatchingOrdersAreNotRebuilt()
    {
        var source = Table("Orders", ["Id", "Code"]); var destination = Table("Orders", ["Id"]);
        Assert.False(SchemaCompareService.FindColumnOrderMismatch(source, destination)!.CanReorder);
        Assert.Contains("same columns", Assert.Throws<InvalidOperationException>(() => SchemaCompareService.BuildColumnOrderScript(
            Schema(source), Schema(destination), [source.Key], "Source", "Dev", "Test")).Message);
        Assert.Null(SchemaCompareService.FindColumnOrderMismatch(source, source));
        Assert.Null(SchemaCompareService.FindColumnOrderMismatch(source, destination with { Columns = null }));
        Assert.Null(SchemaCompareService.FindColumnOrderMismatch(source, null));
    }

    [Fact]
    public void AdjustmentsRejectInvalidDirectionSelectionAndEscapeNames()
    {
        var source = Table("Bob's]Orders", ["Id", "Bob's]Code"]); var destination = Table("Bob's]Orders", ["Bob's]Code", "Id"]);
        Assert.Throws<InvalidOperationException>(() => SchemaCompareService.BuildColumnOrderScript(Schema(source), Schema(destination), [source.Key], "Both", "A", "B"));
        Assert.Throws<InvalidOperationException>(() => SchemaCompareService.BuildColumnOrderScript(Schema(source), Schema(destination), [], "Source", "A", "B"));
        Assert.Throws<InvalidOperationException>(() => SchemaCompareService.BuildColumnOrderScript(Schema(source), Schema(destination), ["Missing"], "Source", "A", "B"));
        var view = SchemaCompareService.BuildColumnOrderScript(Schema(source), Schema(destination), [source.Key], "Source", "Dev\nDROP TABLE x", "Test");
        Assert.Contains("@table sysname = N'Bob''s]Orders'", view.Script); Assert.Contains("(1, N'Bob''s]Code')", view.Script);
        Assert.DoesNotContain("\nDROP TABLE x", view.Script);
    }
}
