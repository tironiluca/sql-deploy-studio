using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Persistence;

namespace SqlDeploy.Api.Services;

public sealed class LegacyNotificationWorker(IDbContextFactory<AppDbContext> factory,CryptoService crypto,NotificationService notifications,ILogger<LegacyNotificationWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while(!stoppingToken.IsCancellationRequested)
        {
            try{await RunOnceAsync(DateTime.UtcNow,stoppingToken);}catch(OperationCanceledException) when(stoppingToken.IsCancellationRequested){break;}catch(Exception ex){logger.LogWarning("Legacy notification cycle failed: {FailureType}",ex.GetType().Name);}
            try{await Task.Delay(TimeSpan.FromSeconds(5),stoppingToken);}catch(OperationCanceledException){break;}
        }
    }
    internal async Task RunOnceAsync(DateTime now,CancellationToken ct=default)
    {
        await using var db=await factory.CreateDbContextAsync(ct);
        await db.LegacyNotificationOutbox.Where(n=>n.Status=="Delivering" && n.LeaseExpiresAtUtc<=now && n.AttemptCount>=5).ExecuteUpdateAsync(s=>s.SetProperty(n=>n.Status,"Failed"),ct);
        var candidates=await db.LegacyNotificationOutbox.AsNoTracking().Where(n=>n.AttemptCount<5 && (n.Status=="Pending" && n.NextAttemptAtUtc<=now || n.Status=="Delivering" && n.LeaseExpiresAtUtc<=now)).OrderBy(n=>n.NextAttemptAtUtc).Take(20).ToArrayAsync(ct);
        foreach(var candidate in candidates)
        {
            var nonce=Guid.NewGuid().ToString("N");var claim=await db.LegacyNotificationOutbox.Where(n=>n.Id==candidate.Id && n.AttemptCount==candidate.AttemptCount && (n.Status=="Pending" || n.Status=="Delivering" && n.LeaseExpiresAtUtc<=now))
                .ExecuteUpdateAsync(s=>s.SetProperty(n=>n.Status,"Delivering").SetProperty(n=>n.ClaimNonce,nonce).SetProperty(n=>n.LeaseExpiresAtUtc,now.AddMinutes(1)).SetProperty(n=>n.AttemptCount,n=>n.AttemptCount+1),ct);if(claim==0)continue;
            var attempts=(JsonSerializer.Deserialize<List<LegacyAttempt>>(candidate.AttemptsJson) ?? []).Select(a=>a.Outcome=="Started"?a with{Outcome="Interrupted"}:a).ToList();attempts.Add(new(candidate.AttemptCount+1,now,"Started"));
            await db.LegacyNotificationOutbox.Where(n=>n.Id==candidate.Id && n.ClaimNonce==nonce).ExecuteUpdateAsync(s=>s.SetProperty(n=>n.AttemptsJson,JsonSerializer.Serialize(attempts,(JsonSerializerOptions?)null)),ct);
            var outcome="Suppressed";
            try{
                if(!await db.LegacyWorkspaceStates.AnyAsync(ct)){
                    var content=crypto.Decrypt(candidate.EncryptedPayload);if(ReleaseService.Hash(content)!=candidate.PayloadSha256)throw new InvalidOperationException("Invalid notification hash.");
                    using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);timeout.CancelAfter(TimeSpan.FromSeconds(20));await notifications.SendLegacyAsync(candidate.Channel,JsonSerializer.Deserialize<NotificationEvent>(content)!,candidate.Id,timeout.Token);outcome="Delivered";
                }
            }catch(OperationCanceledException) when(ct.IsCancellationRequested){throw;}catch(Exception){outcome="RetryableFailure";}
            attempts[^1]=attempts[^1] with{Outcome=outcome};var status=outcome=="RetryableFailure"?(candidate.AttemptCount>=4?"Failed":"Pending"):outcome;var json=JsonSerializer.Serialize(attempts);
            await db.LegacyNotificationOutbox.Where(n=>n.Id==candidate.Id && n.ClaimNonce==nonce).ExecuteUpdateAsync(s=>s.SetProperty(n=>n.Status,status).SetProperty(n=>n.ClaimNonce,(string?)null).SetProperty(n=>n.LeaseExpiresAtUtc,(DateTime?)null).SetProperty(n=>n.NextAttemptAtUtc,now.AddSeconds(30*Math.Pow(2,candidate.AttemptCount))).SetProperty(n=>n.AttemptsJson,json),ct);
        }
    }
    private sealed record LegacyAttempt(int Number,DateTime StartedAtUtc,string Outcome);
}
