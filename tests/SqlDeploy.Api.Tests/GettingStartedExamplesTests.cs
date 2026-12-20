using System.Data.Common;
using Dapper;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class GettingStartedExamplesTests
{
    private static Migration Load(string engine) => Assert.Single(new MigrationParser().Load(
        Path.Combine(AppContext.BaseDirectory, "getting-started", engine)));

    [Theory]
    [InlineData("sqlserver", MigrationTransactionMode.Atomic)]
    [InlineData("postgresql", MigrationTransactionMode.Atomic)]
    [InlineData("mysql", MigrationTransactionMode.External)]
    public void PublishedExampleHasValidNativeMigrationContract(string engine, MigrationTransactionMode mode)
    {
        var migration = Load(engine);
        Assert.Equal("0100", migration.Version);
        Assert.Equal(mode, migration.TransactionMode);
        if (engine == "sqlserver")
        {
            foreach (var direction in new[] { "Up", "Down" })
            {
                MigrationTransactionPolicy.Validate(migration, direction, DryRunMode.TransactionSimulated);
                var parser = new TSql170Parser(initialQuotedIdentifiers: true);
                parser.Parse(new StringReader(direction == "Up" ? migration.UpSql : migration.DownSql), out var errors);
                Assert.Empty(errors);
            }
        }
        else
        {
            var dryRun = mode == MigrationTransactionMode.Atomic ? DryRunMode.TransactionSimulated : DryRunMode.None;
            NativeMigrations.ValidateScript(engine, migration, "Up", dryRun);
            NativeMigrations.ValidateScript(engine, migration, "Down", dryRun);
        }
    }

    [Theory]
    [InlineData("postgresql", "SQLDEPLOY_TEST_POSTGRES_CONNECTION", "public.studio_demo_inventory")]
    [InlineData("mysql", "SQLDEPLOY_TEST_MYSQL_CONNECTION", "studio_demo_inventory")]
    public async Task PublishedNativeExampleAppliesAndRollsBackOnDisposableDatabase(string engine, string variable, string table)
    {
        var configured = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrEmpty(configured)) return;
        var name = "studio_example_" + Guid.NewGuid().ToString("N");
        await using var admin = TargetConnections.Create(engine, configured);
        await admin.OpenAsync();
        await admin.ExecuteAsync("CREATE DATABASE " + name);
        try
        {
            var value = new DbConnectionStringBuilder { ConnectionString = configured, ["Database"] = name }.ConnectionString;
            await using var db = TargetConnections.Create(engine, value);
            await db.OpenAsync();
            await using var lease = await NativeMigrations.LockAsync(db, 2, default);
            var migration = Load(engine);
            if (engine == "postgresql")
            {
                await NativeMigrations.RunLockedAsync(db, [migration], ["0100"], "Up", "example", default,
                    dryRun: DryRunMode.TransactionSimulated);
                Assert.Empty(await NativeMigrations.HistoryAsync(db, default));
            }
            await NativeMigrations.RunLockedAsync(db, [migration], ["0100"], "Up", "example", default);
            Assert.Equal(new[] { 12, 8, 5 },
                (await db.QueryAsync<int>($"SELECT quantity FROM {table} ORDER BY id")).ToArray());
            Assert.Equal("0100", Assert.Single(await NativeMigrations.HistoryAsync(db, default)).Version);
            await NativeMigrations.RunLockedAsync(db, [migration], ["0100"], "Down", "example", default);
            Assert.Empty(await NativeMigrations.HistoryAsync(db, default));
            var schema = engine == "postgresql" ? "public" : name;
            Assert.Equal(0, await db.ExecuteScalarAsync<int>(
                "SELECT COUNT(*) FROM information_schema.tables WHERE table_schema=@schema AND table_name='studio_demo_inventory'",
                new { schema }));
        }
        finally { await admin.ExecuteAsync("DROP DATABASE " + name); }
    }
}
