using System.Diagnostics;
using System.Net;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using SqlDeploy.Api.Authorization;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

internal static class StandaloneHost
{
#if SQLDEPLOY_STANDALONE
    public static bool Enabled => true;
#else
    public static bool Enabled => false;
#endif

    public static string DataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SqlDeployStudio");

    public static WebApplicationBuilder CreateBuilder(string[] args)
    {
        var webRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        if (!File.Exists(Path.Combine(webRoot, "index.html")))
            throw new InvalidOperationException("The standalone web files are missing. Extract the entire package before starting SQL Deploy Studio.");

        // Relative SQLite, log, and checkout paths resolve in the user's data directory.
        Environment.CurrentDirectory = DataDirectory;
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = args,
            ContentRootPath = DataDirectory,
            WebRootPath = webRoot
        });
        builder.Configuration.AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), optional: false);
        builder.Configuration.AddEnvironmentVariables();
        builder.Configuration.AddCommandLine(args);
        var port = builder.Configuration.GetValue("Standalone:Port", 5175);
        if (port is < 0 or > 65535)
            throw new InvalidOperationException("Standalone:Port must be between 0 and 65535.");
        builder.WebHost.UseKestrel(options =>
        {
            options.Configure(new ConfigurationBuilder().Build(), reloadOnChange: false);
            options.Listen(IPAddress.Loopback, port);
        });
        builder.WebHost.PreferHostingUrls(false);
        return builder;
    }

    public static FileStream LockDataDirectory()
    {
        Directory.CreateDirectory(DataDirectory);
        try { return File.Open(Path.Combine(DataDirectory, "studio.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException ex)
        {
            throw new InvalidOperationException("Could not lock the standalone data directory. Check whether SQL Deploy Studio is already running.", ex);
        }
    }

    [SupportedOSPlatform("windows")]
    public static CryptoService OpenKey(string databasePath)
    {
        var path = Path.Combine(DataDirectory, "credentials.key");
        if (File.Exists(path))
            return new CryptoService(ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser));
        if (File.Exists(databasePath))
            throw new InvalidOperationException("The standalone credentials key is missing. Restore the matching credentials.key before opening this database.");

        var key = RandomNumberGenerator.GetBytes(32);
        var temporaryPath = Path.Combine(DataDirectory, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllBytes(temporaryPath, ProtectedData.Protect(key, null, DataProtectionScope.CurrentUser));
            File.Move(temporaryPath, path);
        }
        finally { File.Delete(temporaryPath); }
        return new CryptoService(key);
    }

    private static string Origin(int port) => $"http://127.0.0.1:{port}";

    public static async Task RequireLocalRequest(HttpContext context, RequestDelegate next)
    {
        var port = context.Connection.LocalPort;
        var origin = context.Request.Headers.Origin.ToString();
        if (!IPAddress.Loopback.Equals(context.Connection.RemoteIpAddress)
            || context.Request.Host != new HostString("127.0.0.1", port)
            || (origin.Length > 0 && !string.Equals(origin, Origin(port), StringComparison.Ordinal))
            || context.Request.Headers["Sec-Fetch-Site"].ToString() is "cross-site" or "same-site")
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        context.Response.Headers.XFrameOptions = "DENY";
        await next(context);
    }

    public static void OpenBrowser(WebApplication app)
    {
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        var session = app.Services.GetRequiredService<StandaloneSession>();
        var url = $"{address}/#local-session={session.Token}";
        Console.WriteLine($"Open this private session link in your browser: {url}");
        Console.WriteLine("Keep this window open while using SQL Deploy Studio. Press Ctrl+C to stop.");
        if (!app.Configuration.GetValue("Standalone:OpenBrowser", true)) return;
        try { using var browser = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception)
        {
            Console.WriteLine("Could not open the default browser. Use the private session link above.");
        }
    }
}

internal sealed class StandaloneGroupDirectory : IWindowsGroupDirectory
{
    public Task<IReadOnlySet<string>> GroupsAsync(AppUser user, CancellationToken ct = default)
        => Task.FromResult<IReadOnlySet<string>>(new HashSet<string>());

    public Task<string> ResolveGroupSidAsync(string group, CancellationToken ct = default)
        => Task.FromException<string>(new InvalidOperationException("Windows group grants are available in shared hosting mode."));
}
