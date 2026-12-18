using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class NotificationTests
{
    private static readonly NotificationEvent Sample = new(NotificationKinds.ApprovalRequested, "Approval needed: Apply on 3 connection(s)",
        "A deployment is waiting.", "warning", "https://deploy.test/#approvals",
        [new("Requested by", "CORP\\alice"), new("Connections", "3")]);

    [Fact]
    public void TeamsPayloadIsAnAdaptiveCardWithFactsAndALink()
    {
        using var json = JsonDocument.Parse(NotificationPayloads.Teams(Sample));
        var root = json.RootElement;
        Assert.Equal("message", root.GetProperty("type").GetString());
        var attachment = root.GetProperty("attachments")[0];
        Assert.Equal("application/vnd.microsoft.card.adaptive", attachment.GetProperty("contentType").GetString());
        var card = attachment.GetProperty("content");
        Assert.Equal("AdaptiveCard", card.GetProperty("type").GetString());
        var body = card.GetProperty("body");
        Assert.Contains("Approval needed", body[0].GetProperty("text").GetString());
        Assert.Equal("FactSet", body[2].GetProperty("type").GetString());
        Assert.Equal("Requested by", body[2].GetProperty("facts")[0].GetProperty("title").GetString());
        Assert.Equal("https://deploy.test/#approvals", card.GetProperty("actions")[0].GetProperty("url").GetString());
    }

    [Fact]
    public void SlackPayloadEscapesMarkupAndLinksBack()
    {
        var text = JsonDocument.Parse(NotificationPayloads.Slack(Sample with { Title = "A <b> & C" })).RootElement.GetProperty("text").GetString()!;
        Assert.Contains("A &lt;b&gt; &amp; C", text);
        Assert.Contains("<https://deploy.test/#approvals|Open SQL Deploy>", text);
        Assert.Contains("• Connections: 3", text);
    }

    [Fact]
    public void GenericPayloadCarriesKindSeverityAndFacts()
    {
        var root = JsonDocument.Parse(NotificationPayloads.Generic(Sample)).RootElement;
        Assert.Equal("ApprovalRequested", root.GetProperty("kind").GetString());
        Assert.Equal("warning", root.GetProperty("severity").GetString());
        Assert.Equal("3", root.GetProperty("facts").GetProperty("Connections").GetString());
    }

    [Fact]
    public void EmailHasASubjectPrefixAndAllFacts()
    {
        Assert.StartsWith("[SQL Deploy] Approval needed", NotificationPayloads.EmailSubject(Sample));
        var body = NotificationPayloads.EmailBody(Sample);
        Assert.Contains("Requested by: CORP\\alice", body);
        Assert.Contains("Open SQL Deploy: https://deploy.test/#approvals", body);
    }

    [Theory]
    [InlineData(null, "Teams")]
    [InlineData("", "Teams")]
    [InlineData("slack", "Slack")]
    [InlineData(" JSON ", "Json")]
    [InlineData("whatever", "Teams")]
    public void WebhookFormatIsNormalised(string? configured, string expected) => Assert.Equal(expected, NotificationService.NormalizeFormat(configured));

    [Fact]
    public void RecipientListsSplitOnSemicolonsAndCommas()
        => Assert.Equal(["a@x.test", "b@x.test", "c@x.test"], NotificationService.SplitAddresses("a@x.test; b@x.test,c@x.test ;"));

    [Fact]
    public async Task ConfiguredWebhookReceivesTheMessage()
    {
        var handler = new CapturingHandler();
        var service = Service(handler, new() { ["Notifications:WebhookUrl"] = "https://hooks.test/secret-token", ["Notifications:WebhookFormat"] = "Json", ["Notifications:BaseUrl"] = "https://deploy.test/" });
        service.Notify(Sample);
        var request = await handler.NextAsync();
        Assert.Equal("https://hooks.test/secret-token", request.Url);
        Assert.Contains("\"kind\":\"ApprovalRequested\"", request.Body);
    }

    [Fact]
    public async Task EventFilterLimitsWhichKindsAreSent()
    {
        var handler = new CapturingHandler();
        var service = Service(handler, new() { ["Notifications:WebhookUrl"] = "https://hooks.test/x", ["Notifications:WebhookFormat"] = "Json", ["Notifications:Events:0"] = "DeploymentFinished" });
        service.Notify(Sample); // ApprovalRequested: filtered out
        service.Notify(Sample with { Kind = NotificationKinds.DeploymentFinished });
        var request = await handler.NextAsync();
        Assert.Contains("DeploymentFinished", request.Body);
        await Task.Delay(100);
        Assert.Equal(1, handler.Count);
    }

    [Fact]
    public async Task NothingIsSentWhenNoChannelIsConfigured()
    {
        var handler = new CapturingHandler();
        var service = Service(handler, []);
        service.Notify(Sample);
        await Task.Delay(100);
        Assert.Equal(0, handler.Count);
        Assert.False(service.Status.Webhook);
        Assert.False(service.Status.Email);
        var test = await service.SendTestAsync("tester");
        Assert.False(test.Sent);
        Assert.Contains("No notification channel", Assert.Single(test.Errors));
    }

    [Fact]
    public async Task StatusReportsChannelsWithoutExposingTheWebhookUrl()
    {
        var service = Service(new CapturingHandler(), new() { ["Notifications:WebhookUrl"] = "https://hooks.test/secret-token", ["Notifications:WebhookFormat"] = "slack" });
        Assert.True(service.Status.Webhook);
        Assert.Equal("Slack", service.Status.WebhookFormat);
        Assert.DoesNotContain("secret-token", JsonSerializer.Serialize(service.Status));
        await Task.CompletedTask;
    }

    [Fact]
    public async Task ARejectedWebhookIsReportedByTheTestButNeverThrowsFromNotify()
    {
        var handler = new CapturingHandler { Status = HttpStatusCode.InternalServerError };
        var service = Service(handler, new() { ["Notifications:WebhookUrl"] = "https://hooks.test/secret-token" });
        var test = await service.SendTestAsync("tester");
        Assert.False(test.Sent);
        var error = Assert.Single(test.Errors);
        Assert.StartsWith("webhook: HTTP 500", error);
        Assert.DoesNotContain("secret-token", error);
        service.Notify(Sample); // must not throw
    }

    [Fact]
    public void LinkToNeedsABaseUrl()
    {
        Assert.Null(Service(new CapturingHandler(), []).LinkTo("approvals"));
        var service = Service(new CapturingHandler(), new() { ["Notifications:BaseUrl"] = "https://deploy.test/app/" });
        Assert.Equal("https://deploy.test/app/#approvals", service.LinkTo("approvals"));
        Assert.Equal("https://deploy.test/app/", service.LinkTo());
    }

    private static NotificationService Service(CapturingHandler handler, Dictionary<string, string?> settings)
        => new(new ConfigurationBuilder().AddInMemoryCollection(settings).Build(), new Factory(handler));

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed record Captured(string Url, string Body);

    private sealed class CapturingHandler : HttpMessageHandler
    {
        private readonly System.Threading.Channels.Channel<Captured> _requests = System.Threading.Channels.Channel.CreateUnbounded<Captured>();
        private int _count;
        public int Count => Volatile.Read(ref _count);
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        public async Task<Captured> NextAsync() => await _requests.Reader.ReadAsync(new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _count);
            await _requests.Writer.WriteAsync(new Captured(request.RequestUri!.ToString(), request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken)), cancellationToken);
            return new HttpResponseMessage(Status);
        }
    }
}
