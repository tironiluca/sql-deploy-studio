using Serilog;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

public sealed class DeploymentWorkSignal
{
    private readonly SemaphoreSlim signal = new(0, 1);
    public void Notify() { try { signal.Release(); } catch (SemaphoreFullException) { } }
    internal Task<bool> WaitAsync(TimeSpan timeout, CancellationToken ct) => signal.WaitAsync(timeout, ct);
}

public sealed class DeploymentWorker : BackgroundService
{
    private readonly DeploymentWorkStore store;
    private readonly DeploymentWorkSignal signal;
    private readonly Func<DeploymentAttempt, CancellationToken, Task> execute;
    private readonly int concurrency;
    private readonly string workerId = Environment.MachineName + ":" + Guid.NewGuid().ToString("N");

    public DeploymentWorker(DeploymentWorkStore store, DeploymentWorkSignal signal, DeploymentService deployments, IConfiguration configuration)
        : this(store, signal, deployments.ExecuteAttemptAsync, configuration) { }

    internal DeploymentWorker(DeploymentWorkStore store, DeploymentWorkSignal signal, Func<DeploymentAttempt,CancellationToken,Task> execute, IConfiguration configuration)
    { this.store=store; this.signal=signal; this.execute=execute; concurrency=Math.Clamp(configuration.GetValue("Deployment:MaxConcurrentDeployments",2),1,32); }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var active = new List<Task>();
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                active.RemoveAll(task=>task.IsCompleted);
                try
                {
                    await store.ReconcileExpiredAsync(DateTime.UtcNow,stoppingToken);
                    while(active.Count<concurrency)
                    {
                        var attempt=await store.ClaimAsync(workerId,DateTime.UtcNow,stoppingToken);
                        if(attempt is null)break;
                        active.Add(ExecuteClaimAsync(attempt,stoppingToken));
                    }
                }
                catch(OperationCanceledException) when(stoppingToken.IsCancellationRequested){break;}
                catch(Exception exception){Log.Error(exception,"Deployment worker poll failed");}
                await signal.WaitAsync(TimeSpan.FromSeconds(2),stoppingToken);
            }
        }
        catch(OperationCanceledException) when(stoppingToken.IsCancellationRequested){ }
        finally { await Task.WhenAll(active); }
    }

    private async Task ExecuteClaimAsync(DeploymentAttempt attempt,CancellationToken stoppingToken)
    {
        using var activity=OperationsTelemetry.StartAttempt(attempt);
        using var cancellation=CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        using var heartbeatCancellation=new CancellationTokenSource();
        var heartbeat=HeartbeatAsync(attempt,cancellation,heartbeatCancellation.Token);
        try
        {
            await execute(attempt,cancellation.Token);
            await store.CompleteAsync(attempt.Id,workerId);
        }
        catch(Exception exception)
        {
            activity?.SetStatus(System.Diagnostics.ActivityStatusCode.Error,exception.GetType().Name);
            Log.Error(exception,"Deployment attempt {AttemptId} stopped",attempt.Id);
            try {
                if(exception is OperationCanceledException && !stoppingToken.IsCancellationRequested && await store.CancellationRequestedAsync(attempt.DeploymentId))
                    await store.CancelAttemptAsync(attempt.Id,workerId);
                else await store.FailAsync(attempt.Id,workerId,
                    exception is UnauthorizedAccessException ? exception.Message : "Execution stopped. Inspect its step journal and reconcile the database before retrying.",exception is not UnauthorizedAccessException);
            }
            catch(Exception failure){Log.Error(failure,"Could not persist the outcome for attempt {AttemptId}",attempt.Id);}
        }
        finally
        {
            heartbeatCancellation.Cancel();
            cancellation.Cancel();
            try {await heartbeat;}catch(OperationCanceledException){ }
            signal.Notify();
        }
    }

    // Cancellation is polled every second with a read; the lease is renewed on
    // its own, slower cadence so a running deployment does not write each second.
    // Renewal continues after a cancellation request so the attempt stays valid
    // while the active command stops and its outcome is recorded.
    private async Task HeartbeatAsync(DeploymentAttempt attempt,CancellationTokenSource cancellation,CancellationToken heartbeatToken)
    {
        try
        {
            var renewEvery=store.LeaseDuration/3;var lastRenewal=DateTime.UtcNow;var cancelRequested=false;
            while(!heartbeatToken.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(1),heartbeatToken);
                var now=DateTime.UtcNow;
                if(now-lastRenewal>=renewEvery)
                {
                    if(!await store.HeartbeatAsync(attempt.Id,workerId,now,heartbeatToken)) {cancellation.Cancel();break;}
                    lastRenewal=now;
                }
                if(!cancelRequested && await store.CancellationRequestedAsync(attempt.DeploymentId,heartbeatToken)){cancelRequested=true;cancellation.Cancel();}
            }
        }
        catch(OperationCanceledException) when(heartbeatToken.IsCancellationRequested){ }
        catch(Exception exception){Log.Error(exception,"Deployment heartbeat failed for {AttemptId}",attempt.Id);cancellation.Cancel();}
    }
}
