using System.Security.Cryptography;
using System.Text;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class MigrationTransactionPolicyTests
{
    [Theory]
    [InlineData("BEGIN TRAN; SELECT 1; COMMIT;")]
    [InlineData("ROLLBACK TRANSACTION;")]
    [InlineData("SET IMPLICIT_TRANSACTIONS ON;")]
    [InlineData("SET XACT_ABORT OFF;")]
    public void TransactionControlRequiresAnExplicitExternalDeclaration(string sql)
    {
        var migration=new Migration("1",sql,"",[],"1.sql");
        Assert.Throws<InvalidOperationException>(()=>MigrationTransactionPolicy.Validate(migration,"Up",DryRunMode.None));
        MigrationTransactionPolicy.Validate(migration with {TransactionMode=MigrationTransactionMode.External},"Up",DryRunMode.None);
        Assert.Throws<InvalidOperationException>(()=>MigrationTransactionPolicy.Validate(migration with {TransactionMode=MigrationTransactionMode.External},"Up",DryRunMode.TransactionSimulated));
    }

    [Fact]
    public void CommentsLiteralsAndQuotedIdentifiersCannotInventTransactionCommands()
    {
        var migration=new Migration("1","/* BEGIN TRAN /* ROLLBACK */ COMMIT */ SELECT N'COMMIT; USE master;', [ROLLBACK], \"COMMIT\"; -- USE master\nSELECT 2;","",[],"1.sql");
        MigrationTransactionPolicy.Validate(migration,"Up",DryRunMode.None);
    }

    [Theory]
    [InlineData("Unknown")]
    [InlineData("1")]
    [InlineData("")]
    [InlineData("External trailing-text")]
    public void InvalidTransactionDeclarationsNeverFallBackToAtomic(string mode)
    {
        using var folder=new TempFolder();folder.Write("1_test.sql",$"-- +migrate Transaction {mode}\r\n-- +migrate Up\r\nSELECT 1;\r\n-- +migrate Down\r\nSELECT 0;");
        Assert.Throws<InvalidOperationException>(()=>new MigrationParser().Load(folder.Migrations));
    }

    [Fact]
    public void WindowsLineEndingsAreSupportedAndTheModeIsBoundToTheHash()
    {
        using var folder=new TempFolder();
        const string sql="-- +migrate Up\r\nSELECT 1;\r\n-- +migrate Down\r\nSELECT 0;";
        var path=folder.Write("1_test.sql",sql);var parser=new MigrationParser();
        var atomic=Assert.Single(parser.Load(folder.Migrations));
        Assert.Equal(MigrationTransactionMode.Atomic,atomic.TransactionMode);
        Assert.Equal(SHA256.HashData(Encoding.UTF8.GetBytes(atomic.UpSql)),atomic.Sha256);
        File.WriteAllText(path,"-- +migrate Transaction ExTeRnAl\r\n"+sql);
        var external=Assert.Single(parser.Load(folder.Migrations));
        Assert.Equal(MigrationTransactionMode.External,external.TransactionMode);
        Assert.Equal(atomic.UpSql,external.UpSql);Assert.NotEqual(atomic.Sha256,external.Sha256);
    }
}
