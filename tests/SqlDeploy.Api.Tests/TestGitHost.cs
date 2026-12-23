using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;
using Xunit;

namespace SqlDeploy.Api.Tests;

// A disposable Git host: a bare repository behind HTTPS that needs a token, and the
// pull request endpoints of GitHub and Azure DevOps. A local proxy sends every host
// name here, so the application uses its real repository and API addresses. Nothing
// leaves the machine. It changes process-level Git settings, so tests using it belong
// to the SchemaPollingEnvironment collection.
internal sealed class TestGitHost : IHttpClientFactory, IAsyncDisposable
{
    public const string GitHub = "https://github.com/example/database.git";
    public const string AzureDevOps = "https://dev.azure.com/example/database/_git/database";
    public const string Main = "main";

    public sealed record Access(bool Write = true, bool PullRequests = true);
    public sealed record PullRequest(int Number, string Host, string Head, string Base, string Title, bool Draft);
    public sealed record Received(string Host, string Method, string Path, string? Token);

    private readonly TempFolder folder = new();
    private readonly Dictionary<string, string?> environment = new(StringComparer.Ordinal);
    private readonly TcpListener proxy = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource stopping = new();
    private readonly WebApplication app;
    private readonly X509Certificate2 certificate;
    private readonly string work;

    public ConcurrentDictionary<string, Access> Tokens { get; } = new(StringComparer.Ordinal);
    public ConcurrentQueue<Received> Requests { get; } = new();
    public List<PullRequest> PullRequests { get; } = [];
    public string Repository { get; }
    // Runs before a request is handled. Returns true when it has answered.
    public Func<HttpContext, Task<bool>>? Before { get; set; }
    // Runs after the server has acted and before it answers. Returns true to drop the answer.
    public Func<HttpContext, bool>? LoseAnswer { get; set; }

