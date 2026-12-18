using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SqlDeploy.Api.Services;
using Microsoft.EntityFrameworkCore;

namespace SqlDeploy.Api.Controllers;

[ApiController]
[Route("api/notifications")]
public class NotificationsController : ControllerBase
{
    private readonly INotificationService _notifications;
    public NotificationsController(INotificationService notifications) => _notifications = notifications;

    // Which channels are configured. The webhook URL and SMTP details are secrets
    // and are never returned, only whether each channel is set up.
    [HttpGet("status")]
    public IActionResult Status() => Ok(_notifications.Status);

    // Sends a clearly labelled test message to every configured channel. Limited
    // to approvers so any user in the app group cannot spam the shared channel.
    [Authorize(Policy = "CanAdminister")]
    [HttpPost("test")]
    public async Task<IActionResult> Test(CancellationToken ct)
        => Ok(await _notifications.SendTestAsync(User?.Identity?.Name ?? "api", ct));

    [Authorize(Policy="CanAdminister")]
    [HttpGet("deliveries")]
    public async Task<IActionResult> Deliveries([FromServices] Persistence.AppDbContext db,CancellationToken ct)
        => Ok(await db.LegacyNotificationOutbox.AsNoTracking().OrderByDescending(n=>n.CreatedAtUtc).Take(200).Select(n=>new{n.Id,n.Channel,n.Status,n.AttemptCount,n.AttemptsJson,n.CreatedAtUtc,n.NextAttemptAtUtc}).ToArrayAsync(ct));
}
