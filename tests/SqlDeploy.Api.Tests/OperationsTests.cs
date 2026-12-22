using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SqlDeploy.Api.Controllers;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class OperationsMetricTests
{
    [Fact]
    public async Task HostSamplerSeparatesExpiredClaimsFromActiveWorkWithoutProbingTargets()
    {
        using var factory=new TestAppDb();var now=DateTime.UtcNow;var first=new Deployment{Status="Running"};var second=new Deployment{Status="Running"};
        await using(var seed=factory.CreateDbContext()){seed.AddRange(first,second,new Deployment{Status="Queued"},new DeploymentAttempt{DeploymentId=first.Id,State="Running",LeaseExpiresAtUtc=now.AddMinutes(-1)},new DeploymentAttempt{DeploymentId=second.Id,State="Running",LeaseExpiresAtUtc=now.AddMinutes(1)},new Target{EncryptedConnectionString="invalid-secret-never-probed"});await seed.SaveChangesAsync();}
        using var telemetry=new OperationsTelemetry();using var worker=new OperationsTelemetryWorker(factory,telemetry,NullLogger<OperationsTelemetryWorker>.Instance);await worker.SampleAsync(now);var sample=telemetry.Sample!;Assert.Equal(now,sample.SampledAtUtc);var queue=sample.Queues.Single(q=>q.Kind=="deployment");Assert.Equal(1,queue.Queued);Assert.Equal(2,queue.Active);Assert.Equal(1,queue.ExpiredClaims);Assert.Null(sample.Queues.Single(q=>q.Kind=="polling").ExpiredClaims);
    }
    [Fact]
    public async Task SharedPollingReportsActiveRunsWithoutALiveClaim()
    {
        using var factory=new TestAppDb();var now=DateTime.UtcNow;
        await using(var seed=factory.CreateDbContext())
        {
            var target=new Target{EncryptedConnectionString="unused"};seed.Add(target);
            SchemaPollingRun Run(string status,string? token){var task=new SchemaPollingTask{TargetId=target.Id,RepositoryUrl="file:///unused",Branch="main"};seed.Add(task);return new SchemaPollingRun{TaskId=task.Id,Status=status,ClaimToken=token};}
            seed.AddRange(Run("Capturing","live"),Run("Pushing","expired"),Run("Publishing",null),Run("Pending",null));
            seed.AddRange(new WorkClaim{Resource="poll-run/a",Token="live",Owner="test",AcquiredAtUtc=now,ExpiresAtUtc=now.AddMinutes(1)},new WorkClaim{Resource="poll-run/b",Token="expired",Owner="test",AcquiredAtUtc=now.AddMinutes(-2),ExpiresAtUtc=now.AddMinutes(-1)});
            await seed.SaveChangesAsync();
        }
        using var telemetry=new OperationsTelemetry();
        using var worker=new OperationsTelemetryWorker(factory,telemetry,NullLogger<OperationsTelemetryWorker>.Instance,new WorkClaims(factory,true,TimeSpan.FromSeconds(30),null));
        await worker.SampleAsync(now);
        var queue=telemetry.Sample!.Queues.Single(q=>q.Kind=="polling");Assert.Equal(3,queue.Active);Assert.Equal(2,queue.ExpiredClaims);
    }
    [Fact]
    public void DistributionsExcludeUnknownNegativeAndNonfiniteValues()
    {
        Assert.Equal(new OperationDistribution(0,null,null,null,null),OperationStatistics.Summarize([double.NaN,double.PositiveInfinity,-1]));
        var result=OperationStatistics.Summarize(Enumerable.Range(1,20).Select(n=>(double)n));Assert.Equal(10,result.P50Milliseconds);Assert.Equal(19,result.P95Milliseconds);Assert.Equal(10.5,result.AverageMilliseconds);
    }
    [Fact]
    public void MetricsUseBoundedLabelsAndAttemptSpansUseStoredCorrelation()
    {
        var measurements=new ConcurrentBag<(string Name,KeyValuePair<string,object?>[] Tags)>();using var listener=new MeterListener();
        listener.InstrumentPublished=(instrument,observer)=>{if(instrument.Meter.Name==OperationsTelemetry.MeterName)observer.EnableMeasurementEvents(instrument);};
        listener.SetMeasurementEventCallback<double>((instrument,_,tags,_)=>measurements.Add((instrument.Name,tags.ToArray())));listener.SetMeasurementEventCallback<long>((instrument,_,tags,_)=>measurements.Add((instrument.Name,tags.ToArray())));listener.Start();
        using var telemetry=new OperationsTelemetry();telemetry.Update(new(DateTime.UtcNow,[new("deployment",3,2,1)],4,5));OperationsTelemetry.RecordQueue(123);OperationsTelemetry.RecordValidation(42,"native secret phase","native secret error");listener.RecordObservableInstruments();
        Assert.Contains(measurements,m=>m.Name=="sql_deploy.queue.depth");Assert.Contains(measurements,m=>m.Name=="sql_deploy.queue.wait");Assert.All(measurements.SelectMany(m=>m.Tags),tag=>{Assert.Contains(tag.Key,new[]{"kind","phase","outcome"});Assert.DoesNotContain("secret",tag.Value?.ToString() ?? "");});
        using var activities=new ActivityListener{ShouldListenTo=source=>source.Name==OperationsTelemetry.MeterName,Sample=(ref ActivityCreationOptions<ActivityContext> _)=>ActivitySamplingResult.AllData};ActivitySource.AddActivityListener(activities);
        var attempt=new DeploymentAttempt{CorrelationId=Guid.NewGuid().ToString("N"),DeploymentId=Guid.NewGuid()};using var activity=OperationsTelemetry.StartAttempt(attempt);Assert.NotNull(activity);Assert.Equal(attempt.CorrelationId,activity.TraceId.ToString());Assert.Equal(attempt.Id.ToString(),activity.GetTagItem("attempt.id"));
    }
    [Fact]
    public async Task QueueWaitStartsAtQueueEntryAndSurvivesAClaimFromAnotherWorker()
    {
        using var factory=new TestAppDb();var deployment=new Deployment{Status="Queued",CreatedAt=DateTime.UtcNow.AddDays(-1)};DateTime queued;
        await using(var seed=factory.CreateDbContext()){seed.Deployments.Add(deployment);await seed.SaveChangesAsync();queued=deployment.QueuedAtUtc!.Value;}
        var store=new DeploymentWorkStore(factory,new ConfigurationBuilder().Build());var attempt=await store.ClaimAsync("another-worker",queued.AddSeconds(12));Assert.NotNull(attempt);Assert.Equal(12000,attempt.QueueWaitMilliseconds);Assert.Equal(32,attempt.CorrelationId.Length);
        await using var check=factory.CreateDbContext();Assert.Equal(attempt.CorrelationId,(await check.DeploymentAttempts.SingleAsync()).CorrelationId);
    }
}

