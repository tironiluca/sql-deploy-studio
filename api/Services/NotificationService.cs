using System.Net;
using System.Net.Mail;
using System.Text;
using System.Text.Json;
using Serilog;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Persistence;

namespace SqlDeploy.Api.Services;

public static class NotificationKinds
{
    public const string ApprovalRequested = "ApprovalRequested";
    public const string DeploymentScheduled = "DeploymentScheduled";
    public const string DeploymentFinished = "DeploymentFinished";
    public const string DeploymentRejected = "DeploymentRejected";
    public const string DeploymentCancelled = "DeploymentCancelled";
    public const string SchemaPollingFailed = "SchemaPollingFailed";
    public const string OutOfBandChange = "OutOfBandChange";
    public const string Test = "Test";

    public static readonly string[] All = [ApprovalRequested, DeploymentScheduled, DeploymentFinished, DeploymentRejected, DeploymentCancelled, SchemaPollingFailed, OutOfBandChange];
}

// Severity is one of "info", "success", "warning", "error". Facts are short
// key/value details (requester, connections, ...). Never put SQL text or
// connection strings in either: a notification leaves this system.
public sealed record NotificationEvent(string Kind, string Title, string Message, string Severity = "info",
    string? Link = null, IReadOnlyList<KeyValuePair<string, string>>? Facts = null);

public sealed record NotificationChannelStatus(bool Webhook, string? WebhookFormat, bool Email, string[] Events, string? BaseUrl);
public sealed record NotificationTestResult(bool Sent, string[] Channels, string[] Errors);

public interface INotificationService
{
    // Production notifications persist with their originating business transition.
    void Notify(NotificationEvent notification);
    NotificationChannelStatus Status { get; }
    Task<NotificationTestResult> SendTestAsync(string requestedBy, CancellationToken ct = default);
    // Builds an absolute link into the UI, or null when Notifications:BaseUrl is not set.
    string? LinkTo(string? fragment = null);
}

// Outbound alerts to a chat webhook (Teams workflow, Slack or a generic JSON
// receiver) and/or an SMTP mailbox. Everything is configured under
// "Notifications" (see docs/notifications.md); with nothing configured this
// service is a no-op. The webhook URL and SMTP password are secrets, so they
// belong in environment variables (Notifications__WebhookUrl) and are never
// logged or returned by the API.
public sealed class NotificationService : INotificationService
{
    private readonly IConfiguration _config;
    private readonly IHttpClientFactory _http;
    private readonly SemaphoreSlim _inFlight = new(4);
    private readonly IDbContextFactory<AppDbContext>? _factory;
    private readonly CryptoService? _crypto;

    public NotificationService(IConfiguration config, IHttpClientFactory http,IDbContextFactory<AppDbContext>? factory=null,CryptoService? crypto=null) { _config = config; _http = http;_factory=factory;_crypto=crypto; }

    private string? WebhookUrl => Trimmed(_config["Notifications:WebhookUrl"]);
    private string WebhookFormat => NormalizeFormat(_config["Notifications:WebhookFormat"]);
    private string? SmtpHost => Trimmed(_config["Notifications:Smtp:Host"]);
    private string[] Recipients => SplitAddresses(_config["Notifications:Smtp:To"]);
    private bool EmailConfigured => SmtpHost is not null && Recipients.Length > 0 && Trimmed(_config["Notifications:Smtp:From"]) is not null;
    private string[] EnabledEvents => (_config.GetSection("Notifications:Events").Get<string[]>() ?? []).Where(e => e.Length > 0).ToArray();

    public NotificationChannelStatus Status => new(WebhookUrl is not null, WebhookUrl is null ? null : WebhookFormat, EmailConfigured,
        EnabledEvents.Length == 0 ? NotificationKinds.All : EnabledEvents, Trimmed(_config["Notifications:BaseUrl"]));

    public string? LinkTo(string? fragment = null)
    {
        var baseUrl = Trimmed(_config["Notifications:BaseUrl"]);
        if (baseUrl is null) return null;
        return string.IsNullOrEmpty(fragment) ? baseUrl.TrimEnd('/') + "/" : baseUrl.TrimEnd('/') + "/#" + fragment;
    }

    public void Notify(NotificationEvent notification)
    {
        try
        {
            if (WebhookUrl is null && !EmailConfigured) return;
            var enabled = EnabledEvents;
            if (enabled.Length > 0 && !enabled.Contains(notification.Kind, StringComparer.OrdinalIgnoreCase)) return;
            if(_factory is not null && _crypto is not null)
            {
                // The worker routes the transactional source outbox, including after a crash
                // between the originating commit and this optional notification call.
                return;
            }
            // Isolated transport tests may construct this service without a database.
            _ = Task.Run(() => SendAllAsync(notification, CancellationToken.None));
        }
        catch (Exception ex) { Log.Warning("Could not persist {Kind} notification: {FailureType}", notification.Kind,ex.GetType().Name); }
    }

