using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

// A real deployment, delivered by the real transport to a mail server and an
// HTTPS receiver on this machine that fail before they accept.
public sealed class NotificationSqlTests
{
    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task EventsSurviveFailingReceiversAndARestartAndStopWhenAccessIsRevoked()
    {
        await using var mail = new MailServer();
        await using var hook = await WebhookReceiver.StartAsync();
        var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Notifications:Smtp:Host"] = "127.0.0.1", ["Notifications:Smtp:Port"] = mail.Port.ToString(), ["Notifications:Smtp:From"] = "studio@example.test",
            ["Notifications:AllowedWebhookHosts:0"] = "localhost"
        }).Build();
        var transport = new ScopedNotificationTransport(hook, settings);
        await using var pipeline = await ReviewedPipeline.StartAsync(settings: settings);
        await pipeline.MemberAsync("Bob", "QueryUser");
        await SubscribeAsync("Alice", "Email", "alice@example.test");
        await SubscribeAsync("Alice", "Webhook", hook.Address + "hook");
        await SubscribeAsync("Bob", "Email", "bob@example.test");
        var (target, database) = await pipeline.TargetAsync("Target");
        await pipeline.MigrationAsync("0100_notify.sql", "CREATE TABLE dbo.PrivateName(Id int NOT NULL);\nGO\nINSERT INTO dbo.PrivateName VALUES (1);\nGO\nINSERT INTO dbo.PrivateName VALUES (2);");

        // 1. Both of Alice's receivers fail; Bob's mail arrives.
        mail.RejectOnce("alice@example.test");
        hook.Answer(HttpStatusCode.ServiceUnavailable);
        var deployment = await pipeline.SubmitAsync("Notify", null, target);
        var now = DateTime.UtcNow.AddSeconds(1);
        Assert.Equal(1, await pipeline.DeliverAsync(transport, now));
        Assert.Equal("bob@example.test", Assert.Single(mail.Accepted).To);

        // 2. After a restart the mail arrives. The receiver now redirects, which is not followed.
        await pipeline.RestartAsync();
        hook.Answer(HttpStatusCode.Redirect);
        Assert.Equal(1, await pipeline.DeliverAsync(transport, now.AddMinutes(2)));
        Assert.Equal(2, mail.Accepted.Count);

        // 3. The receiver accepts. Every attempt carried the same key, and nothing is sent twice.
        Assert.Equal(1, await pipeline.DeliverAsync(transport, now.AddMinutes(20)));
        Assert.Equal(0, await pipeline.DeliverAsync(transport, now.AddMinutes(40)));
        Assert.Equal(["/hook", "/hook", "/hook"], hook.Requests.Select(r => r.Path));
        Assert.Single(hook.Requests.Select(r => r.Key).Distinct());
        Assert.Equal(2, mail.Accepted.Count);
        var inbox = await pipeline.Admin.GetFromJsonAsync<JsonElement>("/api/inbox");
        Assert.Equal(["RetryableFailure", "RetryableFailure", "Delivered"], inbox.GetProperty("items").EnumerateArray()
            .Single(item => item.GetProperty("channel").GetString() == "Webhook").GetProperty("attempts").EnumerateArray().Select(a => a.GetProperty("outcome").GetString()));

        // 4. Bob reads the first log lines, then loses access: no more log lines and no more mail.
        await pipeline.StartWorkerAsync();
        await pipeline.ApproveAsync(deployment);
        Assert.Equal("Succeeded", await pipeline.FinishAsync(deployment));
        var first = await ReplayAsync("Bob", 0, 2);
        Assert.Equal(2, first.GetProperty("entries").GetArrayLength());
        Assert.True(first.GetProperty("hasMore").GetBoolean());
        await pipeline.ChangeAsync(async db =>
        {
            var bob = await db.Users.Where(u => u.DisplayName.Contains("Bob")).Select(u => u.Id).SingleAsync();
            db.ProjectMemberships.Remove(await db.ProjectMemberships.SingleAsync(m => m.UserId == bob));
        });
        using (var refused = await pipeline.As("Bob").GetAsync($"/api/deployments/{deployment}/log-replay?after={first.GetProperty("nextCursor").GetInt64()}"))
            Assert.Contains(refused.StatusCode, new[] { HttpStatusCode.Forbidden, HttpStatusCode.NotFound });
        Assert.Equal(2, await pipeline.DeliverAsync(transport, DateTime.UtcNow.AddMinutes(1)));
        Assert.Equal(["alice@example.test", "alice@example.test", "bob@example.test"], mail.Accepted.Select(m => m.To).Order());

        // 5. Alice reads the whole log in pages, with a restart in between, in order and without gaps.
        var all = (await ReplayAsync("Alice", 0, 500)).GetProperty("entries").EnumerateArray().Select(Cursor).ToArray();
        var paged = new List<long>();
        for (var more = true; more;)
        {
            var page = await ReplayAsync("Alice", paged.LastOrDefault(), 2);
            paged.AddRange(page.GetProperty("entries").EnumerateArray().Select(Cursor));
            more = page.GetProperty("hasMore").GetBoolean();
            if (paged.Count == 2) await pipeline.RestartAsync();
        }
        Assert.Equal(all, paged);
        Assert.Equal(all.Order().Distinct(), all);

        // Messages name the event and the run, never the SQL or the database.
        foreach (var text in mail.Accepted.Select(m => m.Text).Concat(hook.Requests.Select(r => r.Body)))
        {
            Assert.Contains(deployment.ToString(), text);
            Assert.DoesNotContain("PrivateName", text);
            Assert.DoesNotContain(new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(database.ConnectionString).InitialCatalog, text);
        }

        static long Cursor(JsonElement entry) => entry.GetProperty("cursor").GetInt64();
        Task<JsonElement> SubscribeAsync(string user, string channel, string destination) => pipeline.PostAsync(pipeline.As(user), "/api/inbox/subscriptions", new { channel, destination });
        Task<JsonElement> ReplayAsync(string user, long after, int limit) => pipeline.As(user).GetFromJsonAsync<JsonElement>($"/api/deployments/{deployment}/log-replay?after={after}&limit={limit}");
    }

    // Just enough SMTP for System.Net.Mail, with one temporary failure per address.
    private sealed class MailServer : IAsyncDisposable
    {
        private readonly TcpListener listener = new(IPAddress.Loopback, 0);
        private readonly ConcurrentDictionary<string, bool> rejected = new();
        private readonly Task accepting;
        public ConcurrentQueue<(string To, string Text)> Accepted { get; } = new();
        public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;
        public void RejectOnce(string address) => rejected[address] = true;

        public MailServer() { listener.Start(); accepting = AcceptAsync(); }

        private async Task AcceptAsync()
        {
            while (true)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(); } catch (SocketException) { return; } catch (ObjectDisposedException) { return; }
                try { await ConverseAsync(client); } catch (IOException) { } finally { client.Dispose(); }
            }
        }

        private async Task ConverseAsync(TcpClient client)
        {
            using var reader = new StreamReader(client.GetStream(), Encoding.ASCII);
            await using var writer = new StreamWriter(client.GetStream(), Encoding.ASCII) { AutoFlush = true, NewLine = "\r\n" };
            await writer.WriteLineAsync("220 test");
            var to = "";
            while (await reader.ReadLineAsync() is { } line)
            {
                if (line.StartsWith("RCPT", StringComparison.OrdinalIgnoreCase))
                {
                    to = line[(line.IndexOf('<') + 1)..line.IndexOf('>')];
                    await writer.WriteLineAsync(rejected.TryRemove(to, out _) ? "451 try again later" : "250 ok");
                }
                else if (line.StartsWith("DATA", StringComparison.OrdinalIgnoreCase))
                {
                    await writer.WriteLineAsync("354 go on");
                    var text = new StringBuilder();
                    while (await reader.ReadLineAsync() is { } part && part != ".") text.AppendLine(part);
                    Accepted.Enqueue((to, Decode(text.ToString())));
                    await writer.WriteLineAsync("250 ok");
                }
                else if (line.StartsWith("QUIT", StringComparison.OrdinalIgnoreCase)) { await writer.WriteLineAsync("221 bye"); return; }
                else await writer.WriteLineAsync("250 ok");
            }
        }

        private static string Decode(string message)
        {
            var split = message.IndexOf(Environment.NewLine + Environment.NewLine, StringComparison.Ordinal);
            var (head, body) = (message[..split], message[split..]);
            if (head.Contains("base64", StringComparison.OrdinalIgnoreCase)) return head + Encoding.UTF8.GetString(Convert.FromBase64String(body.Trim().ReplaceLineEndings("")));
            return head + body.Replace("=" + Environment.NewLine, "").Replace("=3D", "=");
        }

        public async ValueTask DisposeAsync() { listener.Stop(); await accepting; }
    }

    // An HTTPS receiver with its own certificate. Its client trusts only that
    // certificate and otherwise has the settings of the application's client.
    private sealed class WebhookReceiver(WebApplication app, X509Certificate2 certificate) : IHttpClientFactory, IAsyncDisposable
    {
        private readonly ConcurrentQueue<HttpStatusCode> answers = new();
        public ConcurrentQueue<(string Path, string Key, string Body)> Requests { get; } = new();
        public string Address { get; private set; } = "";
        public void Answer(HttpStatusCode status) => answers.Enqueue(status);

        public static async Task<WebhookReceiver> StartAsync()
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var names = new SubjectAlternativeNameBuilder(); names.AddDnsName("localhost"); request.CertificateExtensions.Add(names.Build());
            using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            var certificate = X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null);
            var builder = WebApplication.CreateBuilder(); builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate)));
            var app = builder.Build();
            var receiver = new WebhookReceiver(app, certificate);
            app.Run(async context =>
            {
                using var body = new StreamReader(context.Request.Body);
                receiver.Requests.Enqueue((context.Request.Path, context.Request.Headers["Idempotency-Key"].ToString(), await body.ReadToEndAsync()));
                context.Response.StatusCode = (int)(receiver.answers.TryDequeue(out var status) ? status : HttpStatusCode.OK);
                if (context.Response.StatusCode == 302) context.Response.Headers.Location = "/elsewhere";
            });
            await app.StartAsync();
            receiver.Address = $"https://localhost:{new Uri(app.Urls.Single()).Port}/";
            return receiver;
        }

        public HttpClient CreateClient(string name) => new(new HttpClientHandler
        {
            AllowAutoRedirect = false, UseDefaultCredentials = false,
            ServerCertificateCustomValidationCallback = (_, presented, _, _) => presented?.Thumbprint == certificate.Thumbprint
        }) { Timeout = TimeSpan.FromSeconds(20) };

        public async ValueTask DisposeAsync() { await app.StopAsync(); await app.DisposeAsync(); certificate.Dispose(); }
    }
}
