using System.Security.Cryptography;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;

namespace SqlDeploy.Api.Tests;

// Collects notifications instead of sending them.
internal sealed class RecordingNotifier : INotificationService
{
    private readonly List<NotificationEvent> _events = [];
    public IReadOnlyList<NotificationEvent> Events { get { lock (_events) return _events.ToArray(); } }
    public NotificationChannelStatus Status => new(false, null, false, NotificationKinds.All, null);
    public string? LinkTo(string? fragment = null) => "https://deploy.test/" + (fragment is null ? "" : "#" + fragment);
    public void Notify(NotificationEvent notification) { lock (_events) _events.Add(notification); }
    public Task<NotificationTestResult> SendTestAsync(string requestedBy, CancellationToken ct = default) => Task.FromResult(new NotificationTestResult(true, [], []));
}

internal sealed class TestWebEnvironment(string path) : IWebHostEnvironment
{
    public string ApplicationName { get; set; } = "Tests";
    public string EnvironmentName { get; set; } = "Testing";
    public string ContentRootPath { get; set; } = path;
    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    public string WebRootPath { get; set; } = path;
    public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
}

// An in-memory SQLite app database (schema created from the model) shared by
// every context the factory hands out, like the app's single SQLite file.
internal sealed class TestAppDb : IDbContextFactory<AppDbContext>, IDisposable
{
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly DbContextOptions<AppDbContext> _options;
    private readonly IWindowsGroupDirectory? _directory;

    public TestAppDb(IWindowsGroupDirectory? directory=null)
    {
        _directory=directory;
        _connection.Open();
        _options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options;
        using var db = CreateDbContext();
        db.Database.EnsureCreated();
    }

    public AppDbContext CreateDbContext() => new(_options,_directory);
    public void Dispose() => _connection.Dispose();

    public static CryptoService NewCrypto()
    {
        var keyName = "SQLDEPLOY_TEST_KEY_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(keyName, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
        try { return new CryptoService(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Crypto:KeyEnvVar"] = keyName }).Build()); }
        finally { Environment.SetEnvironmentVariable(keyName, null); }
    }
}

// A throwaway folder under the temp directory, removed on dispose.
internal sealed class TempFolder : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "sql-deploy-tests-" + Guid.NewGuid().ToString("N"));
    public TempFolder() => Directory.CreateDirectory(Path);
    public string Migrations => System.IO.Path.Combine(Path, "Migrations");
    public string Write(string fileName, string content)
    {
        Directory.CreateDirectory(Migrations);
        var full = System.IO.Path.Combine(Migrations, fileName);
        File.WriteAllText(full, content);
        return full;
    }
    public void Dispose() { try { Directory.Delete(Path, recursive: true); } catch (IOException) { } }
}
