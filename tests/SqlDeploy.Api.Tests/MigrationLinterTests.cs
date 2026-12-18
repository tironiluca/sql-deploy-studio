using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class MigrationLinterTests
{
    private static string[] Codes(string sql) => MigrationLinter.AnalyzeScript(sql).Select(f => f.Code).ToArray();

    [Theory]
    [InlineData("DROP TABLE dbo.Orders;", "DROP_TABLE", LintSeverities.High)]
    [InlineData("drop table if exists [dbo].[Orders]", "DROP_TABLE", LintSeverities.High)]
    [InlineData("ALTER TABLE dbo.Orders DROP COLUMN Note;", "DROP_COLUMN", LintSeverities.High)]
    [InlineData("TRUNCATE TABLE dbo.Orders;", "TRUNCATE", LintSeverities.High)]
    [InlineData("DROP DATABASE Sales;", "DROP_CONTAINER", LintSeverities.High)]
    [InlineData("EXEC xp_cmdshell 'dir';", "SERVER_LEVEL", LintSeverities.High)]
    [InlineData("ALTER TABLE dbo.Orders ALTER COLUMN Note nvarchar(10);", "ALTER_COLUMN", LintSeverities.Warning)]
    [InlineData("EXEC sp_rename 'dbo.A', 'B';", "RENAME", LintSeverities.Warning)]
    [InlineData("USE [Other];", "USE_DATABASE", LintSeverities.Warning)]
    [InlineData("ALTER TABLE dbo.Orders NOCHECK CONSTRAINT ALL;", "DISABLE_CHECKS", LintSeverities.Warning)]
    [InlineData("GRANT SELECT ON dbo.Orders TO reporting;", "SECURITY", LintSeverities.Warning)]
    [InlineData("CREATE USER bob FOR LOGIN bob;", "SECURITY", LintSeverities.Warning)]
    [InlineData("COMMIT TRANSACTION;", "EXPLICIT_TRANSACTION", LintSeverities.Warning)]
    [InlineData("DROP INDEX IX_A ON dbo.Orders;", "DROP_OBJECT", LintSeverities.Warning)]
    [InlineData("DROP PROCEDURE dbo.Old;", "DROP_PROGRAMMABILITY", LintSeverities.Info)]
    public void FlagsRiskyStatements(string sql, string code, string severity)
    {
        var finding = Assert.Single(MigrationLinter.AnalyzeScript(sql), f => f.Code == code);
        Assert.Equal(severity, finding.Severity);
        Assert.Equal(1, finding.Line);
    }

    [Theory]
    [InlineData("DROP TABLE #work;")]
    [InlineData("DROP TABLE IF EXISTS ##work;")]
    [InlineData("-- DROP TABLE dbo.Orders;")]
    [InlineData("/* TRUNCATE TABLE dbo.Orders; */ SELECT 1;")]
    [InlineData("/* outer /* nested DROP TABLE dbo.A */ still a comment DROP TABLE dbo.B */ SELECT 1;")]
    [InlineData("PRINT 'about to DROP TABLE dbo.Orders';")]
    [InlineData("SELECT [DROP TABLE] FROM dbo.T;")]
    [InlineData("SELECT 'it''s a DROP TABLE x' AS s;")]
    public void IgnoresKeywordsInCommentsStringsIdentifiersAndTempTables(string sql) => Assert.Empty(MigrationLinter.AnalyzeScript(sql));

    [Fact]
    public void ADeleteOrUpdateWithoutWhereIsFlaggedAtTheRightLine()
    {
        var findings = MigrationLinter.AnalyzeScript("SELECT 1;\nDELETE FROM dbo.Orders;\n\nUPDATE dbo.Orders SET Status = 0;");
        Assert.Collection(findings,
            f => { Assert.Equal("DELETE_WITHOUT_WHERE", f.Code); Assert.Equal(LintSeverities.High, f.Severity); Assert.Equal(2, f.Line); },
            f => { Assert.Equal("UPDATE_WITHOUT_WHERE", f.Code); Assert.Equal(LintSeverities.Warning, f.Severity); Assert.Equal(4, f.Line); });
    }

    [Theory]
    [InlineData("DELETE FROM dbo.Orders WHERE Id = 1;")]
    [InlineData("DELETE o FROM dbo.Orders o JOIN dbo.Bad b ON b.Id = o.Id WHERE b.Flag = 1;")]
    [InlineData("DELETE FROM dbo.Orders WHERE Id IN (SELECT Id FROM dbo.Bad);")]
    [InlineData("DELETE TOP (10) FROM dbo.Orders WHERE Id > 0;")]
    [InlineData("UPDATE dbo.Orders SET Status = 1 WHERE Id = 1;")]
    [InlineData("UPDATE o SET o.Status = b.Status FROM dbo.Orders o JOIN dbo.B b ON b.Id = o.Id WHERE b.Flag = 1;")]
    [InlineData("UPDATE dbo.Orders SET Status = CASE WHEN Id = 1 THEN 1 ELSE 0 END WHERE Id < 5;")]
    [InlineData("UPDATE dbo.Orders SET Total = (SELECT SUM(x) FROM dbo.L WHERE L.OrderId = Orders.Id) WHERE Id > 0;")]
    [InlineData("UPDATE STATISTICS dbo.Orders;")]
    public void AFilteredWriteIsNotFlagged(string sql) => Assert.DoesNotContain(Codes(sql), c => c is "DELETE_WITHOUT_WHERE" or "UPDATE_WITHOUT_WHERE");

    [Theory]
    [InlineData("ALTER TABLE dbo.C ADD CONSTRAINT FK FOREIGN KEY (A) REFERENCES dbo.P (Id) ON DELETE CASCADE ON UPDATE CASCADE;")]
    [InlineData("CREATE TRIGGER dbo.t ON dbo.T AFTER INSERT, UPDATE, DELETE AS BEGIN SELECT 1; END")]
    [InlineData("CREATE TRIGGER dbo.t ON dbo.T FOR DELETE AS SELECT 1;")]
    [InlineData("CREATE TRIGGER dbo.t ON dbo.T INSTEAD OF UPDATE AS SELECT 1;")]
    [InlineData("MERGE dbo.T AS t USING dbo.S AS s ON t.Id = s.Id WHEN MATCHED THEN UPDATE SET t.A = s.A WHEN NOT MATCHED BY SOURCE THEN DELETE;")]
    [InlineData("GRANT SELECT, INSERT, UPDATE, DELETE ON dbo.T TO app;")]
    public void KeywordsThatAreNotStatementsAreNotMistakenForWrites(string sql) => Assert.DoesNotContain(Codes(sql), c => c is "DELETE_WITHOUT_WHERE" or "UPDATE_WITHOUT_WHERE");

    [Fact]
    public void AStatementEndsAtTheNextStatementSoALaterWhereDoesNotCountForIt()
    {
        var sql = "DELETE FROM dbo.A\nDELETE FROM dbo.B WHERE Id = 1";
        var finding = Assert.Single(MigrationLinter.AnalyzeScript(sql), f => f.Code == "DELETE_WITHOUT_WHERE");
        Assert.Equal(1, finding.Line);
    }

    [Fact]
    public void AGoSeparatorEndsAStatement()
        => Assert.Single(MigrationLinter.AnalyzeScript("DELETE FROM dbo.A\nGO\nSELECT * FROM dbo.B WHERE 1 = 1"), f => f.Code == "DELETE_WITHOUT_WHERE");

    [Fact]
    public void AnIdempotentCreateScriptHasNoFindings()
        => Assert.Empty(MigrationLinter.AnalyzeScript("IF OBJECT_ID('dbo.Users','U') IS NULL\nBEGIN\n  CREATE TABLE dbo.Users (Id INT IDENTITY(1,1) PRIMARY KEY, Email NVARCHAR(255) NOT NULL);\nEND"));

    [Fact]
    public void AnalyzeReportsMissingDownAndEmptyUp()
    {
        var oneWay = new Migration("0001", "CREATE TABLE dbo.A (Id int);", "", [], "0001_a.sql");
        Assert.Equal("NO_DOWN", Assert.Single(MigrationLinter.Analyze(oneWay)).Code);

        var empty = new Migration("0002", "", "DROP TABLE dbo.A;", [], "0002_b.sql");
        Assert.Contains(MigrationLinter.Analyze(empty), f => f.Code == "EMPTY_UP");
    }

    [Fact]
    public void FindingsInTheDownScriptAreLabelled()
    {
        var m = new Migration("0003", "CREATE TABLE dbo.A (Id int);", "DROP TABLE dbo.A;", [], "0003_c.sql");
        var finding = Assert.Single(MigrationLinter.Analyze(m));
        Assert.Equal("DROP_TABLE", finding.Code);
        Assert.StartsWith("(Down script)", finding.Message);
    }

    [Fact]
    public void WorstPicksTheHighestSeverity()
    {
        Assert.Null(MigrationLinter.Worst([]));
        Assert.Equal(LintSeverities.High, MigrationLinter.Worst(MigrationLinter.AnalyzeScript("DROP PROCEDURE dbo.A; DROP TABLE dbo.B; EXEC sp_rename 'a','b';")));
        Assert.Equal(LintSeverities.Info, MigrationLinter.Worst(MigrationLinter.AnalyzeScript("DROP VIEW dbo.V;")));
    }

    [Fact]
    public void BlankingKeepsLengthAndLineBreaks()
    {
        var sql = "SELECT 'a\nb' /* c\nd */ -- e\n[f\ng]";
        var blanked = MigrationLinter.Blank(sql);
        Assert.Equal(sql.Length, blanked.Length);
        Assert.Equal(sql.Count(c => c == '\n'), blanked.Count(c => c == '\n'));
    }

    [Fact]
    public void ALoadedMigrationFileIsAnalyzedFromItsUpAndDownBlocks()
    {
        using var folder = new TempFolder();
        folder.Write("0001_risky.sql", "-- +migrate Up\nTRUNCATE TABLE dbo.A;\n-- +migrate Down\nSELECT 1;");
        var migration = Assert.Single(new MigrationParser().Load(folder.Migrations));
        Assert.Equal(["TRUNCATE"], MigrationLinter.Analyze(migration).Select(f => f.Code));
    }
}
