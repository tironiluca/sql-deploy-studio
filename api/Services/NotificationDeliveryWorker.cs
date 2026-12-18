using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;

namespace SqlDeploy.Api.Services;

public sealed class NotificationDeliveryWorker(IDbContextFactory<AppDbContext> factory,CryptoService crypto,IScopedNotificationTransport transport,ILogger<NotificationDeliveryWorker> logger,NotificationService? legacy=null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while(!stoppingToken.IsCancellationRequested)
        {
            try {await RunOnceAsync(DateTime.UtcNow,stoppingToken);}
            catch(OperationCanceledException) when(stoppingToken.IsCancellationRequested){break;}
            catch(Exception ex){logger.LogWarning("Durable notification cycle failed: {FailureType}",ex.GetType().Name);}
            try{await Task.Delay(TimeSpan.FromSeconds(5),stoppingToken);}catch(OperationCanceledException){break;}
        }
    }
    internal async Task<int> RunOnceAsync(DateTime now,CancellationToken ct=default)
    {
        await RouteAsync(now,ct);var sent=0;
        for(var i=0;i<50;i++)
        {
            await using var db=await factory.CreateDbContextAsync(ct);
            await db.NotificationDeliveries.Where(d=>d.Status=="Delivering" && d.LeaseExpiresAtUtc<=now && d.AttemptCount>=d.MaxAttempts).ExecuteUpdateAsync(s=>s.SetProperty(d=>d.Status,"Failed").SetProperty(d=>d.ClaimNonce,(string?)null),ct);
            var candidate=await db.NotificationDeliveries.AsNoTracking().Where(d=>(d.Status=="Pending" && d.NextAttemptAtUtc<=now || d.Status=="Delivering" && d.LeaseExpiresAtUtc<=now) && d.AttemptCount<d.MaxAttempts).OrderBy(d=>d.NextAttemptAtUtc).FirstOrDefaultAsync(ct);
            if(candidate is null)break;
            var nonce=Guid.NewGuid().ToString("N");
            var claimed=await db.NotificationDeliveries.Where(d=>d.Id==candidate.Id && d.AttemptCount==candidate.AttemptCount && (d.Status=="Pending" && d.NextAttemptAtUtc<=now || d.Status=="Delivering" && d.LeaseExpiresAtUtc<=now))
                .ExecuteUpdateAsync(s=>s.SetProperty(d=>d.Status,"Delivering").SetProperty(d=>d.ClaimNonce,nonce).SetProperty(d=>d.LeaseExpiresAtUtc,now.AddMinutes(1)).SetProperty(d=>d.AttemptCount,d=>d.AttemptCount+1),ct);
            if(claimed==0)continue;
            await db.NotificationDeliveryAttempts.Where(a=>a.DeliveryId==candidate.Id && a.Outcome=="Started").ExecuteUpdateAsync(s=>s.SetProperty(a=>a.Outcome,"Interrupted").SetProperty(a=>a.FinishedAtUtc,now),ct);
            var attempt=new NotificationDeliveryAttempt{DeliveryId=candidate.Id,Number=candidate.AttemptCount+1,StartedAtUtc=now};db.NotificationDeliveryAttempts.Add(attempt);await db.SaveChangesAsync(ct);
            var outcome="Suppressed";
            try
            {
                await using var grant=await factory.CreateDbContextAsync(ct);
                await ExecutionAccess.ApplyAsync(grant,candidate.WorkspaceId ?? "legacy",candidate.UserId,WorkspacePermission.Query);
                var subscription=await grant.NotificationSubscriptions.AsNoTracking().SingleOrDefaultAsync(s=>s.Id==candidate.SubscriptionId && s.Enabled,ct);
                var record=await grant.NotificationRecords.AsNoTracking().SingleOrDefaultAsync(e=>e.Id==candidate.EventId,ct);
                if(subscription is not null && record is not null && (subscription.Kind=="*" || subscription.Kind==record.Kind) && await ScopedNotifications.VisibleAsync(grant,record,ct))
                {
                    if(subscription.Channel!="Inbox")
                    {
                        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);timeout.CancelAfter(TimeSpan.FromSeconds(20));
                        await transport.SendAsync(subscription.Channel,crypto.Decrypt(subscription.EncryptedDestination),ScopedNotifications.Payload(record),candidate.Id,timeout.Token);
                    }
                    outcome="Delivered";sent++;
                }
            }
            catch(UnauthorizedAccessException){outcome="Suppressed";}
            catch(OperationCanceledException) when(ct.IsCancellationRequested){throw;}
            catch(Exception){outcome="RetryableFailure";}
            var state=outcome=="RetryableFailure"?(attempt.Number>=candidate.MaxAttempts?"Failed":"Pending"):outcome;
            var changed=await db.NotificationDeliveries.Where(d=>d.Id==candidate.Id && d.ClaimNonce==nonce).ExecuteUpdateAsync(s=>s.SetProperty(d=>d.Status,state).SetProperty(d=>d.ClaimNonce,(string?)null).SetProperty(d=>d.LeaseExpiresAtUtc,(DateTime?)null).SetProperty(d=>d.NextAttemptAtUtc,now.AddSeconds(Math.Min(3600,30*Math.Pow(2,attempt.Number-1)))).SetProperty(d=>d.DeliveredAtUtc,outcome=="Delivered"?now:(DateTime?)null),ct);
            attempt.Outcome=changed==1?outcome:"ClaimLost";attempt.FinishedAtUtc=DateTime.UtcNow;await db.SaveChangesAsync(ct);
        }
        return sent;
    }
    private async Task RouteAsync(DateTime now,CancellationToken ct)
    {
        await using var db=await factory.CreateDbContextAsync(ct);
        var records=await db.NotificationRecords.AsNoTracking().Where(e=>e.RoutedAtUtc==null).OrderBy(e=>e.CreatedAtUtc).Take(100).ToArrayAsync(ct);
        foreach(var record in records)
        {
            if(record.WorkspaceId is null or "legacy")legacy?.QueuePersistedLegacy(record);
            // Keyset paging avoids silently dropping subscriptions in a large workspace.
            Guid? after=null;
            while(true)
            {
                var query=db.NotificationSubscriptions.AsNoTracking().Where(s=>s.Enabled && (s.WorkspaceId ?? "legacy")==record.WorkspaceId && s.CreatedAtUtc<=record.CreatedAtUtc && (s.Kind=="*" || s.Kind==record.Kind));
                if(after.HasValue)query=query.Where(s=>s.Id.CompareTo(after.Value)>0);
                var subscriptions=await query.OrderBy(s=>s.Id).Take(200).ToArrayAsync(ct);if(subscriptions.Length==0)break;
                await using var transaction=await db.Database.BeginTransactionAsync(ct);
                foreach(var subscription in subscriptions)
                {
                    var deliveryId=Guid.NewGuid();var scope=record.WorkspaceId;var pending="Pending";
                    await db.Database.ExecuteSqlInterpolatedAsync($"INSERT OR IGNORE INTO NotificationDeliveries (Id,WorkspaceId,UserId,SubscriptionId,EventId,DedupeKey,Status,AttemptCount,MaxAttempts,NextAttemptAtUtc) VALUES ({deliveryId},{scope},{subscription.UserId},{subscription.Id},{record.Id},{record.DedupeKey},{pending},0,5,{now})",ct);
                }
                await transaction.CommitAsync(ct);after=subscriptions[^1].Id;if(subscriptions.Length<200)break;
            }
            await db.NotificationRecords.Where(e=>e.Id==record.Id && e.RoutedAtUtc==null).ExecuteUpdateAsync(s=>s.SetProperty(e=>e.RoutedAtUtc,now),ct);
        }
    }
}
