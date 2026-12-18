using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class SchemaMigrationDraftTests
{
    private static readonly DateTime Now = new(2026, 10, 15, 9, 30, 0, DateTimeKind.Utc);

    private static SchemaSnapshotObject Table(string name, params string[] columns)
    {
        var defs = columns.Select(c => new SchemaSnapshotColumn(c.Split(' ')[0].Trim('[', ']'), c)).ToArray();
        var create = $"CREATE TABLE [dbo].[{name}] (\n  {string.Join(",\n  ", columns)}\n);";
        return new($"Table|dbo|{name}", "dbo", name, "Table", create, create, defs, [], [], [], []);
    }

    private static SchemaSnapshotObject View(string name, string body)
    {
        var create = $"CREATE VIEW [dbo].[{name}] AS {body}";
        return new($"View|dbo|{name}", "dbo", name, "View", create, create);
    }

    private static Dictionary<string, SchemaSnapshotObject> Schema(params SchemaSnapshotObject[] objects) => objects.ToDictionary(o => o.Key, StringComparer.OrdinalIgnoreCase);

    private static SchemaMigrationDraftView Build(Dictionary<string, SchemaSnapshotObject> source, Dictionary<string, SchemaSnapshotObject> destination,
        string[]? keys = null, bool includeDrops = false, string? version = null, string? name = null)
        => SchemaMigrationDraftBuilder.Build(source, destination, keys, includeDrops, null, null, "Dev", "Prod", "CORP\\alice", Now, version, name);

    [Fact]
    public void ANewObjectBecomesACreateInUpAndADropInDown()
    {
        var draft = Build(Schema(Table("Orders", "[Id] int NOT NULL")), Schema());

        Assert.Equal("20261015093000_schema_sync.sql", draft.FileName);
        Assert.Equal("20261015093000", draft.Version);
        Assert.Equal(1, draft.ObjectCount);
        using var folder = new TempFolder();
        folder.Write(draft.FileName, draft.Content);
        var migration = Assert.Single(new MigrationParser().Load(folder.Migrations));
        Assert.Equal("20261015093000", migration.Version);
        Assert.Contains("CREATE TABLE [dbo].[Orders]", migration.UpSql);
        Assert.DoesNotContain("DROP TABLE", migration.UpSql);
        Assert.Contains("DROP TABLE", migration.DownSql);
        Assert.Contains("[Orders]", migration.DownSql);
        Assert.Contains(draft.Warnings, w => w.Contains("Down restores structure only"));
    }

    [Fact]
    public void ADifferingViewIsAlteredInUpAndPutBackInDown()
    {
        var source = Schema(View("Totals", "SELECT 2 AS N"));
        var destination = Schema(View("Totals", "SELECT 1 AS N"));

        var draft = Build(source, destination);

        using var folder = new TempFolder();
        folder.Write(draft.FileName, draft.Content);
        var migration = Assert.Single(new MigrationParser().Load(folder.Migrations));
        Assert.Contains("SELECT 2 AS N", migration.UpSql);
        Assert.Contains("SELECT 1 AS N", migration.DownSql);
        Assert.DoesNotContain("SELECT 1 AS N", migration.UpSql);
    }

    [Fact]
    public void ObjectsOnlyInTheDestinationAreLeftAloneUnlessDropsAreOn()
    {
        var source = Schema(Table("Keep", "[Id] int"));
        var destination = Schema(Table("Keep", "[Id] int"), Table("Legacy", "[Id] int"));

        var withoutDrops = Build(source, destination);
        Assert.Equal(0, withoutDrops.ObjectCount);
        Assert.Contains(withoutDrops.Warnings, w => w.Contains("nothing to migrate"));

        var withDrops = Build(source, destination, includeDrops: true);
        Assert.Equal(1, withDrops.ObjectCount);
        using var folder = new TempFolder();
        folder.Write(withDrops.FileName, withDrops.Content);
        var migration = Assert.Single(new MigrationParser().Load(folder.Migrations));
        Assert.Contains("DROP TABLE", migration.UpSql);
        // Down puts the dropped table back.
        Assert.Contains("CREATE TABLE [dbo].[Legacy]", migration.DownSql);
    }

    [Fact]
    public void OnlyTheSelectedObjectsAreIncludedOnBothSides()
    {
        var source = Schema(Table("A", "[Id] int"), Table("B", "[Id] int"));
        var draft = Build(source, Schema(), keys: ["Table|dbo|A"]);
        Assert.Equal(1, draft.ObjectCount);
        Assert.Contains("[A]", draft.Content);
        Assert.DoesNotContain("[B]", draft.Content);
    }

    [Fact]
    public void ReviewOnlyStepsAreReportedBecauseTheyWillNotRun()
    {
        var source = Schema(Table("Orders", "[Id] int NOT NULL", "[Total] decimal(18,2) NOT NULL"));
        var destination = Schema(Table("Orders", "[Id] int NOT NULL", "[Total] decimal(10,2) NOT NULL"));

        var draft = Build(source, destination);

        Assert.Contains(draft.Warnings, w => w.Contains("only comments for you to review"));
        Assert.Contains(draft.Warnings, w => w.Contains("Down script are comments only"));
    }

    [Theory]
    [InlineData("0042", null, "0042_schema_sync.sql")]
    [InlineData("1.2-beta", "Add Orders & Lines!", "1.2-beta_add_orders_lines.sql")]
    [InlineData(null, "  ", "20261015093000_schema_sync.sql")]
    public void VersionAndNameBecomeTheFileName(string? version, string? name, string expected)
        => Assert.Equal(expected, Build(Schema(Table("A", "[Id] int")), Schema(), version: version, name: name).FileName);

    [Theory]
    [InlineData("0001_x")]
    [InlineData("../evil")]
    [InlineData("a b")]
    public void AVersionThatCouldBreakTheFileNameOrVersionRuleIsRejected(string version)
        => Assert.Throws<ArgumentException>(() => Build(Schema(Table("A", "[Id] int")), Schema(), version: version));

    [Fact]
    public void ALongNameIsTruncated() => Assert.True(SchemaMigrationDraftBuilder.Slug(new string('x', 200)).Length <= 60);
}
