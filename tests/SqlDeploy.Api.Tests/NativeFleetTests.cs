using System.Data.Common;
using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Configuration;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class NativeFleetTests
{
    private static Migration Build(MigrationTemplateRequest request)
    {
        var draft = MigrationTemplates.Build(request);
        using var folder = new TempFolder();
        folder.Write(draft.FileName, draft.Content);
        return Assert.Single(new MigrationParser().Load(folder.Migrations));
    }

    [Theory]
    [InlineData("postgresql", "uuid", MigrationTransactionMode.Atomic)]
    [InlineData("mysql", "char(36)", MigrationTransactionMode.External)]
    public void NativeTemplatesUseTheSelectedDialectAndTransactionMode(string engine, string type, MigrationTransactionMode mode)
    {
        var request = new MigrationTemplateRequest("Expand", "0001", "public", "accounts", "new_id", "uniqueidentifier", Engine:engine);
        var expand = Build(request);
        Assert.Contains(type, expand.UpSql);
        Assert.Contains(engine == "mysql" ? "`accounts`" : "\"public\".\"accounts\"", expand.UpSql);
        Assert.Equal(mode, expand.TransactionMode);
        NativeMigrations.ValidateScript(engine, expand, "Up", DryRunMode.None);
        NativeMigrations.ValidateScript(engine, expand, "Down", DryRunMode.None);
        var contract = Build(request with { Kind = "Contract" });
        Assert.Equal(expand.DownSql, contract.UpSql);
        Assert.True(string.IsNullOrWhiteSpace(contract.DownSql));
        Assert.Throws<InvalidOperationException>(() => Build(request with { Type = "text; select 1" }));
        Assert.Throws<InvalidOperationException>(() => Build(request with { Table = new string('a', 65) }));
        Assert.Throws<InvalidOperationException>(() => Build(request with { Engine = "other" }));
        var backfill = Build(request with { Kind="Backfill", KeyColumn="id", SourceColumn="old_id", BackfillId=Guid.NewGuid() });
        Assert.Equal(MigrationTransactionMode.External, backfill.TransactionMode);
        NativeMigrations.ValidateScript(engine, backfill, "Up", DryRunMode.None);
        Assert.Throws<InvalidOperationException>(() => NativeMigrations.ValidateScript(engine, backfill, "Up", DryRunMode.TransactionSimulated));
    }

    [Theory]
    [InlineData("postgresql", "CREATE TABLE accounts(id int PRIMARY KEY);", true)]
    [InlineData("mysql", "CREATE TABLE accounts(id int PRIMARY KEY);", false)]
    [InlineData("mysql", "-- +migrate Transaction External\n-- +migrate Up\nCREATE TABLE accounts(id int PRIMARY KEY);\n-- +migrate Down\nDROP TABLE accounts;", true)]
    [InlineData("postgresql", "BEGIN; SELECT 1; COMMIT;", false)]
    [InlineData("postgresql", "-- +migrate Up\nSELECT 1;\nGO\n-- +migrate Down\nSELECT 1;", false)]
    public void NativeAdaptationChecksWithoutRewriting(string engine, string sql, bool deployable)
    {
        var result = MigrationAdapter.Adapt(sql, engine:engine);
        Assert.Equal(sql, result.Sql);
        Assert.False(result.Changed);
        Assert.Equal(deployable, result.Deployable);
    }

    [Fact]
    public void NativeLintReportsTransactionPolicyAndItsLimitedScope()
    {
        var migration = Build(new("Expand", "0001", "public", "accounts", "new_id", "int", Engine:"postgresql"));
        var findings = MigrationLinter.Analyze(migration, "mysql");
        Assert.Contains(findings, f => f.Code == "NATIVE_TRANSACTION_POLICY");
        Assert.Single(findings.Where(f => f.Code == "NATIVE_CHECK_SCOPE"));
        Assert.DoesNotContain(findings, f => f.Code == "DROP_COLUMN");
        Assert.DoesNotContain(MigrationLinter.Analyze(migration, "postgresql"), f => f.Code == "NATIVE_TRANSACTION_POLICY");
        var forwardOnly = migration with { DownSql = "" };
        Assert.Contains(MigrationLinter.Analyze(forwardOnly, "postgresql"), f => f.Code == "NO_DOWN");
    }

    [Theory]
    [InlineData("postgresql", "SQLDEPLOY_TEST_POSTGRES_CONNECTION")]
    [InlineData("mysql", "SQLDEPLOY_TEST_MYSQL_CONNECTION")]
    public async Task LiveVerifyStatusOrphanRepairAndResumableBackfill(string engine, string variable)
    {
        var configured = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrEmpty(configured)) return;
        var name = "fleet_" + Guid.NewGuid().ToString("N");
        await using var admin = TargetConnections.Create(engine, configured);
        await admin.OpenAsync();
        await admin.ExecuteAsync("CREATE DATABASE " + name);
        try
        {
            var value = new DbConnectionStringBuilder { ConnectionString=configured, ["Database"]=name }.ConnectionString;
            await using var connection = TargetConnections.Create(engine, value);
            await connection.OpenAsync();
            await connection.ExecuteAsync("CREATE TABLE accounts(id int PRIMARY KEY, old_value int)");
            var expand = Build(new("Expand", "0001", "public", "accounts", "new_value", "int", Engine:engine));
            var configuration = new ConfigurationBuilder().Build();
            var crypto = TestAppDb.NewCrypto();
            var target = new Target { Engine=engine, EncryptedConnectionString=crypto.Encrypt(value) };
            var status = new MigrationStatusService(crypto, configuration);
            var initial = Assert.Single((await status.BuildAsync([target], [expand])).Targets);
            Assert.Null(initial.Error);
            Assert.False(initial.HasHistoryTable);
            Assert.Equal(1, initial.Pending);
            var verify = new MigrationVerifyService(new MigrationRunner(new SqlExecutor()));
            var result = await verify.VerifyAsync(value, name, [expand], [expand.Version], "tester", engine);
            Assert.True(result.Passed, JsonSerializer.Serialize(result));
            Assert.True(result.UpChangedObjects > 0);
            await using (await NativeMigrations.LockAsync(connection, 5, default))
                await NativeMigrations.RunLockedAsync(connection, [expand], [expand.Version], "Up", "tester", default);
            var applied = Assert.Single((await status.BuildAsync([target], [expand])).Targets);
            Assert.Equal(1, applied.Applied);
            Assert.Equal("tester", applied.Cells[expand.Version].AppliedBy);
            Assert.Equal(1, Assert.Single((await status.BuildAsync([target], [])).Targets).Orphaned);
            var repair = new OrphanedHistoryService(configuration);
            var orphan = Assert.Single(await repair.PreviewAsync(value, [], default, engine));
            OrphanedHistorySelection[] selected = [new(orphan.Version, orphan.Revision)];
            await Assert.ThrowsAsync<InvalidOperationException>(() => repair.DeleteAsync(value, () => [expand], selected, default, engine));
            Assert.Equal(expand.Version, Assert.Single(await repair.DeleteAsync(value, () => [], selected, default, engine)));
            Assert.Empty(await repair.PreviewAsync(value, [], default, engine));

            await connection.ExecuteAsync("INSERT INTO accounts VALUES (-3,1,NULL),(2,2,90),(8,3,NULL)");
            var id = Guid.NewGuid();
            var fill = Build(new("Backfill", "0002", "public", "accounts", "new_value", KeyColumn:"id",
                SourceColumn:"old_value", BackfillId:id, BatchSize:1, Engine:engine));
            Assert.Empty(await NativeMigrationTemplates.CheckpointsAsync(engine, value, default));
            await connection.ExecuteAsync(fill.UpSql);
            await connection.ExecuteAsync(fill.UpSql);
            var actual = (await connection.QueryAsync<int>("SELECT new_value FROM accounts ORDER BY id")).ToArray();
            Assert.Equal(new[]{1,90,3}, actual);
            var checkpoint = JsonSerializer.SerializeToElement(Assert.Single(await NativeMigrationTemplates.CheckpointsAsync(engine, value, default)));
            Assert.Equal(id, checkpoint.GetProperty("id").GetGuid());
            Assert.Equal(2, checkpoint.GetProperty("rowsChanged").GetInt32());
            Assert.Equal("Completed", checkpoint.GetProperty("status").GetString());
        }
        finally { await admin.ExecuteAsync("DROP DATABASE " + name); }
    }

    // PostgreSQL rolls a failed script back. MySQL commits every DDL statement, so
    // the statements before the failure stay and the database must be inspected.
    [Theory]
    [InlineData("postgresql", "SQLDEPLOY_TEST_POSTGRES_CONNECTION", "Up")]
    [InlineData("postgresql", "SQLDEPLOY_TEST_POSTGRES_CONNECTION", "Down")]
    [InlineData("mysql", "SQLDEPLOY_TEST_MYSQL_CONNECTION", "Up")]
    [InlineData("mysql", "SQLDEPLOY_TEST_MYSQL_CONNECTION", "Down")]
    public async Task LiveFailedVerificationIsNotReportedAsVerified(string engine, string variable, string failing)
    {
        var configured = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrEmpty(configured)) return;
        var name = "fleet_" + Guid.NewGuid().ToString("N");
        await using var admin = TargetConnections.Create(engine, configured);
        await admin.OpenAsync();
        await admin.ExecuteAsync("CREATE DATABASE " + name);
        try
        {
            var value = new DbConnectionStringBuilder { ConnectionString = configured, ["Database"] = name }.ConnectionString;
            using var folder = new TempFolder();
            var mode = engine == "mysql" ? "-- +migrate Transaction External\n" : "";
            folder.Write("0001_fails.sql", mode + "-- +migrate Up\nCREATE TABLE first_table(id int);\n" + (failing == "Up" ? "DROP TABLE never_existed;\n" : "")
                + "-- +migrate Down\nDROP TABLE first_table;\n" + (failing == "Down" ? "DROP TABLE never_existed;\n" : ""));
            var migration = Assert.Single(new MigrationParser().Load(folder.Migrations));
            var verify = new MigrationVerifyService(new MigrationRunner(new SqlExecutor()));

            var result = await verify.VerifyAsync(value, name, [migration], ["0001"], "tester", engine);
            Assert.False(result.Passed, JsonSerializer.Serialize(result));
            Assert.Contains(result.Steps, step => step.Status == "Failed");
            await using var connection = TargetConnections.Create(engine, value);
            await connection.OpenAsync();
            var tables = await connection.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM information_schema.tables WHERE table_name = 'first_table'");
            // Up: only MySQL keeps the first statement. Down: only MySQL has already dropped the table.
            Assert.Equal((engine == "mysql") == (failing == "Up") ? 1 : 0, tables);

            // The database is not usable for another verification until someone has looked at it,
            // except after PostgreSQL has rolled everything back.
            var again = await verify.VerifyAsync(value, name, [migration], ["0001"], "tester", engine);
            Assert.False(again.Passed);
            Assert.Equal(engine == "postgresql" && failing == "Up", again.Steps.Any(step => step.Name == "Read schema before"));
        }
        finally { await admin.ExecuteAsync("DROP DATABASE " + name); }
    }
}
