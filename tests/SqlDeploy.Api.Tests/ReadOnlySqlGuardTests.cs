using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class ReadOnlySqlGuardTests
{
    [Theory]
    [InlineData("SELECT * FROM dbo.Orders")]
    [InlineData("SELECT * FROM dbo.Orders;")]
    [InlineData("WITH recent AS (SELECT Id FROM dbo.Orders) SELECT Id FROM recent")]
    // Keywords and semicolons inside literals and comments are only text.
    [InlineData("SELECT 'DROP TABLE x; DELETE' AS note, N'it''s; fine' AS other FROM dbo.Orders")]
    [InlineData("SELECT 1 -- DROP TABLE x;")]
    [InlineData("SELECT 1 /* ; DELETE FROM x */")]
    // So are they inside quoted identifiers, which name things rather than do things.
    [InlineData("SELECT [Update], [Delete], [Create] FROM dbo.[Into]")]
    [InlineData("SELECT \"Drop\" FROM dbo.Orders")]
    [InlineData("SELECT [a;b], [it's], [a]]--b], [x/*y] FROM dbo.Orders")]
    [InlineData("SELECT \"a\"\"--b\" FROM dbo.Orders")]
    // An escaped ]] does not close the name, so all of this is one identifier.
    [InlineData("SELECT [x]]; DROP TABLE dbo.Orders; --] FROM dbo.Orders")]
    public void AllowsOneSelect(string sql) => Assert.True(ReadOnlySqlGuard.TryValidate(sql, out var error), error);

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("UPDATE dbo.Orders SET Qty = 1")]
    [InlineData("SELECT * INTO dbo.Copy FROM dbo.Orders")]
    [InlineData("SELECT 1; SELECT 2")]
    [InlineData("SELECT 1 DROP TABLE dbo.Orders")]
    [InlineData("EXEC sp_who")]
    [InlineData("SELECT 1 -- note\n; DROP TABLE dbo.Orders")]
    public void RejectsAnythingElse(string sql) => Assert.False(ReadOnlySqlGuard.TryValidate(sql, out _));

    // SQL Server reads all of these as several statements. An identifier may hold
    // --, /* and ', so none of them starts a comment or a string, and a lone CR
    // ends a -- comment, so the text after it is code.
    [Theory]
    [InlineData("SELECT 1 AS [x--]; DROP TABLE dbo.Orders")]
    [InlineData("SELECT \"x--\" FROM dbo.Orders; DROP TABLE dbo.Orders")]
    [InlineData("SELECT [a/*] FROM dbo.Orders; DROP TABLE dbo.Orders; SELECT 1 AS [*/]")]
    [InlineData("SELECT [a'] FROM dbo.Orders; DROP TABLE dbo.Orders; SELECT 'x'")]
    [InlineData("SELECT 1 -- note\r; DROP TABLE dbo.Orders")]
    public void IdentifiersAndCarriageReturnsCannotHideAStatement(string sql) => Assert.False(ReadOnlySqlGuard.TryValidate(sql, out _));
}