    private TestGitHost()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=SQL Deploy test Git host", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        foreach (var name in new[] { "github.com", "api.github.com", "dev.azure.com", "elsewhere.example" }) names.AddDnsName(name);
        request.CertificateExtensions.Add(names.Build());
        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        certificate = X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null);
        Repository = Path.Combine(folder.Path, "server", "database.git");
        work = Path.Combine(folder.Path, "work");
        var builder = WebApplication.CreateBuilder(); builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(o => { o.AllowSynchronousIO = true; o.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate)); });
        app = builder.Build();
        app.Run(HandleAsync);
    }

    public static async Task<TestGitHost> StartAsync()
    {
        var host = new TestGitHost();
        await host.app.StartAsync();
        host.proxy.Start();
        _ = host.AcceptAsync(new Uri(host.app.Urls.Single()).Port);
        var trusted = Path.Combine(host.folder.Path, "host.pem");
        await File.WriteAllTextAsync(trusted, host.certificate.ExportCertificatePem());
        var settings = Path.Combine(host.folder.Path, "gitconfig");
        await File.WriteAllTextAsync(settings, "");
        var address = $"http://127.0.0.1:{((IPEndPoint)host.proxy.LocalEndpoint).Port}";
        foreach (var (name, value) in new (string, string?)[] { ("https_proxy", address), ("HTTPS_PROXY", address), ("no_proxy", ""), ("NO_PROXY", ""),
            ("GIT_SSL_CAINFO", trusted), ("CURL_SSL_BACKEND", "openssl"), ("GIT_CONFIG_GLOBAL", settings), ("GIT_CONFIG_NOSYSTEM", "1"), ("GIT_CONFIG_COUNT", "0"), ("GIT_CONFIG_PARAMETERS", null) })
        {
            host.environment.TryAdd(name, Environment.GetEnvironmentVariable(name));
            Environment.SetEnvironmentVariable(name, value);
        }
        Directory.CreateDirectory(host.work);
        await host.GitAsync(host.folder.Path, "init", "--quiet", "--bare", "--initial-branch=" + Main, host.Repository);
        // As on GitHub and Azure DevOps, a commit can be fetched by its hash.
        await host.GitAsync(host.Repository, "config", "uploadpack.allowAnySHA1InWant", "true");
        await host.GitAsync(host.work, "init", "--quiet", "--initial-branch=" + Main);
        await host.CommitAsync("Initial commit", ("README.md", "Database\n"));
        return host;
    }

    // Commits to a branch as a colleague would, and returns the commit.
    public Task<string> CommitAsync(string message, params (string Path, string Content)[] files) => CommitAsync(Main, message, files);
    public async Task<string> CommitAsync(string branch, string message, params (string Path, string Content)[] files)
    {
        foreach (var (path, content) in files)
        {
            var full = Path.Combine(work, path); Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            await File.WriteAllTextAsync(full, content, new UTF8Encoding(false));
        }
        await GitAsync(work, "add", "--all");
        await GitAsync(work, "-c", "user.name=Colleague", "-c", "user.email=colleague@example.invalid", "commit", "--quiet", "--allow-empty", "-m", message);
        await GitAsync(work, "push", "--quiet", "--force", Repository, "HEAD:refs/heads/" + branch);
        return (await GitAsync(work, "rev-parse", "HEAD")).Trim();
    }

    public Task<string> ServerAsync(params string[] arguments) => GitAsync(Repository, arguments);
    public async Task<string?> TipAsync(string branch)
    {
        var line = await ServerAsync("for-each-ref", "--format=%(objectname)", "refs/heads/" + branch);
        return line.Trim() is { Length: > 0 } hash ? hash : null;
    }

    private async Task<string> GitAsync(string directory, params string[] arguments)
    {
        using var process = Process.Start(Start(directory, arguments))!;
        process.StandardInput.Close();
        var error = process.StandardError.ReadToEndAsync();
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', arguments)} failed: {await error}");
        return output;
    }

    private static ProcessStartInfo Start(string directory, params string[] arguments)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = directory, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        return start;
    }

    // The application's client for the pull request API, trusting only this host.
    public HttpClient CreateClient(string name) => new(new HttpClientHandler
    {
        AllowAutoRedirect = false, Proxy = new WebProxy($"http://127.0.0.1:{((IPEndPoint)proxy.LocalEndpoint).Port}"),
        ServerCertificateCustomValidationCallback = (_, presented, _, _) => presented?.Thumbprint == certificate.Thumbprint
    }) { Timeout = TimeSpan.FromSeconds(60) };

    private async Task HandleAsync(HttpContext context)
    {
        // Buffer the request, so an answer can be withheld after the server has acted.
        context.Request.EnableBuffering();
        await context.Request.Body.CopyToAsync(Stream.Null); context.Request.Body.Position = 0;
        var token = Token(context.Request.Headers.Authorization.ToString());
        Requests.Enqueue(new(context.Request.Host.Host, context.Request.Method, context.Request.Path + context.Request.QueryString.ToString(), token));
        if (Before is not null && await Before(context)) return;
        token = Token(context.Request.Headers.Authorization.ToString());
        if (token is null || !Tokens.TryGetValue(token, out var access))
        {
            context.Response.StatusCode = 401; context.Response.Headers.WWWAuthenticate = "Basic realm=\"Git\"";
            // A host that repeats what it received must not put the token in an error message.
            await context.Response.WriteAsync("Invalid credentials: " + context.Request.Headers.Authorization); return;
        }
        var path = context.Request.Path.Value!;
        var git = new[] { "/info/refs", "/git-upload-pack", "/git-receive-pack" }.FirstOrDefault(suffix => path.EndsWith(suffix, StringComparison.Ordinal));
        if (git is null) await PullRequestAsync(context, access);
        else if (!access.Write && (git == "/git-receive-pack" || context.Request.Query["service"] == "git-receive-pack")) context.Response.StatusCode = 403;
        else await BackendAsync(context, git);
    }

    internal static string? Token(string header)
    {
        if (header.StartsWith("Bearer ", StringComparison.Ordinal)) return header[7..];
        if (!header.StartsWith("Basic ", StringComparison.Ordinal)) return null;
        var pair = Encoding.UTF8.GetString(Convert.FromBase64String(header[6..]));
        return pair[(pair.IndexOf(':') + 1)..];
    }

    private async Task BackendAsync(HttpContext context, string service)
    {
        var start = Start(Repository, "http-backend");
        foreach (var (name, value) in new[] { ("GIT_PROJECT_ROOT", Path.GetDirectoryName(Repository)!), ("GIT_HTTP_EXPORT_ALL", "1"), ("REMOTE_USER", "app"),
            ("PATH_INFO", "/database.git" + service), ("REQUEST_METHOD", context.Request.Method), ("QUERY_STRING", context.Request.QueryString.ToString().TrimStart('?')),
            ("CONTENT_TYPE", context.Request.ContentType ?? ""), ("CONTENT_LENGTH", context.Request.Body.Length.ToString()),
            ("HTTP_CONTENT_ENCODING", context.Request.Headers.ContentEncoding.ToString()), ("GIT_PROTOCOL", context.Request.Headers["Git-Protocol"].ToString()) })
            start.Environment[name] = value;
        using var process = Process.Start(start)!;
        var errors = process.StandardError.ReadToEndAsync();
        using var output = new MemoryStream();
        var reading = process.StandardOutput.BaseStream.CopyToAsync(output);
        try { await context.Request.Body.CopyToAsync(process.StandardInput.BaseStream); process.StandardInput.Close(); } catch (IOException) { }
        await reading; await errors; await process.WaitForExitAsync();
        var bytes = output.ToArray();
        var end = bytes.AsSpan().IndexOf("\r\n\r\n"u8);
        foreach (var line in Encoding.ASCII.GetString(bytes, 0, end).Split("\r\n"))
        {
            var split = line.IndexOf(':'); var (name, value) = (line[..split], line[(split + 1)..].Trim());
            if (name == "Status") context.Response.StatusCode = int.Parse(value.Split(' ')[0]); else context.Response.Headers[name] = value;
        }
        await AnswerAsync(context, bytes.AsMemory(end + 4));
    }

    private async Task PullRequestAsync(HttpContext context, Access access)
    {
        var azure = context.Request.Host.Host == "dev.azure.com";
        var expected = azure ? "/example/database/_apis/git/repositories/database/pullrequests" : "/repos/example/database/pulls";
        if (context.Request.Path != expected || context.Request.Method is not ("GET" or "POST")) { context.Response.StatusCode = 404; return; }
        if (!access.PullRequests) { context.Response.StatusCode = 403; return; }
        static string Branch(string? name) => name?.Replace("refs/heads/", "", StringComparison.Ordinal) ?? "";
        object View(PullRequest pull) => azure ? new { pullRequestId = pull.Number, isDraft = pull.Draft } : new { number = pull.Number, draft = pull.Draft, html_url = $"https://github.com/example/database/pull/{pull.Number}" };
        object answer;
        if (context.Request.Method == "GET")
        {
            var (head, target) = azure ? (Branch(context.Request.Query["searchCriteria.sourceRefName"]), Branch(context.Request.Query["searchCriteria.targetRefName"]))
                : (context.Request.Query["head"].ToString().Replace("example:", "", StringComparison.Ordinal), context.Request.Query["base"].ToString());
            var found = PullRequests.Where(pull => pull.Host == context.Request.Host.Host && pull.Head == head && pull.Base == target).Select(View).ToArray();
            answer = azure ? new { value = found, count = found.Length } : found;
        }
        else
        {
            var body = await JsonSerializer.DeserializeAsync<JsonElement>(context.Request.Body);
            string Text(string name) => body.GetProperty(name).GetString()!;
            var (head, target) = azure ? (Branch(Text("sourceRefName")), Branch(Text("targetRefName"))) : (Text("head"), Text("base"));
            if (await TipAsync(head) is null || await TipAsync(target) is null) { context.Response.StatusCode = 422; return; }
            lock (PullRequests)
            {
                // Both providers refuse a second pull request for the same branches.
                if (PullRequests.Any(existing => existing.Host == context.Request.Host.Host && existing.Head == head && existing.Base == target)) { context.Response.StatusCode = azure ? 409 : 422; return; }
                var pull = new PullRequest(PullRequests.Count + 1, context.Request.Host.Host, head, target, Text("title"), body.GetProperty(azure ? "isDraft" : "draft").GetBoolean());
                PullRequests.Add(pull); answer = View(pull); context.Response.StatusCode = 201;
            }
        }
        context.Response.ContentType = "application/json";
        await AnswerAsync(context, JsonSerializer.SerializeToUtf8Bytes(answer));
    }

    private async Task AnswerAsync(HttpContext context, ReadOnlyMemory<byte> body)
    {
        if (LoseAnswer?.Invoke(context) == true) { context.Abort(); return; }
        await context.Response.Body.WriteAsync(body);
    }

    private async Task AcceptAsync(int port)
    {
        try { while (true) _ = TunnelAsync(await proxy.AcceptTcpClientAsync(stopping.Token), port); }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }

    private async Task TunnelAsync(TcpClient client, int port)
    {
        using (client)
        using (var server = new TcpClient())
            try
            {
                var from = client.GetStream(); var header = new StringBuilder(); var one = new byte[1];
                while (!header.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal) && await from.ReadAsync(one, stopping.Token) == 1) header.Append((char)one[0]);
                if (!header.ToString().StartsWith("CONNECT ", StringComparison.Ordinal)) return;
                await server.ConnectAsync(IPAddress.Loopback, port, stopping.Token);
                await from.WriteAsync("HTTP/1.1 200 Connection established\r\n\r\n"u8.ToArray(), stopping.Token);
                var to = server.GetStream();
                await Task.WhenAny(from.CopyToAsync(to, stopping.Token), to.CopyToAsync(from, stopping.Token));
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException) { }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var (name, value) in environment) Environment.SetEnvironmentVariable(name, value);
        await stopping.CancelAsync(); proxy.Stop();
        await app.StopAsync(); await app.DisposeAsync(); certificate.Dispose();
        foreach (var file in Directory.EnumerateFiles(folder.Path, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
        folder.Dispose();
    }
}
