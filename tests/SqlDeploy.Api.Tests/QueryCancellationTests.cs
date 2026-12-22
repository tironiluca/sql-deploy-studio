using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using SqlDeploy.Api.Controllers;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class QueryCancellationTests
{
    [Fact]
    public async Task CancelledQueriesNeverOpenConnectionsOrReportFailedBatches()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var executor = new SqlExecutor();
        var reported = new List<SqlBatchOutcome>();
        Task Report(SqlBatchOutcome batch) { reported.Add(batch); return Task.CompletedTask; }
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => executor.ExecuteQueryAsync("invalid connection string", "SELECT 1", ct:cancellation.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => executor.ExecuteReadOnlyQueryWithOutcomeAsync("invalid connection string", "SELECT 1", ct:cancellation.Token, batchCompleted:Report));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => executor.ExecuteQueryScriptAsync("invalid connection string", "SELECT 1;\nGO\nSELECT 2;", ct:cancellation.Token, batchCompleted:Report));
        Assert.Empty(reported);
    }

    [Theory]
    [InlineData("application/json")]
    [InlineData(QueryEventStreamResult.ContentType)]
    public async Task CancelledRequestStopsBeforeTargetResolutionAndHistory(string accept)
    {
        using var database = new TestAppDb(); await using var db = database.CreateDbContext();
        using var cancellation = new CancellationTokenSource(); cancellation.Cancel();
        var http = new DefaultHttpContext { RequestAborted = cancellation.Token };
        http.Request.Headers.Accept = accept;
        var controller = new QueriesController(db, TestAppDb.NewCrypto(), new SqlExecutor()) {
            ControllerContext = new() { HttpContext = http }
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => controller.Run(new([Guid.NewGuid()], "SELECT 1", RecordHistory:true)));
        Assert.Empty(db.QueryHistory);
    }

    [Fact]
    public async Task AbortedStreamRetainsCompletedEventsWithoutReportingSuccessOrFailure()
    {
        var services = new ServiceCollection(); services.AddLogging(); services.AddControllers();
        using var provider = services.BuildServiceProvider();
        using var cancellation = new CancellationTokenSource();
        using var body = new MemoryStream();
        var http = new DefaultHttpContext { RequestServices = provider, RequestAborted = cancellation.Token };
        http.Response.Body = body;
        var reported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stream = new QueryEventStreamResult(async report => {
            await report(new("batch", Guid.NewGuid(), "Development", Batch:new(1, 1, 1, true, 1)));
            reported.SetResult();
            await Task.Delay(Timeout.Infinite, cancellation.Token);
            return Array.Empty<QueryTargetResultView>();
        });
        var execution = stream.ExecuteResultAsync(new ActionContext { HttpContext = http });
        await reported.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();
        await execution.WaitAsync(TimeSpan.FromSeconds(5));
        var output = Encoding.UTF8.GetString(body.ToArray());
        Assert.Contains("\"type\":\"batch\"", output);
        Assert.DoesNotContain("\"type\":\"complete\"", output);
        Assert.DoesNotContain("\"type\":\"error\"", output);
    }

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task SqlServerCancellationInterruptsCommandSkipsLaterBatchesAndRollsBackOpenTransaction()
    {
        var connection = SqlServerQualification.Connection;
        var table = "[dbo].[QueryCancellation_" + Guid.NewGuid().ToString("N") + "]";
        var executor = new SqlExecutor();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var reported = new List<SqlBatchOutcome>();
        try {
            await executor.ExecuteQueryScriptAsync(connection, $"CREATE TABLE {table} (Id int);");
            var execution = executor.ExecuteQueryScriptAsync(connection, $"""
                INSERT {table} VALUES (1);
                GO
                BEGIN TRAN; INSERT {table} VALUES (2);
                GO
                WAITFOR DELAY '00:00:30';
                GO
                COMMIT; INSERT {table} VALUES (3);
                """, ct:cancellation.Token, batchCompleted:batch => {
                    reported.Add(batch);
                    if (batch.BatchNumber == 2) cancellation.CancelAfter(TimeSpan.FromMilliseconds(250));
                    return Task.CompletedTask;
                });
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => execution.WaitAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal(2, reported.Count);
            Assert.All(reported, batch => Assert.True(batch.Succeeded));
            var persisted = await executor.ExecuteQueryAsync(connection, $"SELECT Id FROM {table};");
            Assert.Equal(1, Assert.Single(Assert.Single(persisted.Rows)));
        } finally {
            cancellation.Cancel();
            await executor.ExecuteQueryScriptAsync(connection, $"DROP TABLE IF EXISTS {table};");
        }
    }

    // SqlClient ignores a token while an async batch that has already sent a
    // message is running, so progress messages used to make a run unstoppable.
    [SqlServerTheory]
    [Trait("Qualification", "SqlServer")]
    [InlineData("query")]
    [InlineData("migration")]
    public async Task SqlServerCancellationStopsABatchThatReportsProgressMessages(string path)
    {
        await using var database = await MigrationIntegritySqlTests.Database.CreateAsync(SqlServerQualification.Connection);
        await database.ExecuteAsync("CREATE TABLE dbo.Progress (Id int);");
        const string script = """
            DECLARE @i int = 0;
            WHILE @i < 100
            BEGIN
                INSERT dbo.Progress VALUES (@i);
                RAISERROR (N'row written', 10, 1) WITH NOWAIT;
                WAITFOR DELAY '00:00:00.100';
                SET @i += 1;
            END;
            """;
        var executor = new SqlExecutor();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        var stopped = System.Diagnostics.Stopwatch.StartNew();
        if (path == "query")
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => executor.ExecuteQueryScriptAsync(database.ConnectionString, script, ct: cancellation.Token));
        else
        {
            await using var connection = new Microsoft.Data.SqlClient.SqlConnection(database.ConnectionString);
            await connection.OpenAsync();
            Assert.False((await executor.ExecuteOnConnectionAsync(connection, null, script, compileOnly: false, timeoutSeconds: 60, cancellation.Token)).Ok);
        }
        Assert.InRange(stopped.Elapsed, TimeSpan.FromSeconds(0.9), TimeSpan.FromSeconds(5));
        var written = await database.ScalarAsync("SELECT COUNT(*) FROM dbo.Progress");
        Assert.InRange(written, 1, 60);
        await Task.Delay(500);
        Assert.Equal(written, await database.ScalarAsync("SELECT COUNT(*) FROM dbo.Progress"));
    }
}
