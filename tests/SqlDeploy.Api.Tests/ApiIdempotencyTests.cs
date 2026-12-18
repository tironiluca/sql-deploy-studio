using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;
public sealed class ApiIdempotencyTests
{
    private static DefaultHttpContext Http(){var http=new DefaultHttpContext();http.Request.Headers["Idempotency-Key"]="ci:run";return http;}
    [Fact]
    public async Task ConcurrentIdenticalSubmissionsCommitOneResourceAndPropertyOrderDoesNotChangeTheFingerprint()
    {
        using var folder=new TempFolder();var options=new DbContextOptionsBuilder<AppDbContext>().UseSqlite("Data Source="+Path.Combine(folder.Path,"idempotency.db")).Options;
        await using(var db=new AppDbContext(options))await db.Database.EnsureCreatedAsync();
        var actor=Guid.NewGuid();var arrived=0;var gate=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ids=await Task.WhenAll(Enumerable.Range(0,5).Select(async index=>{
            await using var db=new AppDbContext(options);db.UseWorkspace("project:test",actor);
            var request=JsonSerializer.Deserialize<JsonElement>(index%2==0?"{\"a\":1,\"b\":2}":"{\"b\":2,\"a\":1}");
            var submission=await ApiIdempotency.BeginAsync(db,Http(),"deployments",request);if(Interlocked.Increment(ref arrived)==5)gate.SetResult();await gate.Task;
            var deployment=new Deployment();db.Deployments.Add(deployment);return await submission.CommitAsync(deployment.Id);
        }));
        Assert.Single(ids.Distinct());await using var check=new AppDbContext(options);Assert.Equal(1,await check.Deployments.CountAsync());Assert.Equal(1,await check.ApiSubmissions.CountAsync());
        check.UseWorkspace("project:test",actor);
        await Assert.ThrowsAsync<IdempotencyConflictException>(()=>ApiIdempotency.BeginAsync(check,Http(),"deployments",new{a=99,b=2}));
    }
}
