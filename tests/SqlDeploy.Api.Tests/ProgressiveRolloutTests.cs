using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SqlDeploy.Api.Controllers;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class ProgressiveRolloutTests
{
    [Fact]
    public void CohortsPreserveReviewedOrderAndRequireUniqueBoundedConnections()
    {
        var ids=Enumerable.Range(0,7).Select(_=>Guid.NewGuid()).ToArray();var cohorts=ProgressiveRollouts.Cohorts(ids,[ids[5],ids[0]],new(BatchSize:2));
        Assert.Equal([ids[5],ids[0]],cohorts[0]);Assert.Equal([ids[1],ids[2]],cohorts[1]);Assert.Equal([ids[3],ids[4]],cohorts[2]);Assert.Equal([ids[6]],cohorts[3]);
        Assert.Throws<InvalidOperationException>(()=>ProgressiveRollouts.Cohorts([ids[0],ids[0]],[ids[0]],new()));
        Assert.Throws<InvalidOperationException>(()=>ProgressiveRollouts.Cohorts(ids,[Guid.NewGuid()],new()));
        Assert.Throws<InvalidOperationException>(()=>ProgressiveRollouts.Cohorts(ids,[ids[0]],new(BatchSize:0)));
        var rollout=new ReviewedRollout(Guid.NewGuid(),0,cohorts,new(BatchSize:2));
        Assert.Throws<InvalidOperationException>(()=>ProgressiveRollouts.Validate(rollout,cohorts[0],DeployMode.Apply,[]));
        Assert.Throws<InvalidOperationException>(()=>ProgressiveRollouts.Validate(rollout,cohorts[0],DeployMode.DryRunCompile,[new("post","Post","SELECT 1","Scalar","Int",Expected:"1")]));
    }

    private sealed class Fixture : IDisposable
    {
        public TestAppDb Factory {get;}=new();public TempFolder Folder {get;}=new();public Guid UserId {get;}=Guid.NewGuid();
        public string Scope {get;}="project:"+Guid.NewGuid();public Guid PipelineId {get;private set;}
        public async Task SeedAsync(bool pause=false)
        {
            await using var db=Factory.CreateDbContext();db.UseWorkspace(Scope,UserId);var crypto=TestAppDb.NewCrypto();
            var targets=Enumerable.Range(1,3).Select(index=>new Target {Name="Target "+index}).ToArray();
            db.Targets.AddRange(targets);db.ConnectionProfiles.AddRange(targets.Select(t=>new ConnectionProfile {TargetId=t.Id,OwnerUserId=UserId,AllowBackgroundUse=true,EncryptedSecret=crypto.Encrypt("Server=fixture")}));await db.SaveChangesAsync();
            Folder.Write("0001_test.sql","SELECT 1");var release=await ReleaseService.FreezeAsync(db,new(),Folder.Migrations,new("Validated",Assertions:[new("healthy","Post","SELECT 1","Scalar","Int",Expected:"1")]));await db.SaveChangesAsync();
            var controller=new PipelinesController(db,null!,planner:new DeploymentPlanner(crypto,(_,_)=>Task.FromResult(new PlanDatabaseState(new("fixture","db"),[]))));
            Assert.IsType<OkObjectResult>(await controller.Progressive(new("Canary",release.Id,targets.Select(t=>t.Id).ToArray(),[targets[0].Id],new(BatchSize:1,ObservationSeconds:60,PauseBetweenBatches:pause))));
            PipelineId=(await db.DeploymentPipelines.SingleAsync()).Id;
            var stages=await db.Deployments.OrderBy(d=>d.StageIndex).ToListAsync();Assert.Equal(3,stages.Count);Assert.Equal(DeploymentStatuses.PendingApproval,stages[0].Status);Assert.All(stages.Skip(1),d=>Assert.Equal(DeploymentStatuses.Blocked,d.Status));
            Assert.All(stages,d=>Assert.Equal(release.Id,d.ReleaseId));
            foreach(var stage in stages){var plan=DeploymentPlanner.ValidateBinding(await DeploymentPlanner.GetAsync(db,stage.PlanId!.Value),stage);Assert.Equal(stage.StageIndex,plan.Rollout!.StageIndex);Assert.Equal(PipelineId,plan.Rollout.PipelineId);Assert.Equal(3,plan.Rollout.Cohorts.Length);}
        }
        public async Task<Guid[]> BeginObservationAsync(DateTime now)
        {
            await using var db=Factory.CreateDbContext();var stages=await db.Deployments.OrderBy(d=>d.StageIndex).ToArrayAsync();stages[0].Status=DeploymentStatuses.Succeeded;
            await ProgressiveRollouts.PrepareNextAsync(db,stages[0],stages[1],now);await db.SaveChangesAsync();Assert.Equal(DeploymentStatuses.Observing,stages[1].Status);Assert.Equal(now.AddSeconds(60),stages[1].ObservationUntilUtc);
            return stages.Select(d=>d.Id).ToArray();
        }
        public void Dispose(){Factory.Dispose();Folder.Dispose();}
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ObservationSurvivesRestartAndManualPauseStillRequiresApproval(bool configuredPause)
    {
        using var fixture=new Fixture();await fixture.SeedAsync(configuredPause);var now=DateTime.UtcNow;var ids=await fixture.BeginObservationAsync(now);
        using var scheduler=new DeploymentSchedulerWorker(fixture.Factory,_=>throw new InvalidOperationException("SQL must not be queued before approval"),new RecordingNotifier(),new ConfigurationBuilder().Build());
        Assert.Equal(0,await scheduler.RunDueAsync(now.AddSeconds(59),default));
        await using(var db=fixture.Factory.CreateDbContext()) {
            db.UseWorkspace(fixture.Scope,fixture.UserId);
            var controller=new DeploymentsController(db,null!,new(),new TestWebEnvironment(fixture.Folder.Path));
            if(!configuredPause)Assert.IsType<OkObjectResult>(await controller.Pause(ids[1]));
        }
        Assert.Equal(0,await scheduler.RunDueAsync(now.AddSeconds(61),default));
        await using(var db=fixture.Factory.CreateDbContext()) {
            db.UseWorkspace(fixture.Scope,fixture.UserId);var next=await db.Deployments.SingleAsync(d=>d.Id==ids[1]);Assert.Equal(DeploymentStatuses.AwaitingRelease,next.Status);
            // The simulated scheduler clock is in the future; persist the elapsed
            // interval so the real-time manual-release endpoint checks the same instant.
            next.ObservationUntilUtc=DateTime.UtcNow.AddSeconds(-1);await db.SaveChangesAsync();
            Assert.IsType<OkObjectResult>(await new PipelinesController(db,null!).ReleaseStage(fixture.PipelineId,ids[1]));
            Assert.Null(next.PauseRequestedAtUtc);
            Assert.Equal(DeploymentStatuses.PendingApproval,next.Status);Assert.Equal(DeploymentStatuses.Blocked,(await db.Deployments.SingleAsync(d=>d.Id==ids[2])).Status);
        }
        Assert.Null(await new DeploymentWorkStore(fixture.Factory,new ConfigurationBuilder().Build()).ClaimAsync("worker",DateTime.UtcNow));
    }

    [Fact]
    public async Task CancelledObservationCannotReleaseLaterStagesOrLoseEarlierSuccess()
    {
        using var fixture=new Fixture();await fixture.SeedAsync();var now=DateTime.UtcNow;var ids=await fixture.BeginObservationAsync(now);
        await using(var db=fixture.Factory.CreateDbContext()) {
            db.UseWorkspace(fixture.Scope,fixture.UserId);var controller=new DeploymentsController(db,null!,new(),new TestWebEnvironment(fixture.Folder.Path));Assert.IsType<OkObjectResult>(await controller.Cancel(ids[1],new("Stop rollout")));
        }
        using var scheduler=new DeploymentSchedulerWorker(fixture.Factory,_=>throw new InvalidOperationException(),new RecordingNotifier(),new ConfigurationBuilder().Build());await scheduler.RunDueAsync(now.AddHours(1),default);
        await using var verify=fixture.Factory.CreateDbContext();var stages=await verify.Deployments.OrderBy(d=>d.StageIndex).ToArrayAsync();Assert.Equal(DeploymentStatuses.Succeeded,stages[0].Status);Assert.All(stages.Skip(1),d=>Assert.Equal(DeploymentStatuses.Cancelled,d.Status));
    }

    [Fact]
    public async Task ChangedCohortIsHeldAndCannotAdvanceAfterObservation()
    {
        using var fixture=new Fixture();await fixture.SeedAsync();var now=DateTime.UtcNow;var ids=await fixture.BeginObservationAsync(now);
        await using(var db=fixture.Factory.CreateDbContext()){var next=await db.Deployments.SingleAsync(d=>d.Id==ids[1]);next.TargetIds=[Guid.NewGuid()];await db.SaveChangesAsync();}
        using var scheduler=new DeploymentSchedulerWorker(fixture.Factory,_=>throw new InvalidOperationException(),new RecordingNotifier(),new ConfigurationBuilder().Build());await scheduler.RunDueAsync(now.AddSeconds(61),default);
        await using var verify=fixture.Factory.CreateDbContext();var stages=await verify.Deployments.OrderBy(d=>d.StageIndex).ToArrayAsync();Assert.Equal(DeploymentStatuses.Succeeded,stages[0].Status);Assert.Equal(DeploymentStatuses.Failed,stages[1].Status);Assert.Equal(DeploymentStatuses.Cancelled,stages[2].Status);
    }

    [Fact]
    public async Task FailureThresholdStopsConnectionsThatHaveNotStarted()
    {
        using var factory=new TestAppDb();using var folder=new TempFolder();var crypto=TestAppDb.NewCrypto();
        var cfg=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?> { ["Deployment:MaxConcurrentTargets"]="1" }).Build();
        var targets=Enumerable.Range(0,3).Select(i=>new Target {Name="Target "+i,EncryptedConnectionString=crypto.Encrypt("invalid connection string")}).ToArray();var pipeline=new DeploymentPipeline();
        var deployment=new Deployment {PlanId=Guid.NewGuid(),Mode=DeployMode.Apply,PipelineId=pipeline.Id,StageIndex=0,TargetIds=targets.Select(t=>t.Id).ToArray()};await using(var db=factory.CreateDbContext()){db.AddRange(pipeline,deployment);await db.SaveChangesAsync();}
        var plan=new PlanDocument(1,Guid.NewGuid(),"hash",DeployMode.Apply,null,[],[],targets.Select(t=>new PlanTarget(t.Id,new("host","db"),[],"history",[])).ToArray(),[],new(),Rollout:new(pipeline.Id,0,[deployment.TargetIds],new(BatchSize:3,StopAfterFailures:1)));
        await new DeploymentService(new(new SqlExecutor()),new(),null!,crypto,new(factory,cfg),new(),factory,new TestWebEnvironment(folder.Path),cfg).RunAsync(deployment.Id,DeployMode.Apply,[],null,"tester",targets,[],plan:plan);
        await using var verify=factory.CreateDbContext();var statuses=await verify.DeploymentTargetStatuses.ToArrayAsync();Assert.Single(statuses,s=>s.Status==DeploymentTargetStatuses.Failed);Assert.Equal(2,statuses.Count(s=>s.Status==DeploymentStatuses.Cancelled));Assert.Single(await verify.DeploymentLogs.Where(l=>l.Message=="Starting deployment.").ToListAsync());Assert.Equal(DeploymentStatuses.Failed,(await verify.Deployments.SingleAsync()).Status);
    }
}