    internal void QueuePersistedLegacy(Models.NotificationRecord record)
    {
        if(_factory is null || _crypto is null || record.WorkspaceId is not (null or "legacy"))return;
        if(EnabledEvents.Length>0 && !EnabledEvents.Contains(record.Kind,StringComparer.OrdinalIgnoreCase))return;
        using var db=_factory.CreateDbContext();if(db.LegacyWorkspaceStates.Any())return;
        var content=JsonSerializer.Serialize(ScopedNotifications.Payload(record) with{Link=LinkTo(record.ResourceType=="Deployment"?"history":"schemaPolling")});var hash=ReleaseService.Hash(content);var encrypted=_crypto.Encrypt(content);
        foreach(var channel in new[]{WebhookUrl is null?null:"webhook",EmailConfigured?"email":null}.OfType<string>())
        {
            var id=new Guid(Convert.FromHexString(ReleaseService.Hash(record.DedupeKey+"\0"+channel))[..16]);var now=DateTime.UtcNow;var status="Pending";var attempts="[]";
            db.Database.ExecuteSqlInterpolated($"INSERT OR IGNORE INTO LegacyNotificationOutbox (Id,Channel,PayloadSha256,EncryptedPayload,Status,AttemptCount,AttemptsJson,NextAttemptAtUtc,CreatedAtUtc) VALUES ({id},{channel},{hash},{encrypted},{status},0,{attempts},{now},{now})");
        }
    }

    internal Task SendLegacyAsync(string channel,NotificationEvent notification,Guid deliveryId,CancellationToken ct)=>channel switch
    {
        "webhook" when WebhookUrl is not null=>SendWebhookAsync(notification,ct,deliveryId),
        "email" when EmailConfigured=>SendEmailAsync(notification,ct,deliveryId),
        _=>throw new InvalidOperationException("The Legacy channel is no longer configured.")
    };

    public async Task<NotificationTestResult> SendTestAsync(string requestedBy, CancellationToken ct = default)
    {
        var evt = new NotificationEvent(NotificationKinds.Test, "SQL Deploy test notification",
            $"This is a test message requested by {requestedBy}. If you can read it, notifications are working.", "info", LinkTo(),
            [new("Requested by", requestedBy)]);
        var channels = new List<string>(); var errors = new List<string>();
        if (WebhookUrl is not null)
        {
            try { await SendWebhookAsync(evt, ct); channels.Add("webhook"); }
            catch (Exception ex) { errors.Add("webhook: " + Describe(ex)); }
        }
        if (EmailConfigured)
        {
            try { await SendEmailAsync(evt, ct); channels.Add("email"); }
            catch (Exception ex) { errors.Add("email: " + Describe(ex)); }
        }
        if (channels.Count == 0 && errors.Count == 0) errors.Add("No notification channel is configured.");
        return new NotificationTestResult(channels.Count > 0 && errors.Count == 0, channels.ToArray(), errors.ToArray());
    }

    private async Task SendAllAsync(NotificationEvent evt, CancellationToken ct)
    {
        await _inFlight.WaitAsync(ct);
        try
        {
            if (WebhookUrl is not null) await Attempt("webhook", evt, () => SendWebhookAsync(evt, ct));
            if (EmailConfigured) await Attempt("email", evt, () => SendEmailAsync(evt, ct));
        }
        finally { _inFlight.Release(); }
    }

