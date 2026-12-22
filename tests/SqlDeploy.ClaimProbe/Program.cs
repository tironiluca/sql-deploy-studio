using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;

// One competing process on a shared metadata store. Everything it touches is
// inside the caller's temporary directory.
var mode = args[0];
var root = args[1];
var lease = TimeSpan.FromMilliseconds(int.Parse(args[2]));
var factory = new ProbeFactory(Path.Combine(root, "app.db"));
var claims = new WorkClaims(factory, shared: true, lease, NullLogger.Instance);

switch (mode)
{
    // slots <root> <lease> <capacity> <iterations>: a marker file exists only while
    // a slot is held, so more markers than slots proves the limit was exceeded.
    case "slots":
    {
        var capacity = int.Parse(args[3]);
        for (var i = 0; i < int.Parse(args[4]); i++)
        {
            await using var claim = await claims.AcquireAsync("server/shared", capacity, CancellationToken.None);
            var marker = Path.Combine(root, "active", $"{Environment.ProcessId}-{i}");
            await File.WriteAllTextAsync(marker, "");
            var active = Directory.GetFiles(Path.Combine(root, "active")).Length;
            await Task.Delay(Random.Shared.Next(1, 15));
            File.Delete(marker);
            Console.WriteLine(active);
            if (active > capacity) return 3;
        }
        return 0;
    }
    // hold <root> <lease> <resource>: keeps renewing until the test kills it.
    case "hold":
    {
        await using var claim = await claims.AcquireAsync(args[3], 1, CancellationToken.None);
        Console.WriteLine("held");
        await Task.Delay(Timeout.Infinite);
        return 0;
    }
    // poll <root> <lease> <timeout seconds> <capture delay ms>: runs the real polling
    // worker cycle until every task has a finished run. The synthetic capture
    // records each database read.
    case "poll":
    {
        var delay = int.Parse(args[4]);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["SchemaPolling:CheckoutDirectory"] = Path.Combine(root, "checkouts"),
            ["SchemaPolling:MaxConcurrentCaptures"] = "4"
        }).Build();
        using var worker = new SchemaPollingWorker(factory, new CryptoService(new ConfigurationBuilder().Build()), configuration,
            NullLogger<SchemaPollingWorker>.Instance, async (task, ct) =>
            {
                await File.WriteAllTextAsync(Path.Combine(root, "captures", $"{task.Id:N}-{Guid.NewGuid():N}"), Environment.ProcessId.ToString(), ct);
                Console.WriteLine("captured");
                await Task.Delay(delay, ct);
                const string script = "CREATE TABLE [dbo].[Invoice] ([Id] int);\n";
                return [new SchemaSnapshotObject("Table|dbo|Invoice", "dbo", "Invoice", "Table", script, script)];
            }, claims: claims);
        await worker.RecoverAsync(CancellationToken.None);
        var until = DateTime.UtcNow.AddSeconds(int.Parse(args[3]));
        while (DateTime.UtcNow < until)
        {
            await worker.RecoverAbandonedAsync(CancellationToken.None);
            await worker.ProcessRetriesAsync(CancellationToken.None);
            await worker.ProcessDueTasksAsync(CancellationToken.None);
            await using (var db = factory.CreateDbContext())
                if (await db.SchemaPollingTasks.AllAsync(t => db.SchemaPollingRuns.Any(r => r.TaskId == t.Id && (r.Status == "Published" || r.Status == "Failed")))) return 0;
            await Task.Delay(100);
        }
        return 4;
    }
    default: return 2;
}

internal sealed class ProbeFactory(string path) : IDbContextFactory<AppDbContext>
{
    private readonly DbContextOptions<AppDbContext> options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite($"Data Source={path};Pooling=False").Options;
    public AppDbContext CreateDbContext() => new(options);
}
