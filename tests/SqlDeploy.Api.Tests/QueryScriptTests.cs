using Microsoft.AspNetCore.Mvc;
using SqlDeploy.Api.Controllers;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class QueryScriptTests
{
    [Theory]
    [InlineData("UPDATE dbo.Users SET Name = 'x'")]
    [InlineData("SELECT 1; SELECT 2;")]
    [InlineData("SELECT 1 SELECT 2")]
    [InlineData("SELECT 1 INTO #Items")]
    [InlineData("SELECT 1\nGO\nSELECT 2")]
    [InlineData("EXEC dbo.Example;")]
    public async Task CompareRejectsScriptsBeforeResolvingOrOpeningConnections(string sql)
    {
        using var app = new TestAppDb(); await using var db = app.CreateDbContext();
        var response = Assert.IsType<BadRequestObjectResult>(await new QueriesController(db, TestAppDb.NewCrypto(), new SqlExecutor())
            .Run(new([Guid.NewGuid(), Guid.NewGuid()], sql, Compare:true)));
        Assert.Contains("single read-only SELECT", System.Text.Json.JsonSerializer.Serialize(response.Value));
    }

    [Fact]
    public async Task CompareRequiresTwoDistinctTargetsAndAcceptsParameterizedSelects()
    {
        using var app = new TestAppDb(); await using var db = app.CreateDbContext();
        var controller = new QueriesController(db, TestAppDb.NewCrypto(), new SqlExecutor());
        var id = Guid.NewGuid();
        var response = Assert.IsType<BadRequestObjectResult>(await controller.Run(new([id, id], "SELECT 1", Compare:true)));
        Assert.Contains("two different connections", System.Text.Json.JsonSerializer.Serialize(response.Value));
        Assert.IsType<NotFoundObjectResult>(await controller.Run(new([id, Guid.NewGuid()], "WITH x AS (SELECT @id AS Id) SELECT * FROM x",
            ParameterDefinitions:[new("id", "Int")], Parameters:new() { ["id"] = System.Text.Json.JsonSerializer.SerializeToElement(1) }, Compare:true)));
    }

    [Theory]
    [InlineData("BEGIN TRAN; SELECT 1; COMMIT;")]
    [InlineData("EXEC dbo.Example;")]
    [InlineData("CREATE PROCEDURE dbo.Example AS SELECT 1;")]
    [InlineData("SELECT 1;\nGO\nSELECT 2;")]
    [InlineData("SELECT 1\nGO\nSELECT 2")]
    [InlineData("SELECT 1 SELECT 2")]
    [InlineData("SELECT 1\nGO")]
    public async Task ScriptsReachTargetResolutionInsteadOfTheSelectOnlyGuard(string sql)
    {
        using var app = new TestAppDb(); await using var db = app.CreateDbContext();
        var crypto = TestAppDb.NewCrypto();
        Assert.IsType<NotFoundObjectResult>(await new QueriesController(db, crypto, new SqlExecutor()).Run(new([Guid.NewGuid()], sql)));
        Assert.IsType<NotFoundResult>(await new TargetsController(db, crypto, new SqlExecutor()).Query(Guid.NewGuid(), new(sql)));
    }

    [Theory]
    [InlineData("SELECT 1", true)]
    [InlineData("SELECT 1;", true)]
    [InlineData("WITH x AS (SELECT 1 AS Id) SELECT * FROM x", true)]
    [InlineData("-- comment\nSELECT 'GO', '@local', [GO] FROM dbo.Items", true)]
    [InlineData("SELECT 1\nGO", false)]
    [InlineData("SELECT 1\nGO\nSELECT 2", false)]
    [InlineData("SELECT 1 SELECT 2", false)]
    [InlineData("SELECT 1 COMMIT", false)]
    [InlineData("SELECT 1 INTO #Items", false)]
    public void OnlyOneGuardedSelectCanUseReadAccess(string sql, bool expected)
        => Assert.Equal(expected, ReadOnlySqlGuard.IsSingleQuery(sql));

    [Theory]
    [InlineData(WorkspacePermission.View | WorkspacePermission.Query, "ReadWrite")]
    [InlineData(WorkspacePermission.All, "ReadOnly")]
    public async Task ScriptsCannotBypassWriteRoleOrCredentialRestrictions(WorkspacePermission permissions, string purpose)
    {
        using var app = new TestAppDb(); await using var db = app.CreateDbContext();
        var actor = Guid.NewGuid(); const string workspace = "project:script-test";
        var target = new Target { WorkspaceId = workspace };
        var profile = new ConnectionProfile { WorkspaceId = workspace, TargetId = target.Id, OwnerUserId = actor, Purpose = purpose };
        db.AddRange(target, profile); await db.SaveChangesAsync();
        db.ChangeTracker.Clear(); db.UseWorkspace(workspace, actor, permissions);
        var crypto = TestAppDb.NewCrypto();
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => new QueriesController(db, crypto, new SqlExecutor()).Run(new([target.Id], "BEGIN TRAN; SELECT 1; COMMIT;")));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => new TargetsController(db, crypto, new SqlExecutor()).Query(target.Id, new("EXEC dbo.Example")));
    }

    [Fact]
    public async Task SqlServerRunsProceduresLocalVariablesMultipleResultsAndMessagesAcrossBatches()
    {
        var connection = Environment.GetEnvironmentVariable("SQLDEPLOY_TEST_SQL_CONNECTION");
        if (string.IsNullOrEmpty(connection)) return;
        const string sql = """
            CREATE PROCEDURE #Example @input int AS
            BEGIN
              SET NOCOUNT ON;
              SELECT @input AS Value;
              SELECT N'second' AS Label;
            END;
            GO
            CREATE TABLE #Items (Id int);
            INSERT #Items VALUES (1), (2);
            GO
            DECLARE @local int = @value + 1;
            EXEC #Example @input = @local;
            SELECT COUNT(*) AS Items FROM #Items;
            PRINT N'Finished procedure';
            """;
        var (rendered, values) = QuerySqlParameters.Bind(sql, [new("value", "Int")], new() { ["value"] = System.Text.Json.JsonSerializer.SerializeToElement(41) });
        var result = await new SqlExecutor().ExecuteQueryScriptAsync(connection, rendered, values);
        Assert.True(result.Error is null, result.Error);
        Assert.Equal(3, result.ResultSets.Count);
        Assert.Equal(42, Assert.Single(result.ResultSets[0].Rows)[0]);
        Assert.Equal("second", Assert.Single(result.ResultSets[1].Rows)[0]);
        Assert.Equal(2, Assert.Single(result.ResultSets[2].Rows)[0]);
        Assert.Equal(2, result.RecordsAffected);
        Assert.Contains("Finished procedure", result.Messages);
    }

    [Fact]
    public async Task SqlServerKeepsParameterizedTemporaryTablesAndDatabaseContextAcrossBatches()
    {
        var connection = Environment.GetEnvironmentVariable("SQLDEPLOY_TEST_SQL_CONNECTION");
        if (string.IsNullOrEmpty(connection)) return;
        const string script = """
            SELECT @number AS Amount, @text AS Label, @optional AS Optional INTO #Values;
            USE tempdb;
            GO
            SELECT Amount, Label, Optional FROM #Values;
            SELECT DB_NAME() AS DatabaseName;
            """;
        var (sql, values) = QuerySqlParameters.Bind(script, [new("number", "Decimal"), new("text", "NVarChar"), new("optional", "Int", Required:false)],
            new() { ["number"] = System.Text.Json.JsonSerializer.SerializeToElement(123456789.123456789m), ["text"] = System.Text.Json.JsonSerializer.SerializeToElement("O'Brien'; DROP TABLE #Values --") });
        var result = await new SqlExecutor().ExecuteQueryScriptAsync(connection, sql, values);
        Assert.True(result.Error is null, result.Error);
        Assert.Equal(new object?[] { 123456789.123456789m, "O'Brien'; DROP TABLE #Values --", null }, Assert.Single(result.ResultSets[0].Rows));
        Assert.Equal("tempdb", Assert.Single(result.ResultSets[1].Rows)[0]);
    }

    [Fact]
    public async Task SqlServerInteractiveEndpointsReturnEveryResultSetWithoutSemicolons()
    {
        var connection = Environment.GetEnvironmentVariable("SQLDEPLOY_TEST_SQL_CONNECTION");
        if (string.IsNullOrEmpty(connection)) return;
        using var app = new TestAppDb(); await using var db = app.CreateDbContext();
        var crypto = TestAppDb.NewCrypto();
        var target = new Target { Name = "Script target", EncryptedConnectionString = crypto.Encrypt(connection) };
        db.Targets.Add(target); await db.SaveChangesAsync();
        var multi = Assert.IsType<QueryTargetResultView[]>(Assert.IsType<OkObjectResult>(await new QueriesController(db, crypto, new SqlExecutor()).Run(new([target.Id], "SELECT 1 AS Id\nGO\nSELECT 2 AS Id"))).Value);
        var result = Assert.Single(multi);
        Assert.Null(result.Error);
        Assert.Equal(2, result.Result!.ResultSets!.Length);
        Assert.Equal(1, result.Result.RowCount);
        Assert.Equal(2, Assert.Single(result.Result.ResultSets[1].Rows)[0]);

        var single = Assert.IsType<QueryResultView>(Assert.IsType<OkObjectResult>(await new TargetsController(db, crypto, new SqlExecutor()).Query(target.Id, new("SELECT 3 AS Id SELECT 4 AS Id"))).Value);
        Assert.Null(single.Error);
        Assert.Equal(2, single.ResultSets!.Length);
        Assert.Equal(4, Assert.Single(single.ResultSets[1].Rows)[0]);
    }

    [Theory]
    [InlineData("COMMIT;", 1, false)]
    [InlineData("ROLLBACK;", 0, false)]
    [InlineData("", 0, true)]
    [InlineData("THROW 50000, 'expected script failure', 1;", 0, true)]
    public async Task SqlServerHonorsTransactionControlAndReturnsPartialResults(string ending, int expectedRows, bool cleanupNotice)
    {
        var connection = Environment.GetEnvironmentVariable("SQLDEPLOY_TEST_SQL_CONNECTION");
        if (string.IsNullOrEmpty(connection)) return;
        var table = "[dbo].[QueryScript_" + Guid.NewGuid().ToString("N") + "]";
        var executor = new SqlExecutor();
        try {
            var result = await executor.ExecuteQueryScriptAsync(connection, $"CREATE TABLE {table} (Id int);\nGO\nBEGIN TRAN; INSERT {table} VALUES (1); SELECT Id FROM {table};\nGO\n{ending}");
            Assert.Equal(1, Assert.Single(Assert.Single(result.ResultSets).Rows)[0]);
            if (ending.StartsWith("THROW")) Assert.Contains("expected script failure", result.Error);
            else Assert.Null(result.Error);
            Assert.Equal(cleanupNotice, result.Messages.Any(message => message.Contains("open transaction was rolled back")));
            var persisted = await executor.ExecuteQueryAsync(connection, $"SELECT COUNT(*) FROM {table}");
            Assert.Equal(expectedRows, Assert.Single(persisted.Rows)[0]);
        } finally { await executor.ExecuteQueryScriptAsync(connection, $"DROP TABLE IF EXISTS {table}"); }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1000)]
    [InlineData(1001)]
    [InlineData(2501)]
    public async Task SqlServerSelectReturnsAllRows(int rowCount)
    {
        var connection = Environment.GetEnvironmentVariable("SQLDEPLOY_TEST_SQL_CONNECTION");
        if (string.IsNullOrEmpty(connection)) return;
        const string query = """
            WITH Numbers AS (
                SELECT 1 AS Id WHERE @count > 0
                UNION ALL SELECT Id + 1 FROM Numbers WHERE Id < @count
            )
            SELECT Id FROM Numbers ORDER BY Id OPTION (MAXRECURSION 0);
            """;
        var (sql, values) = QuerySqlParameters.Bind(query, [new("count", "Int")],
            new() { ["count"] = System.Text.Json.JsonSerializer.SerializeToElement(rowCount) });
        var result = await new SqlExecutor().ExecuteQueryAsync(connection, sql, values);
        Assert.Equal(new[] { "Id" }, result.Columns);
        Assert.Equal(Enumerable.Range(1, rowCount), result.Rows.Select(row => Assert.IsType<int>(row[0])));
        Assert.False(result.Truncated);
    }

    [Fact]
    public async Task SqlServerQueryAndComparisonEndpointsReturnMoreThanOneThousandRows()
    {
        var connection = Environment.GetEnvironmentVariable("SQLDEPLOY_TEST_SQL_CONNECTION");
        if (string.IsNullOrEmpty(connection)) return;
        using var app = new TestAppDb(); await using var db = app.CreateDbContext();
        var crypto = TestAppDb.NewCrypto();
        var first = new Target { Name = "First", EncryptedConnectionString = crypto.Encrypt(connection) };
        var second = new Target { Name = "Second", EncryptedConnectionString = crypto.Encrypt(connection) };
        db.Targets.AddRange(first, second); await db.SaveChangesAsync();
        const string sql = "WITH Numbers AS (SELECT 1 AS Id UNION ALL SELECT Id + 1 FROM Numbers WHERE Id < 2501) SELECT Id FROM Numbers ORDER BY Id OPTION (MAXRECURSION 0);";
        var single = Assert.IsType<QueryResultView>(Assert.IsType<OkObjectResult>(await new TargetsController(db, crypto, new SqlExecutor()).Query(first.Id, new(sql))).Value);
        Assert.Equal(2501, single.RowCount);
        Assert.Equal(2501, single.Rows[^1][0]);
        Assert.False(single.Truncated);
        var compared = Assert.IsType<QueryTargetResultView[]>(Assert.IsType<OkObjectResult>(await new QueriesController(db, crypto, new SqlExecutor()).Run(new([first.Id, second.Id], sql, Compare:true))).Value);
        Assert.Equal(2, compared.Length);
        Assert.All(compared, item => {
            Assert.Null(item.Error);
            Assert.Equal(2501, item.Result!.RowCount);
            Assert.Equal(2501, item.Result.Rows[^1][0]);
            Assert.False(item.Result.Truncated);
        });
    }

    [Fact]
    public async Task SqlServerReturnsAllScriptRowsAndStopsAfterAnError()
    {
        var connection = Environment.GetEnvironmentVariable("SQLDEPLOY_TEST_SQL_CONNECTION");
        if (string.IsNullOrEmpty(connection)) return;
        var table = "[dbo].[QueryScript_" + Guid.NewGuid().ToString("N") + "]";
        var executor = new SqlExecutor();
        try {
            var result = await executor.ExecuteQueryScriptAsync(connection, $"""
                CREATE TABLE {table} (Id int);
                BEGIN TRAN;
                WITH Numbers AS (SELECT 1 AS Id UNION ALL SELECT Id + 1 FROM Numbers WHERE Id < 2501)
                SELECT Id FROM Numbers ORDER BY Id OPTION (MAXRECURSION 0);
                GO
                INSERT {table} VALUES (1);
                COMMIT;
                SELECT 2 AS AnotherResult;
                GO
                THROW 50000, 'stop here', 1;
                GO
                INSERT {table} VALUES (3);
                """);
            Assert.Contains("stop here", result.Error);
            Assert.Equal(2, result.ResultSets.Count);
            Assert.Equal(Enumerable.Range(1, 2501), result.ResultSets[0].Rows.Select(row => Assert.IsType<int>(row[0])));
            Assert.False(result.ResultSets[0].Truncated);
            Assert.Equal(2, Assert.Single(result.ResultSets[1].Rows)[0]);
            Assert.False(result.ResultSets[1].Truncated);
            var persisted = await executor.ExecuteQueryAsync(connection, $"SELECT Id FROM {table}");
            Assert.Equal(1, Assert.Single(persisted.Rows)[0]);
        } finally { await executor.ExecuteQueryScriptAsync(connection, $"DROP TABLE IF EXISTS {table}"); }
    }
}
