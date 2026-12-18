using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using SqlDeploy.Api.Controllers;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class QueryBatchOutcomeTests
{
    [Fact]
    public void BatchMessageSnapshotsRetainRepeatedMessagesWithoutIncludingEarlierOutput()
    {
        var output = new SqlOutputBuffer(null);
        output.Add("First batch");
        var start = output.Count;
        output.Add("Repeated warning"); output.Add("Repeated warning");
        var batchMessages = output.Snapshot(start);
        output.Add("Connection cleanup");
        Assert.Equal(new[] { "Repeated warning", "Repeated warning" }, batchMessages);
        Assert.Equal(new[] { "First batch", "Repeated warning", "Repeated warning", "Connection cleanup" }, output.Finish());
    }

    [Theory]
    [InlineData("\nSELECT 1;\nGO 2\n\nSELECT 2;\n", 1, 2, 4, 5)]
    [InlineData("\r\nSELECT 1;\r\nGO 2\r\n\r\nSELECT 2;\r\n", 1, 2, 4, 5)]
    [InlineData("GO\nSELECT 'a\nGO\nb';\nGO 2\nSELECT 2;", 2, 4, 6, 6)]
    public void SourceLinesSurviveBlankLinesRepeatedBatchesAndQuotedGo(string sql, int firstStart, int firstEnd, int lastStart, int lastEnd)
    {
        var batches = SqlBatchSplitter.SplitWithLines(sql);
        Assert.Equal(3, batches.Count);
        Assert.Equal((firstStart, firstEnd), (batches[0].StartLine, batches[0].EndLine));
        Assert.Equal(batches[0], batches[1]);
        Assert.Equal((lastStart, lastEnd), (batches[2].StartLine, batches[2].EndLine));
    }

    [Theory]
    [InlineData(1, 0, 8)]
    [InlineData(3, 2, 8)]
    [InlineData(5, 2, 10)]
    [InlineData(0, 0, null)]
    [InlineData(1, 2, null)]
    [InlineData(20, 0, null)]
    public void FailureMapsBatchLinesAndExcludesInjectedOrUnknownLocations(int reported, int injected, int? expected)
    {
        var outcome = SqlBatchOutcome.Failure(new("SELECT 1;\nTHROW;", 8, 10), 2, 25, "Failed", reported, injectedLines:injected);
        Assert.False(outcome.Succeeded);
        Assert.Equal(expected, outcome.ErrorLine);
        Assert.Equal(2, outcome.BatchNumber);
        Assert.Null(outcome.ProcedureLine);
    }

    [Fact]
    public void ProcedureLineDoesNotPretendToBeAScriptLine()
    {
        var outcome = SqlBatchOutcome.Failure(new("EXEC dbo.Report;", 20, 20), 3, 5, "Failed", 42, "Report", injectedLines:2);
        Assert.Null(outcome.ErrorLine);
        Assert.Equal("Report", outcome.Procedure);
        Assert.Equal(42, outcome.ProcedureLine);
    }

    [Fact]
    public async Task StreamFlushesBatchBeforeCompletionAndSerializesConcurrentTargets()
    {
        var services = new ServiceCollection(); services.AddLogging(); services.AddControllers();
        using var provider = services.BuildServiceProvider();
        var http = new DefaultHttpContext { RequestServices = provider };
        using var body = new MemoryStream(); http.Response.Body = body;
        var reported = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = new QueryEventStreamResult(async report => {
            await Task.WhenAll(Enumerable.Range(1, 3).Select(number => report(new("batch", Guid.NewGuid(), "Target " + number,
                Batch:new(number, number, number, true, 1, Messages:["Batch " + number])))));
            reported.SetResult();
            await finish.Task;
            return Array.Empty<QueryTargetResultView>();
        });
        var execution = result.ExecuteResultAsync(new ActionContext { HttpContext = http });
        try {
            await reported.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(execution.IsCompleted);
            var lines = System.Text.Encoding.UTF8.GetString(body.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(3, lines.Length);
            Assert.All(lines, line => Assert.Equal("batch", JsonDocument.Parse(line).RootElement.GetProperty("type").GetString()));
            Assert.All(lines, line => {
                var batch = JsonDocument.Parse(line).RootElement.GetProperty("batch");
                Assert.Equal("Batch " + batch.GetProperty("batchNumber").GetInt32(), batch.GetProperty("messages")[0].GetString());
            });
        } finally { finish.TrySetResult(); }
        await execution;
        var last = System.Text.Encoding.UTF8.GetString(body.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries).Last();
        Assert.Equal("complete", JsonDocument.Parse(last).RootElement.GetProperty("type").GetString());
        Assert.Equal(QueryEventStreamResult.ContentType, http.Response.ContentType);
    }

    [Fact]
    public async Task ControllerValidatesBeforeStreamingAndKeepsJsonClientsCompatible()
    {
        using var database = new TestAppDb(); await using var db = database.CreateDbContext();
        var crypto = TestAppDb.NewCrypto();
        // An invalid connection string fails locally without contacting SQL Server.
        var target = new Target { Name = "Unavailable", EncryptedConnectionString = crypto.Encrypt("invalid connection string") };
        db.Targets.Add(target); await db.SaveChangesAsync();
        var services = new ServiceCollection(); services.AddLogging(); services.AddControllers();
        using var provider = services.BuildServiceProvider();
        var http = new DefaultHttpContext { RequestServices = provider };
        using var body = new MemoryStream(); http.Response.Body = body;
        http.Request.Headers.Accept = QueryEventStreamResult.ContentType;
        var controller = new QueriesController(db, crypto, new SqlExecutor()) { ControllerContext = new() { HttpContext = http } };
        Assert.IsType<BadRequestObjectResult>(await controller.Run(new([target.Id], " \n\t")));
        Assert.IsType<NotFoundObjectResult>(await controller.Run(new([Guid.NewGuid()], "SELECT 1")));
        var stream = Assert.IsType<QueryEventStreamResult>(await controller.Run(new([target.Id], "SELECT 1")));
        await stream.ExecuteResultAsync(new ActionContext { HttpContext = http });
        var events = System.Text.Encoding.UTF8.GetString(body.ToArray()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonDocument.Parse(line).RootElement).ToArray();
        Assert.Equal(new[] { "batch", "target", "complete" }, events.Select(item => item.GetProperty("type").GetString()));
        Assert.False(events[0].GetProperty("batch").GetProperty("succeeded").GetBoolean());
        Assert.Equal(JsonValueKind.Null, events[0].GetProperty("batch").GetProperty("errorLine").ValueKind);
        http.Request.Headers.Accept = "application/json";
        var json = Assert.IsType<OkObjectResult>(await controller.Run(new([target.Id], "SELECT 1")));
        Assert.NotNull(Assert.Single(Assert.IsType<QueryTargetResultView[]>(json.Value)).Error);
        Assert.IsType<BadRequestObjectResult>(await new TargetsController(db, crypto, new SqlExecutor()).Query(target.Id, new("SELECT 1")));
    }

    [Fact]
    public async Task SqlServerAssociatesMessagesWithSucceededAndFailedBatchesBeforeStreaming()
    {
        var connection = Environment.GetEnvironmentVariable("SQLDEPLOY_TEST_SQL_CONNECTION");
        if (string.IsNullOrEmpty(connection)) return;
        var reported = new List<SqlBatchOutcome>();
        var result = await new SqlExecutor().ExecuteQueryScriptAsync(connection,
            "BEGIN TRAN; PRINT N'First batch';\nGO\nPRINT N'Repeated warning'; PRINT N'Repeated warning'; THROW 50000, 'expected failure', 1;\nGO\nPRINT N'Not executed';",
            batchCompleted:batch => { reported.Add(batch); return Task.CompletedTask; });
        Assert.Equal(2, reported.Count);
        Assert.Equal(result.Batches, reported);
        Assert.True(reported[0].Succeeded); Assert.False(reported[1].Succeeded);
        Assert.Equal(new[] { "First batch" }, reported[0].Messages);
        Assert.Equal(new[] { "Repeated warning", "Repeated warning" }, reported[1].Messages);
        Assert.Equal(new[] { "First batch", "Repeated warning", "Repeated warning",
            "An open transaction was rolled back when the script ended. Include COMMIT in the same run to persist it." }, result.Messages);
    }

    [Fact]
    public async Task SqlServerReportsCompletedBatchesBeforeFailureAndKeepsOriginalParameterizedErrorLine()
    {
        var connection = Environment.GetEnvironmentVariable("SQLDEPLOY_TEST_SQL_CONNECTION");
        if (string.IsNullOrEmpty(connection)) return;
        var sql = "SELECT @value AS Id;\nGO\nSELECT @value AS Id;\nTHROW 50000, 'expected batch failure', 1;\nGO\nSELECT 999;";
        var (bound, parameters) = QuerySqlParameters.Bind(sql, [new("value", "Int")],
            new() { ["value"] = JsonSerializer.SerializeToElement(7) });
        var reported = new List<SqlBatchOutcome>();
        var result = await new SqlExecutor().ExecuteQueryScriptAsync(connection, bound, parameters,
            batchCompleted:batch => { reported.Add(batch); return Task.CompletedTask; });
        Assert.Equal(2, result.Batches.Count);
        Assert.Equal(result.Batches, reported);
        Assert.True(result.Batches[0].Succeeded);
        Assert.False(result.Batches[1].Succeeded);
        Assert.Equal((3, 4), (result.Batches[1].StartLine, result.Batches[1].EndLine));
        Assert.Equal(4, result.Batches[1].ErrorLine);
        Assert.Equal(2, result.ResultSets.Count);
        Assert.All(result.ResultSets, set => Assert.Equal(7, Assert.Single(set.Rows)[0]));
    }
}
