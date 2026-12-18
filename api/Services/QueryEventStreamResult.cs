using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

public record QueryExecutionEvent(string Type, Guid? TargetId = null, string? TargetName = null,
    SqlBatchOutcome? Batch = null, QueryTargetResultView? Result = null, QueryTargetResultView[]? Results = null, string? Message = null);

// SQL work still runs concurrently per target. Serialize response writes so
// events from different connections cannot interleave within one JSON line.
internal sealed class QueryEventStreamResult(Func<Func<QueryExecutionEvent, Task>, Task<QueryTargetResultView[]>> execute) : IActionResult
{
    public const string ContentType = "application/x-ndjson";

    public async Task ExecuteResultAsync(ActionContext context)
    {
        var http = context.HttpContext;
        var response = http.Response;
        var ct = http.RequestAborted;
        var options = http.RequestServices.GetRequiredService<IOptions<JsonOptions>>().Value.JsonSerializerOptions;
        response.ContentType = ContentType;
        response.Headers.CacheControl = "no-store";
        response.Headers["X-Accel-Buffering"] = "no";
        http.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        using var writer = new SemaphoreSlim(1);

        async Task Report(QueryExecutionEvent value)
        {
            await writer.WaitAsync(ct);
            try {
                await response.WriteAsync(JsonSerializer.Serialize(value, options) + "\n", ct);
                await response.Body.FlushAsync(ct);
            } finally { writer.Release(); }
        }

        await response.StartAsync(ct);
        try {
            await execute(Report);
            await Report(new("complete"));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception exception) when (!ct.IsCancellationRequested) {
            http.RequestServices.GetRequiredService<ILogger<QueryEventStreamResult>>().LogError(exception, "Query event stream failed");
            await Report(new("error", Message:"Execution ended before all results could be returned. Check the completed batch outcomes before running SQL again."));
        }
    }
}