    // One retry for transient failures. The exception text is logged but the
    // webhook URL (a secret) is not part of it - see Describe.
    private static async Task Attempt(string channel, NotificationEvent evt, Func<Task> send)
    {
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            try { await send(); return; }
            catch (Exception ex)
            {
                if (attempt == 2) Log.Warning("Could not send {Kind} notification by {Channel}: {Error}", evt.Kind, channel, Describe(ex));
                else await Task.Delay(TimeSpan.FromSeconds(2));
            }
        }
    }

    private static string Describe(Exception ex) => ex is HttpRequestException { StatusCode: { } code } ? $"HTTP {(int)code}" : ex.GetType().Name;

    private async Task SendWebhookAsync(NotificationEvent evt, CancellationToken ct,Guid? deliveryId=null)
    {
        var client = _http.CreateClient("notifications");
        client.Timeout = TimeSpan.FromSeconds(15);
        using var content = new StringContent(NotificationPayloads.Webhook(WebhookFormat, evt), Encoding.UTF8, "application/json");
        using var request=new HttpRequestMessage(HttpMethod.Post,WebhookUrl!){Content=content};if(deliveryId.HasValue)request.Headers.Add("Idempotency-Key",deliveryId.Value.ToString());
        using var response = await client.SendAsync(request, ct);
        if (!response.IsSuccessStatusCode) throw new HttpRequestException("Webhook rejected the message.", null, response.StatusCode);
    }

    private async Task SendEmailAsync(NotificationEvent evt, CancellationToken ct,Guid? deliveryId=null)
    {
        var port = _config.GetValue("Notifications:Smtp:Port", 25);
        using var client = new SmtpClient(SmtpHost!, port) { EnableSsl = _config.GetValue("Notifications:Smtp:EnableSsl", false), Timeout = 20000 };
        var user = Trimmed(_config["Notifications:Smtp:UserName"]);
        if (user is not null) client.Credentials = new NetworkCredential(user, _config["Notifications:Smtp:Password"] ?? string.Empty);
        using var mail = new MailMessage { From = new MailAddress(Trimmed(_config["Notifications:Smtp:From"])!), Subject = NotificationPayloads.EmailSubject(evt), Body = NotificationPayloads.EmailBody(evt) };
        foreach (var to in Recipients) mail.To.Add(to);
        if(deliveryId.HasValue)mail.Headers.Add("X-SqlDeploy-Delivery",deliveryId.Value.ToString());
        ct.ThrowIfCancellationRequested();
        await client.SendMailAsync(mail, ct);
    }

    internal static string? Trimmed(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    internal static string NormalizeFormat(string? value) => value?.Trim().ToLowerInvariant() switch { "slack" => "Slack", "json" => "Json", _ => "Teams" };
    internal static string[] SplitAddresses(string? value) => (value ?? string.Empty).Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

public static class NotificationPayloads
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false, DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    public static string EmailSubject(NotificationEvent e) => "[SQL Deploy] " + e.Title;

    public static string EmailBody(NotificationEvent e)
    {
        var body = new StringBuilder(e.Message).AppendLine();
        if (e.Facts is { Count: > 0 })
        {
            body.AppendLine();
            foreach (var fact in e.Facts) body.Append(fact.Key).Append(": ").AppendLine(fact.Value);
        }
        if (e.Link is not null) body.AppendLine().Append("Open SQL Deploy: ").AppendLine(e.Link);
        return body.ToString();
    }

    public static string Webhook(string format, NotificationEvent e) => format switch
    {
        "Slack" => Slack(e),
        "Json" => Generic(e),
        _ => Teams(e),
    };

    // Microsoft Teams "Workflows" webhook: an Adaptive Card wrapped in a message.
    public static string Teams(NotificationEvent e)
    {
        var body = new List<object>
        {
            new Dictionary<string, object?> { ["type"] = "TextBlock", ["text"] = Prefix(e.Severity) + e.Title, ["weight"] = "Bolder", ["size"] = "Medium", ["wrap"] = true, ["color"] = TeamsColor(e.Severity) },
            new Dictionary<string, object?> { ["type"] = "TextBlock", ["text"] = e.Message, ["wrap"] = true },
        };
        if (e.Facts is { Count: > 0 })
            body.Add(new Dictionary<string, object?> { ["type"] = "FactSet", ["facts"] = e.Facts.Select(f => new Dictionary<string, string> { ["title"] = f.Key, ["value"] = f.Value }).ToArray() });
        var card = new Dictionary<string, object?>
        {
            ["$schema"] = "http://adaptivecards.io/schemas/adaptive-card.json",
            ["type"] = "AdaptiveCard",
            ["version"] = "1.4",
            ["body"] = body,
        };
        if (e.Link is not null)
            card["actions"] = new[] { new Dictionary<string, string> { ["type"] = "Action.OpenUrl", ["title"] = "Open SQL Deploy", ["url"] = e.Link } };
        return JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["type"] = "message",
            ["attachments"] = new[] { new Dictionary<string, object?> { ["contentType"] = "application/vnd.microsoft.card.adaptive", ["contentUrl"] = null, ["content"] = card } },
        }, Json);
    }

    public static string Slack(NotificationEvent e)
    {
        var text = new StringBuilder().Append(Prefix(e.Severity)).Append('*').Append(SlackEscape(e.Title)).Append("*\n").Append(SlackEscape(e.Message));
        if (e.Facts is { Count: > 0 }) foreach (var f in e.Facts) text.Append("\n• ").Append(SlackEscape(f.Key)).Append(": ").Append(SlackEscape(f.Value));
        if (e.Link is not null) text.Append("\n<").Append(e.Link).Append("|Open SQL Deploy>");
        return JsonSerializer.Serialize(new { text = text.ToString() }, Json);
    }

    public static string Generic(NotificationEvent e) => JsonSerializer.Serialize(new
    {
        kind = e.Kind, title = e.Title, message = e.Message, severity = e.Severity, link = e.Link,
        facts = e.Facts?.ToDictionary(f => f.Key, f => f.Value), timestampUtc = DateTime.UtcNow,
    }, Json);

    private static string Prefix(string severity) => severity switch { "success" => "✅ ", "warning" => "⚠️ ", "error" => "❌ ", _ => "" };
    private static string TeamsColor(string severity) => severity switch { "success" => "Good", "warning" => "Warning", "error" => "Attention", _ => "Default" };
    private static string SlackEscape(string text) => text.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal).Replace(">", "&gt;", StringComparison.Ordinal);
}
