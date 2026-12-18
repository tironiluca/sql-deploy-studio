using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class MigrationAdapterTests
{
    private const string External = "-- +migrate Transaction External";

    [Fact]
    public void AnOuterBeginCommitPairIsCommentedOutSoTheRunnerCanOwnTheTransaction()
    {
        const string script = "-- +migrate Up\nSET XACT_ABORT ON;\nBEGIN TRANSACTION;\nCREATE TABLE dbo.A (Id int);\nCOMMIT TRANSACTION;\n\n-- +migrate Down\nBEGIN TRAN\nDROP TABLE dbo.A;\nCOMMIT\n";
        var result = MigrationAdapter.Adapt(script);

        Assert.Equal("-- +migrate Up\nSET XACT_ABORT ON;\n/* adapted: removed BEGIN TRANSACTION */\nCREATE TABLE dbo.A (Id int);\n/* adapted: removed COMMIT TRANSACTION */\n\n-- +migrate Down\n/* adapted: removed BEGIN TRAN */\nDROP TABLE dbo.A;\n/* adapted: removed COMMIT */\n", result.Sql);
        Assert.Equal(MigrationTransactionMode.Atomic, result.Mode);
        Assert.True(result.Deployable);
        Assert.True(result.Changed);
        Assert.Equal(2, result.Changes.Count);
        Assert.Empty(result.Warnings);
        AssertIdempotent(result);
    }

    [Fact]
    public void SemicolonTerminatedStatementsOnOneLineAreUnwrappedToo()
    {
        var result = MigrationAdapter.Adapt("BEGIN TRAN; SELECT 1; COMMIT;");

        Assert.Equal("/* adapted: removed BEGIN TRAN */ SELECT 1; /* adapted: removed COMMIT */", result.Sql);
        Assert.Equal(MigrationTransactionMode.Atomic, result.Mode);
        Assert.True(result.Deployable);
    }

    [Fact]
    public void ScriptsThatHandleTheirOwnFailuresKeepTheirTextAndGoExternal()
    {
        const string script = "BEGIN TRY\n  BEGIN TRANSACTION;\n  UPDATE dbo.A SET Id = 1 WHERE Id = 0;\n  COMMIT;\nEND TRY\nBEGIN CATCH\n  IF @@TRANCOUNT > 0 ROLLBACK;\n  THROW;\nEND CATCH;";
        var result = MigrationAdapter.Adapt(script);

        Assert.Equal(External + "\n" + script, result.Sql);
        Assert.Equal(MigrationTransactionMode.External, result.Mode);
        Assert.True(result.Deployable);
        Assert.Contains("beyond one outer BEGIN/COMMIT pair", Assert.Single(result.Changes));
        Assert.Contains("External mode", Assert.Single(result.Warnings));
        AssertIdempotent(result);
    }

    [Fact]
    public void AnExistingAtomicDeclarationIsReplacedNotDuplicated()
    {
        const string script = "-- +migrate Transaction Atomic\n-- +migrate Up\nBEGIN TRAN;\nSAVE TRAN s1;\nCOMMIT;\n-- +migrate Down\nSELECT 1;";
        var result = MigrationAdapter.Adapt(script);

        Assert.Equal(script.Replace("Atomic", "External"), result.Sql);
        Assert.Equal(MigrationTransactionMode.External, result.Mode);
        Assert.True(result.Deployable);
    }

    [Fact]
    public void TheDeclarationUsesTheScriptsLineEndings()
    {
        var result = MigrationAdapter.Adapt("-- +migrate Up\r\nROLLBACK;\r\n-- +migrate Down\r\nSELECT 1;");

        Assert.StartsWith(External + "\r\n-- +migrate Up\r\n", result.Sql);
        Assert.True(result.Deployable);
    }

    [Theory]
    [InlineData("BEGIN TRAN t1 WITH MARK 'x';\nSELECT 1;\nCOMMIT;")]
    [InlineData("BEGIN TRAN;\nSELECT 1;\nCOMMIT TRAN WITH (DELAYED_DURABILITY = ON);")]
    [InlineData("BEGIN DISTRIBUTED TRANSACTION;\nSELECT 1;\nCOMMIT;")]
    [InlineData("BEGIN TRAN INSERT dbo.A DEFAULT VALUES;\nCOMMIT;")]
    [InlineData("SELECT 1;\nBEGIN TRAN;\nSELECT 2;\nCOMMIT;")]
    [InlineData("BEGIN TRAN;\nSELECT 1;\nCOMMIT;\nSELECT 2;")]
    [InlineData("BEGIN TRAN;\nSELECT 1;\nCOMMIT;\nBEGIN TRAN;\nSELECT 2;\nCOMMIT;")]
    [InlineData("BEGIN TRAN;\nIF @@TRANCOUNT = 0 THROW 51000, 'No transaction.', 1;\nCOMMIT;")]
    [InlineData("SET XACT_ABORT OFF;\nSELECT 1;")]
    [InlineData("SET IMPLICIT_TRANSACTIONS ON;\nSELECT 1;")]
    public void ShapesItCannotProveSafeToUnwrapAreLeftIntactAndDeclaredExternal(string script)
    {
        var result = MigrationAdapter.Adapt(script);

        Assert.Equal(External + "\n" + script, result.Sql);
        Assert.Equal(MigrationTransactionMode.External, result.Mode);
        Assert.True(result.Deployable);
        Assert.DoesNotContain("adapted: removed", result.Sql);
    }

    [Fact]
    public void OneSectionThatNeedsExternalKeepsTheOtherSectionsTransactionCommandsToo()
    {
        const string script = "-- +migrate Up\nBEGIN TRAN;\nSELECT 1;\nCOMMIT;\n-- +migrate Down\nBEGIN TRAN;\nROLLBACK;";
        var result = MigrationAdapter.Adapt(script);

        Assert.Equal(External + "\n" + script, result.Sql);
        Assert.Equal(MigrationTransactionMode.External, result.Mode);
    }

    [Fact]
    public void StatementsThatCannotRunInsideATransactionAlsoNeedExternal()
    {
        var create = MigrationAdapter.Adapt("CREATE DATABASE Scratch;");
        Assert.Equal(MigrationTransactionMode.External, create.Mode);
        Assert.Contains("CREATE DATABASE", Assert.Single(create.Changes));
        Assert.True(create.Deployable);

        var scoped = MigrationAdapter.Adapt("ALTER DATABASE SCOPED CONFIGURATION SET MAXDOP = 1;");
        Assert.Equal(MigrationTransactionMode.Atomic, scoped.Mode);
        Assert.False(scoped.Changed);
    }

    [Fact]
    public void ALeadingUseIsCommentedOutAndTheScriptStaysAtomic()
    {
        var result = MigrationAdapter.Adapt("USE [Shop];\nGO\nCREATE TABLE dbo.A (Id int);");

        Assert.Equal("/* adapted: removed USE [Shop] */\nGO\nCREATE TABLE dbo.A (Id int);", result.Sql);
        Assert.Equal(MigrationTransactionMode.Atomic, result.Mode);
        Assert.True(result.Deployable);
        Assert.Contains("USE [Shop]", Assert.Single(result.Changes));
        AssertIdempotent(result);
    }

    [Fact]
    public void AUseAheadOfAnUnwrappableTransactionDoesNotBlockUnwrapping()
    {
        var result = MigrationAdapter.Adapt("USE Shop;\nGO\nBEGIN TRAN;\nCREATE TABLE dbo.A (Id int);\nCOMMIT;");

        Assert.Equal("/* adapted: removed USE Shop */\nGO\n/* adapted: removed BEGIN TRAN */\nCREATE TABLE dbo.A (Id int);\n/* adapted: removed COMMIT */", result.Sql);
        Assert.Equal(MigrationTransactionMode.Atomic, result.Mode);
        Assert.True(result.Deployable);
    }

    [Fact]
    public void AUseInTheMiddleIsNotRewrittenAndTheScriptIsReportedAsNotDeployable()
    {
        const string script = "CREATE TABLE dbo.A (Id int);\nGO\nUSE other;\nGO\nSELECT 1;";
        var result = MigrationAdapter.Adapt(script, "0005_two_databases.sql");

        Assert.Equal(script, result.Sql);
        Assert.False(result.Changed);
        Assert.False(result.Deployable);
        var warning = Assert.Single(result.Warnings);
        Assert.Contains("Up script", warning);
        Assert.Contains("Migration 0005 changes database context", warning);
    }

    [Fact]
    public void ADeclaredExternalScriptKeepsItsTransactionCommandsButStillLosesItsUse()
    {
        const string script = External + "\n-- +migrate Up\nUSE [Shop];\nBEGIN TRAN; SELECT 1; COMMIT;\n-- +migrate Down\nSELECT 0;";
        var result = MigrationAdapter.Adapt(script);

        Assert.Equal(script.Replace("USE [Shop];", "/* adapted: removed USE [Shop] */"), result.Sql);
        Assert.Equal(MigrationTransactionMode.External, result.Mode);
        Assert.True(result.Deployable);
        Assert.Empty(result.Warnings);
    }

    [Fact]
    public void CommentsLiteralsAndQuotedNamesCannotTriggerAnyRewrite()
    {
        const string script = "-- BEGIN TRAN\nSELECT N'COMMIT; ROLLBACK; USE master;', [COMMIT], \"ROLLBACK\" FROM dbo.T; /* USE master; CREATE DATABASE x; */";
        var result = MigrationAdapter.Adapt(script);

        Assert.Equal(script, result.Sql);
        Assert.False(result.Changed);
        Assert.Equal(MigrationTransactionMode.Atomic, result.Mode);
        Assert.True(result.Deployable);
    }

    [Theory]
    [InlineData("-- +migrate Transaction Bogus\nSELECT 1;")]
    [InlineData("-- +migrate Transaction Atomic\n-- +migrate Transaction External\nSELECT 1;")]
    public void AnInvalidDeclarationIsReportedBeforeAnythingIsRewritten(string script)
    {
        var result = MigrationAdapter.Adapt(script);

        Assert.Equal(script, result.Sql);
        Assert.False(result.Deployable);
        Assert.False(result.Changed);
        Assert.Contains("at most one", Assert.Single(result.Warnings));
    }

    [Fact]
    public void ErrorLineNumbersSurviveTheRewrite()
    {
        const string script = "USE [Shop];\nBEGIN TRAN;\nSELECT 1;\nSELECT 2;\nCOMMIT;\n";
        var result = MigrationAdapter.Adapt(script);

        Assert.Equal(script.Count(c => c == '\n'), result.Sql.Count(c => c == '\n'));
    }

    [Theory]
    [InlineData("BEGIN TRAN;\nCREATE TABLE dbo.A (Id int);\nCOMMIT;")]
    [InlineData("BEGIN TRY\nBEGIN TRAN;\nSELECT 1;\nCOMMIT;\nEND TRY\nBEGIN CATCH\nROLLBACK;\nTHROW;\nEND CATCH;")]
    [InlineData("USE [Shop];\nBEGIN TRAN;\nSELECT 1;\nCOMMIT;")]
    public void AdaptedFilesLoadThroughTheParserAndPassThePolicy(string up)
    {
        var result = MigrationAdapter.Adapt("-- +migrate Up\n" + up + "\n-- +migrate Down\nSELECT 1;\n");
        using var folder = new TempFolder();
        folder.Write("0001_adapted.sql", result.Sql);

        var migration = Assert.Single(new MigrationParser().Load(folder.Migrations));

        Assert.Equal(result.Mode, migration.TransactionMode);
        MigrationTransactionPolicy.Validate(migration, "Up", DryRunMode.None);
        MigrationTransactionPolicy.Validate(migration, "Down", DryRunMode.None);
    }

    private static void AssertIdempotent(MigrationAdaptation first)
    {
        var again = MigrationAdapter.Adapt(first.Sql);
        Assert.Equal(first.Sql, again.Sql);
        Assert.False(again.Changed);
        Assert.Equal(first.Mode, again.Mode);
    }
}
