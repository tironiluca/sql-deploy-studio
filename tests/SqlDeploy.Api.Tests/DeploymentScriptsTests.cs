using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.FileProviders;
using SqlDeploy.Api.Controllers;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class DeploymentScriptsTests
{
    [Fact]
    public async Task UpgradePreservesHistoryAndScriptsSurviveFileAndTargetDeletion()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options);
        await db.GetService<IMigrator>().MigrateAsync("20260928105854_FlagUnauthenticatedSchemaPollingTasks");
        // Inserted with SQL, not through the entity: the current Deployment model has
        // columns that a database at this older migration does not have yet.
        var old = new Deployment { Status = DeploymentStatuses.Succeeded };
        await db.Database.ExecuteSqlRawAsync(
            "INSERT INTO Deployments (Id, CreatedAt, RequestedBy, Mode, Versions, TargetIds, Status) VALUES ({0}, {1}, 'system', 0, '[]', '[]', {2})",
            old.Id, old.CreatedAt, old.Status);
        await DatabaseInitializer.EnsureMigratedAsync(db);
        var upgraded = (await db.Deployments.FindAsync(old.Id))!;
        Assert.Equal(DeploymentStatuses.Succeeded, upgraded.Status);
        Assert.Null(upgraded.ScheduledForUtc);

        var folder = Path.Combine(Path.GetTempPath(), "sql-deploy-history-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(folder, "Migrations"));
        try {
            var controller = new DeploymentsController(db, null!, new MigrationParser(), new TestEnvironment(folder));
            Assert.Empty(Scripts(await controller.Scripts(old.Id)));
            Assert.IsType<NotFoundResult>(await controller.Scripts(Guid.NewGuid()));

            var target = new Target { Name = "Original connection" };
            var deployment = new Deployment { TargetIds = [target.Id] };
            db.Targets.Add(target);
            db.Deployments.Add(deployment);
            var file = Path.Combine(folder, "Migrations", "0001_test.sql");
            await File.WriteAllTextAsync(file, "SELECT 'original';");
            var migration = Assert.Single(new MigrationParser().Load(Path.GetDirectoryName(file)!));
            var captured = DateTime.UtcNow;
            db.DeploymentScripts.Add(new DeploymentScript {
                DeploymentId = deployment.Id, TargetId = target.Id, TargetName = target.Name,
                Version = migration.Version, FileName = migration.FileName, Direction = "Up",
                Sql = migration.UpSql, CapturedAt = captured
            });
            db.DeploymentScripts.Add(new DeploymentScript {
                DeploymentId = deployment.Id, TargetId = target.Id, TargetName = target.Name,
                Version = "0001", FileName = migration.FileName, Direction = "Down",
                Sql = "SELECT 'rollback';", CapturedAt = captured.AddSeconds(1)
            });
            await db.SaveChangesAsync();
            await File.WriteAllTextAsync(file, "SELECT 'changed';");
            target.Name = "Renamed connection";
            await db.SaveChangesAsync();
            File.Delete(file);
            db.Targets.Remove(target);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            var scripts = Scripts(await controller.Scripts(deployment.Id));
            Assert.Equal(2, scripts.Length);
            Assert.Equal("SELECT 'original';", scripts[0].Sql);
            Assert.Equal("Original connection", scripts[0].TargetName);
            Assert.Equal("Up", scripts[0].Direction);
            Assert.Equal("Down", scripts[1].Direction);
            Assert.Equal("SELECT 'rollback';", scripts[1].Sql);
            Assert.Empty(Scripts(await controller.Scripts(old.Id)));
        } finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public async Task UnavailableConnectionDoesNotRecordAScriptAsExecuted()
    {
        var migrations = new[] {
            new Services.Migration("0001", "SELECT 1;", "SELECT -1;", [], "0001_test.sql"),
            new Services.Migration("0002", "SELECT 2;", "SELECT -2;", [], "0002_test.sql")
        };
        var captured = new List<(string Version, string Direction, string Sql)>();
        var runner = new MigrationRunner(new SqlExecutor());
        await Assert.ThrowsAsync<ArgumentException>(() => runner.RollbackAppliedAsync(
            "invalid connection string", migrations, ["0001", "0002"], captureScript: (migration, direction) => {
                captured.Add((migration.Version, direction, migration.DownSql));
                return Task.CompletedTask;
            }));
        Assert.Empty(captured);
    }

    private static DeploymentScriptView[] Scripts(IActionResult result) =>
        Assert.IsType<DeploymentScriptView[]>(Assert.IsType<OkObjectResult>(result).Value);

    private sealed class TestEnvironment(string path) : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "Tests";
        public string EnvironmentName { get; set; } = "Testing";
        public string ContentRootPath { get; set; } = path;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = path;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }
}
