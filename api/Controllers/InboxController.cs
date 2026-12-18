using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;

namespace SqlDeploy.Api.Controllers;

[ApiController,Route("api/inbox")]
public sealed class InboxController(AppDbContext db,CryptoService crypto,IConfiguration config) : ControllerBase
{
    public sealed record SaveSubscription(string Kind="*",string Channel="Inbox",string? Destination=null,bool Enabled=true,string? Revision=null);
    [HttpGet("subscriptions")]
    public async Task<IActionResult> Subscriptions()=>Ok(await db.NotificationSubscriptions.AsNoTracking().OrderBy(s=>s.CreatedAtUtc).Select(s=>new{s.Id,s.Kind,s.Channel,s.Enabled,s.Revision,s.CreatedAtUtc}).Take(101).ToArrayAsync());
    [HttpPost("subscriptions")]
    public Task<IActionResult> Create(SaveSubscription request)=>Save(null,request);
    [HttpPut("subscriptions/{id:guid}")]
    public Task<IActionResult> Update(Guid id,SaveSubscription request)=>Save(id,request);
    private async Task<IActionResult> Save(Guid? id,SaveSubscription request)
    {
        if(request.Kind!="*" && !NotificationKinds.All.Contains(request.Kind))return BadRequest(new{message="Choose a supported event kind."});
        var subscription=id.HasValue?await db.NotificationSubscriptions.SingleOrDefaultAsync(s=>s.Id==id):new NotificationSubscription{UserId=db.ActorUserId!.Value,Channel=request.Channel};
        if(subscription is null)return NotFound();
        if(id.HasValue && (subscription.Revision!=request.Revision || subscription.Channel!=request.Channel))return Conflict(new{message="Refresh the subscription revision; create another subscription to change channel."});
        if(!id.HasValue && await db.NotificationSubscriptions.CountAsync()>=100)return Conflict(new{message="Disable or update existing subscriptions; the account/workspace limit is 100."});
        if(id.HasValue && !request.Enabled && request.Destination is null){subscription.Kind=request.Kind;subscription.Enabled=false;subscription.Revision=Guid.NewGuid().ToString("N");await db.SaveChangesAsync();return Ok(new{subscription.Id,subscription.Revision});}
        var destination=request.Destination ?? (id.HasValue && subscription.Channel!="Inbox"?crypto.Decrypt(subscription.EncryptedDestination):"");
        try{ScopedNotifications.ValidateDestination(request.Channel,destination,config);}catch(ArgumentException ex){return BadRequest(new{message=ex.Message});}
        subscription.Kind=request.Kind;subscription.Enabled=request.Enabled;subscription.EncryptedDestination=destination.Length==0?"":crypto.Encrypt(destination);subscription.Revision=Guid.NewGuid().ToString("N");if(!id.HasValue)db.NotificationSubscriptions.Add(subscription);await db.SaveChangesAsync();return Ok(new{subscription.Id,subscription.Revision});
    }
    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        var deliveries=await (from delivery in db.NotificationDeliveries.AsNoTracking() join record in db.NotificationRecords.AsNoTracking() on delivery.EventId equals record.Id orderby record.CreatedAtUtc descending select delivery).Take(201).ToArrayAsync(ct);var result=new List<object>();
        foreach(var delivery in deliveries.Take(200))
        {
            var record=await db.NotificationRecords.AsNoTracking().SingleOrDefaultAsync(e=>e.Id==delivery.EventId,ct);if(record is null || !await ScopedNotifications.VisibleAsync(db,record,ct))continue;
            var channel=await db.NotificationSubscriptions.Where(s=>s.Id==delivery.SubscriptionId).Select(s=>s.Channel).SingleAsync(ct);
            var attempts=await db.NotificationDeliveryAttempts.AsNoTracking().Where(a=>a.DeliveryId==delivery.Id).OrderBy(a=>a.Number).Select(a=>new{a.Number,a.Outcome,a.StartedAtUtc,a.FinishedAtUtc}).ToArrayAsync(ct);
            result.Add(new{delivery.Id,delivery.Status,delivery.AttemptCount,delivery.ReadAtUtc,delivery.DeliveredAtUtc,channel,record.Kind,record.ResourceType,record.ResourceId,createdAtUtc=DateTime.SpecifyKind(record.CreatedAtUtc,DateTimeKind.Utc),payload=ScopedNotifications.Payload(record),attempts});
        }
        return Ok(new{items=result,truncated=deliveries.Length>200});
    }
    [HttpPost("{id:guid}/read")]
    public async Task<IActionResult> Read(Guid id)
    {
        var delivery=await db.NotificationDeliveries.SingleOrDefaultAsync(d=>d.Id==id);if(delivery is null)return NotFound();var record=await db.NotificationRecords.SingleAsync(e=>e.Id==delivery.EventId);if(!await ScopedNotifications.VisibleAsync(db,record))return Forbid();delivery.ReadAtUtc??=DateTime.UtcNow;await db.SaveChangesAsync();return NoContent();
    }
    [HttpPost("{id:guid}/retry")]
    public async Task<IActionResult> Retry(Guid id)
    {
        var delivery=await db.NotificationDeliveries.AsNoTracking().SingleOrDefaultAsync(d=>d.Id==id);if(delivery is null)return NotFound();var record=await db.NotificationRecords.SingleAsync(e=>e.Id==delivery.EventId);if(!await ScopedNotifications.VisibleAsync(db,record))return Forbid();
        // The same stable delivery ID is reused; delivered notifications cannot be resent.
        var changed=await db.NotificationDeliveries.Where(d=>d.Id==id && d.Status=="Failed" && d.MaxAttempts<25).ExecuteUpdateAsync(s=>s.SetProperty(d=>d.Status,"Pending").SetProperty(d=>d.MaxAttempts,d=>d.MaxAttempts+5).SetProperty(d=>d.NextAttemptAtUtc,DateTime.UtcNow));
        return changed==1?Ok():Conflict(new{message="Only failed deliveries can be retried."});
    }
}
