using System.Collections.Concurrent;

namespace SqlDeploy.Api.Services;

// The singleton runner shares this budget across deployments in this API
// process. With shared claims enabled, a process also needs one of the same
// number of slots in the metadata store. SQL database locks remain the
// cross-process integrity boundary.
internal sealed class ServerExecutionLimiter(int concurrency,WorkClaims? claims=null)
{
    private readonly int capacity=Math.Clamp(concurrency,1,100);
    private readonly WorkClaims shared=claims ?? WorkClaims.Disabled;
    private readonly ConcurrentDictionary<string,SemaphoreSlim> servers=new(StringComparer.OrdinalIgnoreCase);
    internal async Task<ServerExecutionSlot> AcquireAsync(string server,CancellationToken ct)
    {
        var semaphore=servers.GetOrAdd(server,_=>new SemaphoreSlim(capacity));
        await semaphore.WaitAsync(ct);
        try {return new ServerExecutionSlot(semaphore,await shared.AcquireAsync("server/"+server.ToLowerInvariant(),capacity,ct));}
        catch {semaphore.Release();throw;}
    }
}

internal sealed class ServerExecutionSlot(SemaphoreSlim semaphore,HeldClaim claim) : IAsyncDisposable
{
    private int released;
    // Cancelled when another process may take this slot. SQL must stop.
    internal CancellationToken Lost=>claim.Lost;
    public async ValueTask DisposeAsync(){if(Interlocked.Exchange(ref released,1)!=0)return;try{await claim.DisposeAsync();}finally{semaphore.Release();}}
}