public sealed partial class WorkspaceHttpTests
{
    [Fact]
    public async Task OperationalReportExcludesPayloadsAndRechecksEveryTargetEnvironment()
    {
        using var database=new TestAppDb();using var folder=new TempFolder();await using var app=await StartApp(database,folder,TestAppDb.NewCrypto());
        try{
            var address=app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();using var alice=new HttpClient{BaseAddress=new(address)};alice.DefaultRequestHeaders.Add("X-Test-User","Alice");using var bob=new HttpClient{BaseAddress=new(address)};bob.DefaultRequestHeaders.Add("X-Test-User","Bob");await bob.GetAsync("/api/workspace/session");
            var response=await alice.PostAsJsonAsync("/api/workspace/projects",new{name="Operations project"});response.EnsureSuccessStatusCode();var scope=(await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("workspaceId").GetString()!;alice.DefaultRequestHeaders.Add("X-SqlDeploy-Workspace",scope);(await alice.PutAsJsonAsync("/api/workspace/members",new{userName="Bob",role="QueryUser"})).EnsureSuccessStatusCode();bob.DefaultRequestHeaders.Add("X-SqlDeploy-Workspace",scope);
            var now=DateTime.UtcNow;var dev=new Target{WorkspaceId=scope,Environment="dev",Name="secret-name"};var prod=new Target{WorkspaceId=scope,Environment="prod"};var visible=new Deployment{WorkspaceId=scope,TargetIds=[dev.Id],Status="Failed",RequestedBy="secret-requester",ApprovalRequestedAtUtc=now.AddMinutes(-20),ApprovedAt=now.AddMinutes(-5)};var hidden=new Deployment{WorkspaceId=scope,TargetIds=[prod.Id],Status="Failed"};var attempt=new DeploymentAttempt{DeploymentId=visible.Id,CorrelationId=Guid.NewGuid().ToString("N"),QueueWaitMilliseconds=1000,StartedAtUtc=now.AddMinutes(-4),FinishedAtUtc=now.AddMinutes(-2),State="Failed",WorkerId="secret-worker"};
            await using(var seed=database.CreateDbContext()){seed.AddRange(dev,prod,visible,hidden,attempt,new DeploymentTargetStatus{DeploymentId=visible.Id,TargetId=dev.Id,Status="Failed",StartedAt=now.AddMinutes(-4),FinishedAt=now.AddMinutes(-2),Message="secret-native-error"},new DeploymentTargetStatus{DeploymentId=hidden.Id,TargetId=prod.Id,Status="Succeeded",StartedAt=now.AddMinutes(-4),FinishedAt=now.AddMinutes(-2)},new ValidationEvidence{DeploymentId=visible.Id,TargetId=dev.Id,Status="SqlError",Evidence="secret-result-payload",DurationMilliseconds=40});await seed.SaveChangesAsync();}
            (await alice.PutAsJsonAsync("/api/environment-policies",new{environment="prod",rules=new PolicyRules(ActionGrants:[])})).EnsureSuccessStatusCode();
            var report=await bob.GetFromJsonAsync<JsonElement>("/api/operations");Assert.Equal(1,report.GetProperty("deployments").GetProperty("Failed").GetInt32());Assert.Single(report.GetProperty("perTarget").EnumerateArray());Assert.Equal(1,report.GetProperty("perTarget")[0].GetProperty("failureRate").GetDouble());Assert.Equal(1000,report.GetProperty("queueWait").GetProperty("p95Milliseconds").GetDouble());Assert.Equal(attempt.CorrelationId,report.GetProperty("correlations")[0].GetProperty("correlationId").GetString());Assert.DoesNotContain("secret",report.GetRawText());Assert.DoesNotContain(hidden.Id.ToString(),report.GetRawText());
            Assert.Equal(HttpStatusCode.Forbidden,(await bob.GetAsync("/api/operations/host")).StatusCode);Assert.Equal(HttpStatusCode.BadRequest,(await bob.GetAsync("/api/operations?hours=169")).StatusCode);
            (await alice.PutAsJsonAsync("/api/environment-policies",new{environment="dev",rules=new PolicyRules(ActionGrants:[])})).EnsureSuccessStatusCode();report=await bob.GetFromJsonAsync<JsonElement>("/api/operations");Assert.Empty(report.GetProperty("perTarget").EnumerateArray());Assert.Empty(report.GetProperty("correlations").EnumerateArray());
            (await alice.PutAsJsonAsync("/api/workspace/members",new{userName="Bob",role="Viewer"})).EnsureSuccessStatusCode();Assert.Equal(HttpStatusCode.Forbidden,(await bob.GetAsync("/api/operations")).StatusCode);
        }finally{await app.StopAsync();}
    }
}
