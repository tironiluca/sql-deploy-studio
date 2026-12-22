using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;

namespace SqlDeploy.Api.Services;

public sealed class WorkClaimLostException() : InvalidOperationException("The shared work claim is no longer held. Another process may have taken over this work.");

// Leases that let several API processes on one host share a metadata store.
//
// This is a second layer: callers keep their in-process gates and take a claim
// while holding one. With Coordination:SharedStore off (the default) every claim
// is granted without touching the store, so a single process behaves as before.
//
// Expiry is compared with the host clock because SQLite requires all processes
// to run on one host. Each holder also counts its own lease on a monotonic timer
// and stops when it cannot renew, so an unreachable store fails closed.
public sealed class WorkClaims
{
    internal static readonly WorkClaims Disabled = new(null, false, TimeSpan.FromSeconds(90), null);
    private readonly IDbContextFactory<AppDbContext>? factory;
    private readonly ILogger? logger;
    private readonly string owner = $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid():N}";

    public WorkClaims(IDbContextFactory<AppDbContext> factory, IConfiguration configuration, ILogger<WorkClaims> logger)
        : this(factory, configuration.GetValue("Coordination:SharedStore", false),
            TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("Coordination:LeaseSeconds", 90), 15, 3600)), logger) { }

    internal WorkClaims(IDbContextFactory<AppDbContext>? factory, bool shared, TimeSpan lease, ILogger? logger)
    { this.factory = factory; Shared = shared; Lease = lease; this.logger = logger; }

    public bool Shared { get; }
    internal TimeSpan Lease { get; }

    // Waits for one of `capacity` slots. Waiting is polled, so it is not strictly
    // first come, first served between processes.
    internal async Task<HeldClaim> AcquireAsync(string resource, int capacity, CancellationToken ct)
    {
        while (true)
        {
            if (await TryAcquireAsync(resource, capacity, ct) is { } claim) return claim;
            await Task.Delay(Random.Shared.Next(150, 400), ct);
        }
    }

    internal async Task<HeldClaim?> TryAcquireAsync(string resource, int capacity, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Shared) return HeldClaim.Unshared;
        var slots = Enumerable.Range(0, capacity).Select(slot => capacity == 1 ? resource : $"{resource}#{slot}").ToArray();
        await using var db = await factory!.CreateDbContextAsync(ct);
        var now = DateTime.UtcNow;
        // Read first: a refused upsert would still take SQLite's single write lock.
        var busy = await db.WorkClaims.AsNoTracking().Where(c => slots.Contains(c.Resource) && c.ExpiresAtUtc > now)
            .Select(c => c.Resource).ToListAsync(ct);
        foreach (var slot in slots.Except(busy, StringComparer.Ordinal))
        {
            var token = Guid.NewGuid().ToString("N");
            var started = TimeProvider.System.GetTimestamp();
            now = DateTime.UtcNow;
            var expires = now + Lease;
            // One statement decides the winner; an unexpired claim is never replaced.
            var won = await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO WorkClaims (Resource, Token, Owner, AcquiredAtUtc, ExpiresAtUtc) VALUES ({slot}, {token}, {owner}, {now}, {expires})
                ON CONFLICT (Resource) DO UPDATE SET Token = excluded.Token, Owner = excluded.Owner, AcquiredAtUtc = excluded.AcquiredAtUtc, ExpiresAtUtc = excluded.ExpiresAtUtc
                WHERE WorkClaims.ExpiresAtUtc <= excluded.AcquiredAtUtc
                """, ct);
            if (won == 1) return new HeldClaim(this, slot, token, started);
        }
        return null;
    }

    internal async Task<bool> RenewAsync(string resource, string token, CancellationToken ct)
    {
        await using var db = await factory!.CreateDbContextAsync(ct);
        var now = DateTime.UtcNow;
        var expires = now + Lease;
        // An expired claim is not revived, even if nobody has replaced it yet.
        return await db.WorkClaims.Where(c => c.Resource == resource && c.Token == token && c.ExpiresAtUtc > now)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.ExpiresAtUtc, expires), ct) == 1;
    }

    internal async Task ReleaseAsync(string resource, string token)
    {
        try
        {
            await using var db = await factory!.CreateDbContextAsync();
            await db.WorkClaims.Where(c => c.Resource == resource && c.Token == token).ExecuteDeleteAsync();
        }
        catch (Exception ex) { logger?.LogWarning("Could not release a shared work claim ({ErrorType}); it will expire", ex.GetType().Name); }
    }

    internal void RenewalFailed(Exception ex) => logger?.LogWarning("Could not renew a shared work claim ({ErrorType})", ex.GetType().Name);
}

internal sealed class HeldClaim : IAsyncDisposable
{
    internal static readonly HeldClaim Unshared = new();
    private readonly WorkClaims? claims;
    private readonly string resource = "";
    private readonly CancellationTokenSource? lost;
    private readonly CancellationTokenSource? stop;
    private readonly Task renewal = Task.CompletedTask;
    private int disposed;

    private HeldClaim() { }

    internal HeldClaim(WorkClaims claims, string resource, string token, long startedAt)
    {
        this.claims = claims; this.resource = resource; Token = token;
        lost = new CancellationTokenSource(); stop = new CancellationTokenSource();
        Lost = lost.Token;
        Extend(startedAt);
        renewal = RenewAsync(stop.Token);
    }

    // Null when claims are not shared; stored on fenced rows otherwise.
    internal string? Token { get; }
    // Cancelled when the lease can no longer be proven. Work must stop.
    internal CancellationToken Lost { get; }

    // Call inside the transaction that writes the claimed work. SQLite starts
    // write transactions immediately, so the claim cannot change before commit.
    internal async Task EnsureHeldAsync(AppDbContext db, CancellationToken ct)
    {
        if (claims is null) return;
        var now = DateTime.UtcNow;
        if (!await db.WorkClaims.AsNoTracking().AnyAsync(c => c.Resource == resource && c.Token == Token && c.ExpiresAtUtc > now, ct))
            throw new WorkClaimLostException();
    }

    // Stop a little before the store would let another process take over.
    private void Extend(long confirmedAt)
    {
        var remaining = claims!.Lease * 0.9 - TimeProvider.System.GetElapsedTime(confirmedAt);
        lost!.CancelAfter(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
    }

    private async Task RenewAsync(CancellationToken ct)
    {
        try
        {
            while (!Lost.IsCancellationRequested)
            {
                await Task.Delay(claims!.Lease / 4, ct);
                var started = TimeProvider.System.GetTimestamp();
                try
                {
                    if (!await claims.RenewAsync(resource, Token!, ct)) { await lost!.CancelAsync(); return; }
                    Extend(started);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested) { claims.RenewalFailed(ex); }
            }
        }
        catch (Exception) when (ct.IsCancellationRequested) { }
    }

    public async ValueTask DisposeAsync()
    {
        if (claims is null || Interlocked.Exchange(ref disposed, 1) != 0) return;
        await stop!.CancelAsync();
        await renewal;
        await claims.ReleaseAsync(resource, Token!);
        stop.Dispose(); lost!.Dispose();
    }
}
