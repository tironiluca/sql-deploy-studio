using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class DeploymentWorkerTests
{
    private static readonly IConfiguration Configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?> {
        ["Deployment:WorkerLeaseSeconds"]="15",["Deployment:MaxConcurrentDeployments"]="1" }).Build();

    [Fact]
    public async Task IndependentWorkersCanOnlyClaimOnePersistedJobOnce()
    {
        using var database=new FileDatabase();
        var deployment=new Deployment {Status=DeploymentStatuses.Queued};
        await using(var db=database.CreateDbContext()){db.Deployments.Add(deployment);await db.SaveChangesAsync();}
        var first=new DeploymentWorkStore(database,Configuration);var second=new DeploymentWorkStore(database,Configuration);
        var claims=await Task.WhenAll(Task.Run(()=>first.ClaimAsync("first",DateTime.UtcNow)),Task.Run(()=>second.ClaimAsync("second",DateTime.UtcNow)));
        var claimed=Assert.Single(claims,attempt=>attempt is not null)!;
        Assert.Equal(deployment.Id,claimed.DeploymentId);
        await using var verify=database.CreateDbContext();
        Assert.Single(await verify.DeploymentAttempts.ToListAsync());
        Assert.Equal(DeploymentStatuses.Running,(await verify.Deployments.FindAsync(deployment.Id))!.Status);
        Assert.Null(await first.ClaimAsync("duplicate-dispatch",DateTime.UtcNow));
    }

    [Fact]
    public async Task WorkerFindsAQueuedJobAfterRestartWithoutAnInMemorySignal()
    {
        using var database=new FileDatabase();
        var deployment=new Deployment {Status=DeploymentStatuses.Queued};
        await using(var db=database.CreateDbContext()){db.Deployments.Add(deployment);await db.SaveChangesAsync();}
        var store=new DeploymentWorkStore(database,Configuration);
        var finished=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var worker=new DeploymentWorker(store,new DeploymentWorkSignal(),async(attempt,ct)=>{
            await store.WriteAsync(async db=>{var row=await db.Deployments.SingleAsync(d=>d.Id==attempt.DeploymentId,ct);row.Status=DeploymentStatuses.Succeeded;},attempt.Id,ct);
            finished.TrySetResult();
        },Configuration);
        await worker.StartAsync(CancellationToken.None);
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await worker.StopAsync(new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token);
        await using var verify=database.CreateDbContext();
        Assert.Equal(DeploymentStatuses.Succeeded,(await verify.Deployments.FindAsync(deployment.Id))!.Status);
        var saved=Assert.Single(await verify.DeploymentAttempts.ToListAsync());
        Assert.Equal(DeploymentStatuses.Succeeded,saved.State);Assert.NotNull(saved.FinishedAtUtc);
    }

    [Fact]
    public async Task ExpiredAttemptsAreHeldForReconciliationAndStaleWorkersCannotWrite()
    {
        using var database=new FileDatabase();var store=new DeploymentWorkStore(database,Configuration);
        var deployment=new Deployment {Status=DeploymentStatuses.Queued};
        await using(var db=database.CreateDbContext()){db.Deployments.Add(deployment);await db.SaveChangesAsync();}
        var now=DateTime.UtcNow.AddMinutes(-5);
        var attempt=(await store.ClaimAsync("dead-worker",now))!;
        Assert.Equal(1,await store.ReconcileExpiredAsync(DateTime.UtcNow));
        Assert.Null(await store.ClaimAsync("new-worker",DateTime.UtcNow));
        Assert.False(await store.HeartbeatAsync(attempt.Id,"dead-worker",DateTime.UtcNow));
        await Assert.ThrowsAsync<ExecutionLeaseLostException>(()=>store.WriteAsync(async db=>{
            (await db.Deployments.FindAsync(deployment.Id))!.Status=DeploymentStatuses.Succeeded;
        },attempt.Id));
        await using var verify=database.CreateDbContext();
        Assert.Equal(DeploymentStatuses.NeedsReconciliation,(await verify.Deployments.FindAsync(deployment.Id))!.Status);
        Assert.Equal(DeploymentStatuses.NeedsReconciliation,(await verify.DeploymentAttempts.FindAsync(attempt.Id))!.State);
        Assert.Single(await verify.DeploymentLogs.ToListAsync());
    }

    [Fact]
    public async Task HeartbeatsCannotReviveAnExpiredLeaseOrUseAnotherWorkersClaim()
    {
        using var database=new FileDatabase();var store=new DeploymentWorkStore(database,Configuration);
        var deployment=new Deployment {Status=DeploymentStatuses.Queued};
        await using(var db=database.CreateDbContext()){db.Deployments.Add(deployment);await db.SaveChangesAsync();}
        var now=DateTime.UtcNow;var attempt=(await store.ClaimAsync("owner",now))!;
        Assert.False(await store.HeartbeatAsync(attempt.Id,"other",now.AddSeconds(1)));
        Assert.True(await store.HeartbeatAsync(attempt.Id,"owner",now.AddSeconds(5)));
        Assert.False(await store.HeartbeatAsync(attempt.Id,"owner",now.AddSeconds(25)));
    }

    [Fact]
    public async Task LegacyRunningJobsAreHeldButCommittedTerminalStatesArePreserved()
    {
        using var database=new FileDatabase();var store=new DeploymentWorkStore(database,Configuration);
        var orphan=new Deployment {Status=DeploymentStatuses.Running};var finished=new Deployment {Status=DeploymentStatuses.Succeeded};
        var attempt=new DeploymentAttempt {DeploymentId=finished.Id,WorkerId="gone",LeaseExpiresAtUtc=DateTime.UtcNow.AddMinutes(-1)};
        await using(var db=database.CreateDbContext()){db.AddRange(orphan,finished,attempt);await db.SaveChangesAsync();}
        Assert.Equal(2,await store.ReconcileExpiredAsync(DateTime.UtcNow));
        await using var verify=database.CreateDbContext();
        Assert.Equal(DeploymentStatuses.NeedsReconciliation,(await verify.Deployments.FindAsync(orphan.Id))!.Status);
        Assert.Equal(DeploymentStatuses.Succeeded,(await verify.Deployments.FindAsync(finished.Id))!.Status);
        Assert.Equal(DeploymentStatuses.Succeeded,(await verify.DeploymentAttempts.FindAsync(attempt.Id))!.State);
    }

    [Fact]
    public async Task AttemptHistoryInheritsTheDeploymentsWorkspace()
    {
        using var database=new FileDatabase();var alice=Guid.NewGuid();var bob=Guid.NewGuid();
        var deployment=new Deployment {WorkspaceId="user:"+alice};
        await using(var db=database.CreateDbContext()){db.AddRange(deployment,new DeploymentAttempt {DeploymentId=deployment.Id});await db.SaveChangesAsync();}
        await using var other=database.CreateDbContext();other.UseWorkspace("user:"+bob,bob);
        Assert.Empty(await other.DeploymentAttempts.ToListAsync());
    }

    [Fact]
    public async Task RealDeploymentServicePersistsFailureAndPipelineOutcomeBeforeCompletingItsAttempt()
    {
        using var database=new FileDatabase();using var folder=new TempFolder();var crypto=TestAppDb.NewCrypto();
        var user=new AppUser {IdentityKey="worker:test"};var scope="user:"+user.Id;
        var target=new Target {WorkspaceId=scope,Name="Unreachable"};
        var profile=new ConnectionProfile {WorkspaceId=scope,TargetId=target.Id,OwnerUserId=user.Id,AllowBackgroundUse=true,EncryptedSecret=crypto.Encrypt("invalid connection string")};
        var pipeline=new DeploymentPipeline {WorkspaceId=scope};
        var deployment=new Deployment {WorkspaceId=scope,ActorUserId=user.Id,Status=DeploymentStatuses.Queued,Mode=DeployMode.DryRunCompile,TargetIds=[target.Id],PipelineId=pipeline.Id,StageIndex=0,
            ProfileBindingsJson=System.Text.Json.JsonSerializer.Serialize(new[]{new ProfileBinding(target.Id,profile.Id,profile.Revision,target.Revision)})};
        var next=new Deployment {WorkspaceId=scope,Status=DeploymentStatuses.Blocked,PipelineId=pipeline.Id,StageIndex=1};
        await using(var db=database.CreateDbContext()){
            var path=SqlDeploy.Api.Persistence.AppDbContext.WorkspaceMigrationPath(folder.Path,scope);Directory.CreateDirectory(path);
            await File.WriteAllTextAsync(Path.Combine(path,"0001_test.sql"),"SELECT 1;");
            var release=await ReleaseService.FreezeAsync(db,new MigrationParser(),path,new FreezeReleaseRequest("Worker fixture"));
            release.WorkspaceId=scope;
            deployment.ReleaseId=release.Id;deployment.ReleaseSha256=release.Sha256;
            var document=new PlanDocument(1,release.Id,release.Sha256,deployment.Mode,null,["0001"],
                System.Text.Json.JsonSerializer.Deserialize<ProfileBinding[]>(deployment.ProfileBindingsJson)!,
                [new PlanTarget(target.Id,new("fixture","fixture"),[],DeploymentPlanner.HistoryHash([]),[])],[],new());
            var json=System.Text.Json.JsonSerializer.Serialize(document);
            var plan=new DeploymentPlan {WorkspaceId=scope,ReleaseId=release.Id,ContentJson=json,Sha256=ReleaseService.Hash(json)};
            db.DeploymentPlans.Add(plan);deployment.PlanId=plan.Id;deployment.PlanSha256=plan.Sha256;deployment.Versions=["0001"];
            db.AddRange(user,target,profile,pipeline,deployment,next);await db.SaveChangesAsync();
        }
        var store=new DeploymentWorkStore(database,Configuration);var signal=new DeploymentWorkSignal();
        // An unavailable live-log hub must not discard persisted history or
        // turn a known SQL failure into an unobserved background exception.
        var service=new DeploymentService(new MigrationRunner(new SqlExecutor()),new MigrationParser(),null!,crypto,store,signal,database,new TestWebEnvironment(folder.Path),Configuration);
        using var worker=new DeploymentWorker(store,signal,service,Configuration);
        await worker.StartAsync(CancellationToken.None);
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while(true){
            await using var db=database.CreateDbContext();
            if(await db.DeploymentAttempts.AnyAsync(a=>a.DeploymentId==deployment.Id && a.FinishedAtUtc!=null,deadline.Token))break;
            await Task.Delay(20,deadline.Token);
        }
        await worker.StopAsync(deadline.Token);
        await using var verify=database.CreateDbContext();
        Assert.Equal(DeploymentStatuses.Failed,(await verify.Deployments.FindAsync(deployment.Id))!.Status);
        Assert.Equal(DeploymentStatuses.Cancelled,(await verify.Deployments.FindAsync(next.Id))!.Status);
        Assert.Equal(DeploymentStatuses.Failed,Assert.Single(await verify.DeploymentAttempts.ToListAsync()).State);
        Assert.Equal(DeploymentTargetStatuses.Failed,Assert.Single(await verify.DeploymentTargetStatuses.ToListAsync()).Status);
        Assert.Contains(await verify.DeploymentLogs.ToListAsync(),log=>log.Level=="error");
    }

    // ---- Pause, cancellation and their persisted outcomes ----

    private sealed record Running(DeploymentWorkStore Store,Deployment Deployment,DeploymentAttempt Attempt,Guid TargetId);

    private static async Task<Running> StartRunningAsync(FileDatabase database,DeployMode mode=DeployMode.Apply,Action<Deployment>? configure=null)
    {
        var store=new DeploymentWorkStore(database,Configuration);var targetId=Guid.NewGuid();
        var deployment=new Deployment {Status=DeploymentStatuses.Queued,Mode=mode,TargetIds=[targetId]};configure?.Invoke(deployment);
        await using(var db=database.CreateDbContext()){
            db.Deployments.Add(deployment);
            db.DeploymentTargetStatuses.Add(new DeploymentTargetStatus {DeploymentId=deployment.Id,TargetId=targetId,TargetName="Alpha",Status=DeploymentTargetStatuses.Running});
            await db.SaveChangesAsync();
        }
        var attempt=(await store.ClaimAsync("worker",DateTime.UtcNow))!;
        return new Running(store,deployment,attempt,targetId);
    }

    private static async Task SetControlAsync(FileDatabase database,Guid deploymentId,bool? pause=null,bool? cancel=null)
    {
        await using var db=database.CreateDbContext();var row=await db.Deployments.SingleAsync(d=>d.Id==deploymentId);
        if(pause.HasValue){row.PauseRequestedAtUtc=pause.Value?DateTime.UtcNow:null;row.PauseRequestedBy=pause.Value?"tester":null;}
        if(cancel==true){row.CancellationRequestedAtUtc=DateTime.UtcNow;row.CancellationRequestedBy="tester";}
        await db.SaveChangesAsync();
    }

    private static async Task<string> TargetStatusAsync(FileDatabase database,Guid deploymentId)
    {
        await using var db=database.CreateDbContext();
        return (await db.DeploymentTargetStatuses.SingleAsync(t=>t.DeploymentId==deploymentId)).Status;
    }

    private static DeploymentStep Step(Running run,string version,string direction,string state,int order)=>new() {
        DeploymentId=run.Deployment.Id,AttemptId=run.Attempt.Id,TargetId=run.TargetId,Version=version,Direction=direction,State=state,StartedAtUtc=DateTime.UtcNow.AddSeconds(order)};

    [Fact]
    public async Task APausedRunHoldsBeforeItsNextStepUntilResumedAndRecordsThePausedTarget()
    {
        using var database=new FileDatabase();var run=await StartRunningAsync(database);
        await SetControlAsync(database,run.Deployment.Id,pause:true);

        var waiting=run.Store.WaitForStepAsync(run.Deployment.Id,run.TargetId,run.Attempt.Id,CancellationToken.None);
        await Task.Delay(800);
        Assert.False(waiting.IsCompleted);
        Assert.Equal("Paused",await TargetStatusAsync(database,run.Deployment.Id));

        await SetControlAsync(database,run.Deployment.Id,pause:false);
        await waiting.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(DeploymentTargetStatuses.Running,await TargetStatusAsync(database,run.Deployment.Id));
    }

    [Fact]
    public async Task AStepProceedsImmediatelyWhenNothingWasRequested()
    {
        using var database=new FileDatabase();var run=await StartRunningAsync(database);
        await run.Store.WaitForStepAsync(run.Deployment.Id,run.TargetId,run.Attempt.Id,CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(DeploymentTargetStatuses.Running,await TargetStatusAsync(database,run.Deployment.Id));
    }

    [Fact]
    public async Task ACancellationRequestStopsAPausedWaitAndNeverStartsTheStep()
    {
        using var database=new FileDatabase();var run=await StartRunningAsync(database);
        await SetControlAsync(database,run.Deployment.Id,pause:true);
        var waiting=run.Store.WaitForStepAsync(run.Deployment.Id,run.TargetId,run.Attempt.Id,CancellationToken.None);
        await SetControlAsync(database,run.Deployment.Id,cancel:true);
        await Assert.ThrowsAsync<DeploymentCancellationRequestedException>(()=>waiting.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task ACancelledRunWithNoCommittedStepsEndsCancelledAndCancelsLaterPipelineStages()
    {
        using var database=new FileDatabase();var pipeline=Guid.NewGuid();Guid later=Guid.Empty;
        var run=await StartRunningAsync(database,configure:d=>{d.PipelineId=pipeline;d.StageIndex=0;});
        await using(var db=database.CreateDbContext()){var next=new Deployment {PipelineId=pipeline,StageIndex=1,Status=DeploymentStatuses.Blocked};later=next.Id;db.Deployments.Add(next);await db.SaveChangesAsync();}
        await SetControlAsync(database,run.Deployment.Id,cancel:true);

        await run.Store.CancelAttemptAsync(run.Attempt.Id,"worker");

        await using var verify=database.CreateDbContext();
        var stored=await verify.Deployments.FindAsync(run.Deployment.Id);
        Assert.Equal(DeploymentStatuses.Cancelled,stored!.Status);Assert.Equal("tester",stored.CancelledBy);Assert.NotNull(stored.CancelledAt);
        Assert.Equal(DeploymentStatuses.Cancelled,(await verify.Deployments.FindAsync(later))!.Status);
        Assert.Equal(DeploymentStatuses.Cancelled,(await verify.DeploymentTargetStatuses.SingleAsync()).Status);
        Assert.Equal(DeploymentStatuses.Cancelled,(await verify.DeploymentAttempts.FindAsync(run.Attempt.Id))!.State);
        Assert.Contains(await verify.AuditEvents.ToListAsync(),e=>e.Action=="ProcessCancellation");
    }

    [Fact]
    public async Task ACancelledRunKeepsCommittedMigrationsVisibleAsPartiallyApplied()
    {
        using var database=new FileDatabase();var run=await StartRunningAsync(database);
        await using(var db=database.CreateDbContext()){db.DeploymentSteps.Add(Step(run,"0001","Up",StepStates.Committed,0));await db.SaveChangesAsync();}
        await SetControlAsync(database,run.Deployment.Id,cancel:true);

        await run.Store.CancelAttemptAsync(run.Attempt.Id,"worker");

        await using var verify=database.CreateDbContext();
        Assert.Equal(DeploymentStatuses.PartiallyApplied,(await verify.Deployments.FindAsync(run.Deployment.Id))!.Status);
        Assert.Equal(DeploymentStatuses.PartiallyApplied,(await verify.DeploymentTargetStatuses.SingleAsync()).Status);
        Assert.Contains(await verify.DeploymentLogs.ToListAsync(),log=>log.Level=="warn" && log.Message.Contains("Committed migrations remain"));
    }

    [Fact]
    public async Task ACancelledRunWhoseCommittedStepsWereAllUndoneEndsCancelled()
    {
        using var database=new FileDatabase();var run=await StartRunningAsync(database);
        await using(var db=database.CreateDbContext()){
            db.DeploymentSteps.AddRange(Step(run,"0001","Up",StepStates.Committed,0),Step(run,"0001","Down",StepStates.Committed,1));await db.SaveChangesAsync();
        }
        await SetControlAsync(database,run.Deployment.Id,cancel:true);

        await run.Store.CancelAttemptAsync(run.Attempt.Id,"worker");

        await using var verify=database.CreateDbContext();
        Assert.Equal(DeploymentStatuses.Cancelled,(await verify.Deployments.FindAsync(run.Deployment.Id))!.Status);
    }

    [Fact]
    public async Task ACancelledRollbackThatAlreadyUndidAMigrationIsPartiallyApplied()
    {
        using var database=new FileDatabase();var run=await StartRunningAsync(database,DeployMode.Rollback);
        await using(var db=database.CreateDbContext()){db.DeploymentSteps.Add(Step(run,"0002","Down",StepStates.Committed,0));await db.SaveChangesAsync();}
        await SetControlAsync(database,run.Deployment.Id,cancel:true);

        await run.Store.CancelAttemptAsync(run.Attempt.Id,"worker");

        await using var verify=database.CreateDbContext();
        Assert.Equal(DeploymentStatuses.PartiallyApplied,(await verify.Deployments.FindAsync(run.Deployment.Id))!.Status);
    }

    [Fact]
    public async Task ACancellationThatInterruptedAStepIsHeldForReconciliationInsteadOfReportedCancelled()
    {
        using var database=new FileDatabase();var run=await StartRunningAsync(database);
        await using(var db=database.CreateDbContext()){db.DeploymentSteps.Add(Step(run,"0001","Up",StepStates.Running,0));await db.SaveChangesAsync();}
        await SetControlAsync(database,run.Deployment.Id,cancel:true);

        await run.Store.CancelAttemptAsync(run.Attempt.Id,"worker");

        await using var verify=database.CreateDbContext();
        Assert.Equal(DeploymentStatuses.NeedsReconciliation,(await verify.Deployments.FindAsync(run.Deployment.Id))!.Status);
        Assert.Equal(StepStates.NeedsReconciliation,(await verify.DeploymentSteps.SingleAsync()).State);
        Assert.Equal(DeploymentStatuses.NeedsReconciliation,(await verify.DeploymentAttempts.FindAsync(run.Attempt.Id))!.State);
    }

    [Fact]
    public async Task OnlyTheOwningWorkerCanProcessACancellationAndOnlyWhenOneWasRequested()
    {
        using var database=new FileDatabase();var run=await StartRunningAsync(database);

        await run.Store.CancelAttemptAsync(run.Attempt.Id,"worker");
        await using(var unrequested=database.CreateDbContext())Assert.Equal(DeploymentStatuses.Running,(await unrequested.Deployments.FindAsync(run.Deployment.Id))!.Status);

        await SetControlAsync(database,run.Deployment.Id,cancel:true);
        await run.Store.CancelAttemptAsync(run.Attempt.Id,"someone-else");
        await using var verify=database.CreateDbContext();
        Assert.Equal(DeploymentStatuses.Running,(await verify.Deployments.FindAsync(run.Deployment.Id))!.Status);
    }

    [Fact]
    public async Task APersistedCancellationRequestStopsAnActiveAttemptThroughTheWorkerHeartbeat()
    {
        using var database=new FileDatabase();var store=new DeploymentWorkStore(database,Configuration);
        var deployment=new Deployment {Status=DeploymentStatuses.Queued};
        await using(var db=database.CreateDbContext()){db.Deployments.Add(deployment);await db.SaveChangesAsync();}
        var started=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var interrupted=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var worker=new DeploymentWorker(store,new DeploymentWorkSignal(),async(attempt,ct)=>{
            started.TrySetResult();
            try{await Task.Delay(Timeout.Infinite,ct);}catch(OperationCanceledException){interrupted.TrySetResult();throw;}
        },Configuration);
        await worker.StartAsync(CancellationToken.None);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await SetControlAsync(database,deployment.Id,cancel:true);
        await interrupted.Task.WaitAsync(TimeSpan.FromSeconds(10));
        using var deadline=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while(true){
            await using var poll=database.CreateDbContext();
            if((await poll.Deployments.FindAsync(deployment.Id))!.Status==DeploymentStatuses.Cancelled)break;
            await Task.Delay(50,deadline.Token);
        }
        await worker.StopAsync(deadline.Token);

        await using var verify=database.CreateDbContext();
        Assert.Equal(DeploymentStatuses.Cancelled,Assert.Single(await verify.DeploymentAttempts.ToListAsync()).State);
    }

    private sealed class FileDatabase : IDbContextFactory<AppDbContext>,IDisposable
    {
        private readonly TempFolder folder=new();
        private readonly DbContextOptions<AppDbContext> options;
        public FileDatabase(){options=new DbContextOptionsBuilder<AppDbContext>().UseSqlite("Data Source="+Path.Combine(folder.Path,"metadata.db")+";Pooling=False").Options;using var db=CreateDbContext();db.Database.EnsureCreated();}
        public AppDbContext CreateDbContext()=>new(options);
        public void Dispose()=>folder.Dispose();
    }
}
