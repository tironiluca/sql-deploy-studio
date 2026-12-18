using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class SchemaCompareOptionsTests
{
    private static readonly SchemaCompareOptions Strict = new(false, false, false, false, "dbo", false);
    private static readonly SchemaCompareOptions IgnoreMetadata = Strict with
    {
        IgnoreIdentifierDelimiters = true, IgnoreColumnCollation = true,
        IgnoreWithNocheckOnCheckConstraints = true, IgnoreWithNocheckOnForeignKeys = true
    };

    [Theory]
    [InlineData("Collation", "[Name] nvarchar(40) COLLATE [Latin1_General_CI_AS] NULL", "[Name] nvarchar(40) NULL")]
    [InlineData("Collation", "[Bob's Name] nvarchar(40) collate Latin1_General_CI_AS NULL", "[Bob's Name] nvarchar(40) NULL")]
    [InlineData("Check", "CONSTRAINT [CK_Qty] CHECK NOT TRUSTED ([Qty]>(0))", "CONSTRAINT [CK_Qty] CHECK ([Qty]>(0))")]
    [InlineData("Check", "CONSTRAINT [CK_Qty] check not trusted ([Qty]>(0))", "CONSTRAINT [CK_Qty] check ([Qty]>(0))")]
    [InlineData("ForeignKey", "CONSTRAINT [FK_User] FOREIGN KEY NOT TRUSTED ([UserId]) REFERENCES [dbo].[Users] ([Id])", "CONSTRAINT [FK_User] FOREIGN KEY ([UserId]) REFERENCES [dbo].[Users] ([Id])")]
    [InlineData("ForeignKey", "CONSTRAINT [FK_User] foreign key not trusted ([UserId]) REFERENCES [dbo].[Users] ([Id])", "CONSTRAINT [FK_User] foreign key ([UserId]) REFERENCES [dbo].[Users] ([Id])")]
    [InlineData("Delimiters", "SELECT [Id] FROM [dbo].[Orders]", "SELECT Id FROM dbo.Orders")]
    [InlineData("Delimiters", "SELECT [Na]]me]", "SELECT \"Na]me\"")]
    [InlineData("Schema", "SELECT [dbo] . [Orders]", "SELECT [Orders]")]
    [InlineData("Seed", "[Id] int identity(-5,2) NOT NULL", "[Id] int identity(10,2) NOT NULL")]
    [InlineData("Increment", "[Id] int IDENTITY(1,-2) NOT NULL", "[Id] int IDENTITY(1,5) NOT NULL")]
    public void EachIgnoreRuleIsAppliedOnlyWhenEnabled(string rule, string source, string destination)
    {
        var options = rule switch
        {
            "Collation" => Strict with { IgnoreColumnCollation = true },
            "Check" => Strict with { IgnoreWithNocheckOnCheckConstraints = true },
            "ForeignKey" => Strict with { IgnoreWithNocheckOnForeignKeys = true },
            "Delimiters" => Strict with { IgnoreIdentifierDelimiters = true },
            "Schema" => Strict with { IgnoreDefaultSchemaQualifiers = true },
            "Seed" => Strict with { IgnoreIdentitySeed = true },
            _ => Strict with { IgnoreIncrement = true }
        };
        Assert.NotEqual(SchemaCompareService.Normalize(source, Strict), SchemaCompareService.Normalize(destination, Strict));
        Assert.Equal(SchemaCompareService.Normalize(source, options), SchemaCompareService.Normalize(destination, options));
    }

    [Theory]
    [InlineData("SELECT 'COLLATE First'", "SELECT 'COLLATE Second'")]
    [InlineData("SELECT 'CHECK NOT TRUSTED'", "SELECT 'CHECK'")]
    [InlineData("SELECT 'FOREIGN KEY NOT TRUSTED'", "SELECT 'FOREIGN KEY'")]
    [InlineData("SELECT 'IDENTITY(1,1)'", "SELECT 'IDENTITY(2,2)'")]
    [InlineData("SELECT 'dbo.Orders'", "SELECT 'Orders'")]
    [InlineData("SELECT N'[Name]'", "SELECT N'Name'")]
    [InlineData("SELECT 'It''s A'", "SELECT 'It''s a'")]
    [InlineData("SELECT [Na]]me]", "SELECT [Name]")]
    [InlineData("SELECT [COLLATE First]", "SELECT [COLLATE Second]")]
    public void IgnoreRulesCannotHideChangesToLiteralValuesOrIdentifierContents(string source, string destination)
    {
        var options = IgnoreMetadata with { IgnoreCase = true, IgnoreWhitespace = true, IgnoreComments = true,
            IgnoreDefaultSchemaQualifiers = true, IgnoreIdentitySeed = true, IgnoreIncrement = true };
        Assert.NotEqual(SchemaCompareService.Normalize(source, options), SchemaCompareService.Normalize(destination, options));
    }

    [Fact]
    public void FormattingAndMetadataRulesWorkTogether()
    {
        var options = IgnoreMetadata with { IgnoreCase = true, IgnoreWhitespace = true, IgnoreComments = true, IgnoreIdentitySeed = true };
        Assert.Equal(SchemaCompareService.Normalize("[Text] nvarchar(40) COLLATE [Latin1_General_CI_AS] NULL", options),
            SchemaCompareService.Normalize("Text nvarchar ( 40 ) null", options));
        Assert.Equal(SchemaCompareService.Normalize("[Id] int identity ( -5 , 2 ) NOT NULL", options),
            SchemaCompareService.Normalize("Id int IDENTITY(100,2) not null", options));
        Assert.Equal(SchemaCompareService.Normalize("CHECK \n NOT \t TRUSTED ( [Qty] > (0) )", options),
            SchemaCompareService.Normalize("CHECK(Qty>(0))", options));
        Assert.Equal(SchemaCompareService.Normalize("SELECT/* comment */[Id], 'keep  spaces'", options),
            SchemaCompareService.Normalize("select Id, 'keep  spaces'", options));
        Assert.Equal(SchemaCompareService.Normalize("SELECT n'Keep CASE'", options),
            SchemaCompareService.Normalize("select N'Keep CASE'", options));
    }

    [Fact]
    public void CheckAndForeignKeyTrustSettingsAreIndependent()
    {
        const string check = "CHECK NOT TRUSTED ([Qty]>(0))";
        const string foreignKey = "FOREIGN KEY NOT TRUSTED ([UserId]) REFERENCES [dbo].[Users] ([Id])";
        Assert.Equal(check, SchemaCompareService.Normalize(check, Strict with { IgnoreWithNocheckOnForeignKeys = true }));
        Assert.Equal(foreignKey, SchemaCompareService.Normalize(foreignKey, Strict with { IgnoreWithNocheckOnCheckConstraints = true }));
    }

    private static SchemaSnapshotObject Table(SchemaSnapshotColumn[] columns, string[]? checks = null, string[]? foreignKeys = null)
    {
        var parts = new SchemaCompareService.TableParts(columns.ToList(), ["CONSTRAINT [PK_Orders] PRIMARY KEY CLUSTERED ([Id] ASC)"], (checks ?? []).ToList(), (foreignKeys ?? []).ToList(), []);
        return new("Table|dbo|Orders", "dbo", "Orders", "Table", SchemaCompareService.TableDefinition("dbo", "Orders", parts),
            SchemaCompareService.TableCreateScript("dbo", "Orders", parts), columns, parts.Keys, parts.Checks, parts.ForeignKeys, parts.Indexes);
    }
    private static Dictionary<string, SchemaSnapshotObject> Schema(SchemaSnapshotObject table) => new() { [table.Key] = table };

    [Fact]
    public void TablesWithDifferentColumnOrdersAreIdenticalAndProduceNoUpdate()
    {
        var source = Table([new("Id", "[Id] int NOT NULL"), new("Name", "[Name] nvarchar(40) NULL")]);
        var destination = Table(source.Columns!.Reverse().ToArray());
        var result = Assert.Single(SchemaCompareService.Compare(Schema(source), Schema(destination), Strict));
        Assert.Equal("Identical", result.Status); Assert.False(result.CanGenerateUpdate);
        Assert.Equal(source.Definition, result.SourceDefinition); Assert.Equal(destination.Definition, result.DestinationDefinition);
        Assert.True(result.ColumnOrderMismatch!.CanReorder);
        Assert.DoesNotContain("-- Table", SchemaCompareService.BuildUpdateScript(Schema(source), Schema(destination), [source.Key], true, Strict));
    }

    [Fact]
    public void ReorderedTablesHonorIgnoreRulesAndKeepRealDifferences()
    {
        var source = Table([new("Id", "[Id] int NOT NULL"), new("Name", "[Name] nvarchar(40) COLLATE Latin1_General_CI_AS NULL")],
            ["CONSTRAINT [CK_Name] CHECK NOT TRUSTED ([Id]>(0))"], ["CONSTRAINT [FK_User] FOREIGN KEY NOT TRUSTED ([Id]) REFERENCES [dbo].[Users] ([Id])"]);
        var destination = Table([new("Name", "Name nvarchar(40) COLLATE SQL_Latin1_General_CP1_CI_AS NULL"), new("Id", "Id int NOT NULL")],
            ["CONSTRAINT CK_Name CHECK (Id>(0))"], ["CONSTRAINT FK_User FOREIGN KEY (Id) REFERENCES dbo.Users (Id)"]);
        Assert.Equal("Different", Assert.Single(SchemaCompareService.Compare(Schema(source), Schema(destination), Strict)).Status);
        Assert.Equal("Identical", Assert.Single(SchemaCompareService.Compare(Schema(source), Schema(destination), IgnoreMetadata)).Status);
        Assert.DoesNotContain("-- Table", SchemaCompareService.BuildUpdateScript(Schema(source), Schema(destination), null, false, IgnoreMetadata));

        var changed = destination with { Columns = [new("Name", "Name nvarchar(60) NULL"), destination.Columns![1]] };
        Assert.Equal("Different", Assert.Single(SchemaCompareService.Compare(Schema(source), Schema(changed), IgnoreMetadata)).Status);
        Assert.Equal("Different", Assert.Single(SchemaCompareService.Compare(Schema(source), Schema(destination with { Checks = ["CONSTRAINT CK_Name CHECK (Id>(1))"] }), IgnoreMetadata)).Status);
        Assert.Equal("Different", Assert.Single(SchemaCompareService.Compare(Schema(source), Schema(destination with { Columns = [destination.Columns![0]] }), IgnoreMetadata)).Status);
    }

    [Fact]
    public void TableUpdateScriptUsesSelectedRulesForEveryColumn()
    {
        var source = Table([new("Id", "[Id] int NOT NULL"), new("Name", "[Name] nvarchar(40) COLLATE Latin1_General_CI_AS NULL")]);
        var destination = Table([new("Id", "Id bigint NOT NULL"), new("Name", "Name nvarchar(40) COLLATE SQL_Latin1_General_CP1_CI_AS NULL")]);
        var script = SchemaCompareService.BuildUpdateScript(Schema(source), Schema(destination), null, false, IgnoreMetadata);
        Assert.Contains("ALTER COLUMN [Id] int NOT NULL", script);
        Assert.DoesNotContain("ALTER COLUMN [Name]", script);
        Assert.Contains("ALTER COLUMN [Name]", SchemaCompareService.BuildUpdateScript(Schema(source), Schema(destination), null, false, Strict));
    }

    [Fact]
    public void ColumnOrderInsideAKeyRemainsSignificant()
    {
        var source = Table([new("Id", "[Id] int NOT NULL"), new("Name", "[Name] nvarchar(40) NOT NULL")])
            with { Keys = ["CONSTRAINT [UQ_Orders] UNIQUE ([Id], [Name])"] };
        var destination = source with { Columns = source.Columns!.Reverse().ToArray(), Keys = ["CONSTRAINT [UQ_Orders] UNIQUE ([Name], [Id])"] };
        Assert.Equal("Different", Assert.Single(SchemaCompareService.Compare(Schema(source), Schema(destination), IgnoreMetadata)).Status);
    }
}
