using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Controllers;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class ReleaseBundleTests
{
    [Fact]
    public async Task FrozenSqlSurvivesDraftDeletionAndCreatesNewRevisionsWithoutChangingHistory()
    {
        using var factory = new TestAppDb(); using var folder = new TempFolder();
        await using var db = factory.CreateDbContext(); db.UseWorkspace("project:one", Guid.NewGuid());
        var path = db.MigrationPath(folder.Path); Directory.CreateDirectory(path);
        var file = Path.Combine(path, "0001_test.sql"); File.WriteAllText(file, "-- +migrate Up\nSELECT 1;\n-- +migrate Down\nSELECT -1;");
        var release = await ReleaseService.FreezeAsync(db, new(), path, new("First", SourceRevision: "pinned-commit")); await db.SaveChangesAsync();
        File.WriteAllText(file, "SELECT 2;");
        var revision = await ReleaseService.FreezeAsync(db, new(), path, new("Second", ParentReleaseId: release.Id)); await db.SaveChangesAsync();
        File.Delete(file);
        var frozen = ReleaseService.Read(release);
        Assert.Equal("SELECT 1;", Assert.Single(frozen.Migrations).Migration.UpSql);
        Assert.Equal("SELECT -1;", Assert.Single(frozen.Migrations).Migration.DownSql);
        Assert.Equal("pinned-commit", frozen.SourceRevision); Assert.NotEqual(release.Sha256, revision.Sha256);
        Assert.Equal(release.Id, revision.ParentReleaseId);
        var deployment = new Deployment { ReleaseId = release.Id, ReleaseSha256 = release.Sha256 };
        Assert.Equal("SELECT 1;", Assert.Single(await ReleaseService.MigrationsAsync(db, deployment)).UpSql);
        db.Entry(release).Property(r => r.Name).CurrentValue = "Changed";
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync()); db.ChangeTracker.Clear();
        await using var other = factory.CreateDbContext(); other.UseWorkspace("project:two", Guid.NewGuid());
        await Assert.ThrowsAsync<InvalidOperationException>(() => ReleaseService.GetAsync(other, release.Id));
        await db.ReleaseBundles.Where(r => r.Id == release.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.ContentJson, "{}"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => ReleaseService.MigrationsAsync(db, deployment));
    }

    [Fact]
    public async Task PreviewAndEveryPipelineStageUseOneArtifactAfterDraftEdits()
    {
        using var factory = new TestAppDb(); using var folder = new TempFolder();
        await using var db = factory.CreateDbContext(); var user = Guid.NewGuid(); db.UseWorkspace("project:one", user);
        var target = new Target { Name = "Test" }; var profile = new ConnectionProfile { TargetId = target.Id, OwnerUserId = user, AllowBackgroundUse = true };
        db.AddRange(target, profile); await db.SaveChangesAsync();
        var path = db.MigrationPath(folder.Path); Directory.CreateDirectory(path);
        var file = Path.Combine(path, "0001_test.sql"); File.WriteAllText(file, "SELECT 1;");
        var environment = new TestWebEnvironment(folder.Path);
        var controller = new DeploymentsController(db, null!, new(), environment);
        Assert.IsType<OkObjectResult>(await controller.Create(new(DeployMode.Apply, [target.Id], [], null)));
        var deployment = await db.Deployments.SingleAsync(); Assert.Equal(new[] { "0001" }, deployment.Versions);
        File.WriteAllText(file, "DROP TABLE dbo.Changed;");
        var preview = Assert.IsType<DeploymentApprovalPreviewView>(Assert.IsType<OkObjectResult>(await controller.Preview(deployment.Id)).Value);
        Assert.Equal("SELECT 1;", Assert.Single(preview.Migrations).Sql); Assert.Equal(deployment.ReleaseSha256, preview.ReleaseSha256);
        var pipelines = new PipelinesController(db, null!, parser: new(), environment: environment);
        Assert.IsType<OkObjectResult>(await pipelines.Create(new("Promote", DeployMode.Apply, [], null,
            [new("First", [target.Id]), new("Second", [target.Id])], ReleaseId: deployment.ReleaseId)));
        var stages = await db.Deployments.Where(d => d.PipelineId != null).ToListAsync();
        Assert.Equal(2, stages.Count); Assert.All(stages, stage => Assert.Equal(deployment.ReleaseId, stage.ReleaseId));
        Assert.Single(await db.ReleaseBundles.ToListAsync());
    }

    [Fact]
    public async Task MissingSelectionsAndInvalidDependencyOrderCannotBeFrozen()
    {
        using var factory = new TestAppDb(); using var folder = new TempFolder(); await using var db = factory.CreateDbContext();
        folder.Write("0001_one.sql", "SELECT 1"); folder.Write("0002_two.sql", "SELECT 2");
        await Assert.ThrowsAsync<InvalidOperationException>(() => ReleaseService.FreezeAsync(db, new(), folder.Migrations, new("Missing", ["missing"])));
        await Assert.ThrowsAsync<InvalidOperationException>(() => ReleaseService.FreezeAsync(db, new(), folder.Migrations, new("Unordered", Dependencies: [new("0001", ["0002"])])));
        var release = await ReleaseService.FreezeAsync(db, new(), folder.Migrations, new("Valid", Dependencies: [new("0002", ["0001"])], Parameters: [new("AccountId", "Int")]));
        Assert.Single(ReleaseService.Read(release).Parameters);
        var subset = await ReleaseService.FreezeAsync(db, new(), folder.Migrations, new("Subset", ["0002"]));
        Assert.Equal(new[] { "0002" }, ReleaseService.Read(subset).SelectedVersions);
        Assert.Equal(2, ReleaseService.Read(subset).Migrations.Length); // Earlier applied hashes still have frozen library context.
    }
}
