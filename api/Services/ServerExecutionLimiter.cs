using System.Collections.Concurrent;

namespace SqlDeploy.Api.Services;

// The singleton runner shares this budget across deployments in this API
// process. SQL database locks remain the cross-process integrity boundary.
internal sealed class ServerExecutionLimiter(int concurrency)
{
    private readonly ConcurrentDictionary<string,SemaphoreSlim> servers=new(StringComparer.OrdinalIgnoreCase);
    internal async Task<IAsyncDisposable> AcquireAsync(string server,CancellationToken ct)
    {
        var semaphore=servers.GetOrAdd(server,_=>new SemaphoreSlim(Math.Clamp(concurrency,1,100)));
        await semaphore.WaitAsync(ct);
        return new Slot(semaphore);
    }

    private sealed class Slot(SemaphoreSlim semaphore) : IAsyncDisposable
    {
        private int released;
        public ValueTask DisposeAsync(){if(Interlocked.Exchange(ref released,1)==0)semaphore.Release();return ValueTask.CompletedTask;}
    }
}
