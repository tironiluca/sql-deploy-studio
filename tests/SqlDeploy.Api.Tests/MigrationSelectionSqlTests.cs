using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class MigrationSelectionSqlTests
{
    [Theory]
    [InlineData(DryRunMode.None)]
    [InlineData(DryRunMode.CompileOnly)]
    [InlineData(DryRunMode.TransactionSimulated)]
    public async Task OnlySelectedSqlRunsWhenAnEarlierScriptIsPendingAndHistoryHasAnOrphan(DryRunMode mode)
    {
        var configured=Environment.GetEnvironmentVariable("SQLDEPLOY_TEST_SQL_CONNECTION");
        if(string.IsNullOrEmpty(configured))return;
        await using var database=await MigrationIntegritySqlTests.Database.CreateAsync(configured);
        using var folder=new TempFolder();var runner=new MigrationRunner(new SqlExecutor());
        await runner.EnsureHistoryTableAsync(database.ConnectionString);
        await database.ExecuteAsync("INSERT dbo.__schema_migrations(version,hash,applied_by) VALUES(N'test.sql',0x01,N'tester');");
        folder.Write("0001_first.sql","CREATE TABLE dbo.MustNotRun(Id int);");
        folder.Write("0002_selected.sql","CREATE TABLE dbo.SelectedChange(Id int);");
        var captured=new List<string>();
        await runner.RunUpAsync(database.ConnectionString,new MigrationParser().Load(folder.Migrations),["0002"],mode,"tester",
            captureScript:(migration,_)=>{captured.Add(migration.Version);return Task.CompletedTask;});
        Assert.Equal(new[]{"0002"},captured);
        Assert.Equal(0,await database.ScalarAsync("SELECT COUNT(*) FROM sys.tables WHERE name='MustNotRun'"));
        Assert.Equal(mode==DryRunMode.None?1:0,await database.ScalarAsync("SELECT COUNT(*) FROM sys.tables WHERE name='SelectedChange'"));
        Assert.Equal(1,await database.ScalarAsync("SELECT COUNT(*) FROM dbo.__schema_migrations WHERE version=N'test.sql' AND hash=0x01"));
        Assert.Equal(mode==DryRunMode.None?1:0,await database.ScalarAsync("SELECT COUNT(*) FROM dbo.__schema_migrations WHERE version=N'0002'"));
    }
}
