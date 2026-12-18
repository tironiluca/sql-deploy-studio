using System.Net.Mail;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;

namespace SqlDeploy.Api.Services;

public static class ScopedNotifications
{
    public static async Task<bool> VisibleAsync(AppDbContext db, NotificationRecord record, CancellationToken ct=default)
    {
        if ((record.WorkspaceId ?? "legacy") != db.ActiveWorkspace || !db.Permissions.HasFlag(WorkspacePermission.Query)) return false;
        if (record.ResourceType == "Deployment")
        {
            var deployment=await db.Deployments.AsNoTracking().SingleOrDefaultAsync(d=>d.Id==record.ResourceId,ct);if(deployment is null)return false;
            var targets=await db.Targets.AsNoTracking().Where(t=>deployment.TargetIds.Contains(t.Id)).ToArrayAsync(ct);
            if(targets.Length!=deployment.TargetIds.Distinct().Count())return false;
            foreach(var target in targets)if(!await db.EnvironmentAllowedAsync(target,WorkspacePermission.Query,ct))return false;
            var plan=await EnvironmentVisibility.DeploymentPlanAsync(db,deployment);
            return deployment.TargetIds.Length>0 && (await EnvironmentVisibility.TargetsAsync(db,deployment.TargetIds,WorkspacePermission.Query,plan,ct)).Count==deployment.TargetIds.Distinct().Count();
        }
        if(record.ResourceType == "SchemaPollingRun")
        {
            var run=await db.SchemaPollingRuns.AsNoTracking().SingleOrDefaultAsync(r=>r.Id==record.ResourceId,ct);if(run is null)return false;
            var task=await db.SchemaPollingTasks.AsNoTracking().SingleOrDefaultAsync(t=>t.Id==run.TaskId,ct);if(task is null)return false;
            var target=await db.Targets.AsNoTracking().SingleOrDefaultAsync(t=>t.Id==task.TargetId,ct);
            return target is not null && await db.EnvironmentAllowedAsync(target,WorkspacePermission.Query,ct) && await EnvironmentVisibility.EnvironmentAsync(db,run.SourceEnvironment,WorkspacePermission.Query,ct);
        }
        return false;
    }
    public static NotificationEvent Payload(NotificationRecord record)=>new(record.Kind,$"SQL Deploy · {record.Kind}",$"{record.ResourceType} {record.ResourceId}: {record.State}.",record.State is "Failed" or "NeedsReconciliation" or "RollbackFailed" ? "error" : "info");
    public static void ValidateDestination(string channel,string? destination,IConfiguration config)
    {
        if(channel=="Inbox") {if(!string.IsNullOrEmpty(destination))throw new ArgumentException("Inbox subscriptions have no external destination.");return;}
        if(string.IsNullOrWhiteSpace(destination) || destination.Length>4000)throw new ArgumentException("Supply a bounded destination.");
        if(channel=="Email") {if(!MailAddress.TryCreate(destination,out var address) || address.Address!=destination)throw new ArgumentException("Supply one email address.");return;}
        if(channel=="Webhook" && Uri.TryCreate(destination,UriKind.Absolute,out var uri) && uri.Scheme=="https" && uri.UserInfo.Length==0 && uri.Fragment.Length==0 && (config.GetSection("Notifications:AllowedWebhookHosts").Get<string[]>() ?? []).Contains(uri.IdnHost,StringComparer.OrdinalIgnoreCase))return;
        throw new ArgumentException("Choose Inbox, Email, or an HTTPS webhook on the server's exact allowed-host list.");
    }
}

public interface IScopedNotificationTransport
{
    Task SendAsync(string channel,string destination,NotificationEvent payload,Guid deliveryId,CancellationToken ct);
}

public sealed class ScopedNotificationTransport(IHttpClientFactory http,IConfiguration config) : IScopedNotificationTransport
{
    public async Task SendAsync(string channel,string destination,NotificationEvent payload,Guid deliveryId,CancellationToken ct)
    {
        ScopedNotifications.ValidateDestination(channel,destination,config);
        if(channel=="Webhook")
        {
            var client=http.CreateClient("scoped-notifications");
            using var request=new HttpRequestMessage(HttpMethod.Post,destination){Content=new StringContent(JsonSerializer.Serialize(new{deliveryId,payload.Kind,payload.Title,payload.Message,payload.Severity}),Encoding.UTF8,"application/json")};
            request.Headers.Add("Idempotency-Key",deliveryId.ToString());using var response=await client.SendAsync(request,ct);response.EnsureSuccessStatusCode();return;
        }
        if(channel=="Email")
        {
            var host=config["Notifications:Smtp:Host"] ?? throw new InvalidOperationException("SMTP unavailable.");
            using var client=new SmtpClient(host,config.GetValue("Notifications:Smtp:Port",25)){EnableSsl=config.GetValue("Notifications:Smtp:EnableSsl",false)};
            if(config["Notifications:Smtp:UserName"] is {} user)client.Credentials=new System.Net.NetworkCredential(user,config["Notifications:Smtp:Password"]);
            using var message=new MailMessage(config["Notifications:Smtp:From"] ?? throw new InvalidOperationException("SMTP unavailable."),destination){Subject=NotificationPayloads.EmailSubject(payload),Body=NotificationPayloads.EmailBody(payload)};
            message.Headers.Add("X-SqlDeploy-Delivery",deliveryId.ToString());await client.SendMailAsync(message,ct);return;
        }
        throw new InvalidOperationException("Unsupported external channel.");
    }
}
