using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SqlDeploy.Api.Controllers;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class FleetTests : IDisposable
{
    private readonly TestAppDb _app = new();
    private readonly TempFolder _folder = new();
    private readonly CryptoService _crypto = TestAppDb.NewCrypto();
    private readonly AppDbContext _db;
    private readonly FleetController _controller;

    public FleetTests()
    {
        _db = _app.CreateDbContext();
        var config = new ConfigurationBuilder().Build();
        var runner = new MigrationRunner(new SqlExecutor());
        _controller = new FleetController(_db, new MigrationParser(), new MigrationStatusService(_crypto, config), new SchemaDriftService(_crypto, config),
            new MigrationVerifyService(runner), _crypto, config, new TestWebEnvironment(_folder.Path));
    }

    private async Task<Target> AddTarget(string name, params string[] tags)
    {
        var target = new Target { Name = name, Tags = tags, EncryptedConnectionString = _crypto.Encrypt("Server=unreachable.invalid;Database=x;Connect Timeout=1") };
        _db.Targets.Add(target);
        await _db.SaveChangesAsync();
        return target;
    }

    // ---- drift summary ----

    private static SchemaObjectView Obj(string key, string status) => new(key, "dbo", key, key.Split('|')[0], null, null, status, false);

    [Fact]
    public void DriftSummaryCountsEachKindAndListsTheDriftedObjectsWorstFirst()
    {
        var target = new Target { Name = "Prod", Tags = ["PROD"] };
        var view = SchemaDriftService.Summarize(target, [
            Obj("Table|dbo|A", "Identical"), Obj("Table|dbo|B", "Different"), Obj("Table|dbo|C", "SourceOnly"),
            Obj("Table|dbo|D", "DestinationOnly"), Obj("View|dbo|E", "Identical")]);

        Assert.False(view.InSync);
        Assert.Equal((2, 1, 1, 1), (view.Identical, view.Different, view.Missing, view.Extra));
        Assert.Equal(["Different", "Missing", "Extra"], view.Objects.Select(o => o.Status));
        Assert.Equal("Table|dbo|B", view.Objects[0].Key);
        Assert.False(view.ObjectsTruncated);
    }

    [Fact]
    public void ATargetWithNothingDriftedIsInSync()
    {
        var view = SchemaDriftService.Summarize(new Target { Name = "QA" }, [Obj("Table|dbo|A", "Identical")]);
        Assert.True(view.InSync);
        Assert.Empty(view.Objects);
    }

    [Fact]
    public void ALongDriftListIsCappedButCountsStayExact()
    {
        var many = Enumerable.Range(0, 650).Select(i => Obj($"Table|dbo|T{i:D4}", "SourceOnly")).ToArray();
        var view = SchemaDriftService.Summarize(new Target { Name = "Prod" }, many);
        Assert.Equal(650, view.Missing);
        Assert.Equal(500, view.Objects.Length);
        Assert.True(view.ObjectsTruncated);
    }

    [Fact]
    public void TheMigrationHistoryTableIsNeverPartOfAnyBaseline()
    {
        Assert.True(MigrationVerifyService.IsHistoryTable("Table|dbo|__schema_migrations"));
        Assert.True(MigrationVerifyService.IsHistoryTable("table|DBO|__SCHEMA_MIGRATIONS"));
        Assert.False(MigrationVerifyService.IsHistoryTable("Table|dbo|Orders"));
    }

    // ---- request validation ----

    [Fact]
    public async Task StatusWithNoConnectionsIsABadRequest()
        => Assert.IsType<BadRequestObjectResult>(await _controller.Status(new MigrationStatusRequest(null, null), CancellationToken.None));

    [Fact]
    public async Task StatusFiltersByTagsAndReportsAnUnreachableConnectionInsteadOfFailing()
    {
        await AddTarget("QA-1", "QA");
        await AddTarget("PROD-1", "PROD");
        _folder.Write("0001_a.sql", "CREATE TABLE dbo.A (Id int);");

        var view = Assert.IsType<MigrationStatusView>(Assert.IsType<OkObjectResult>(
            await _controller.Status(new MigrationStatusRequest(null, ["qa"]), CancellationToken.None)).Value);

        var row = Assert.Single(view.Targets);
        Assert.Equal("QA-1", row.TargetName);
        Assert.NotNull(row.Error);
        Assert.Empty(row.Cells);
        Assert.Equal(["0001"], view.Migrations.Select(m => m.Version));
    }

    [Fact]
    public async Task DriftNeedsAKnownSnapshot()
    {
        await AddTarget("QA-1");
        Assert.IsType<BadRequestObjectResult>(await _controller.Drift(new SchemaDriftRequest(Guid.NewGuid(), null, null, null, null), CancellationToken.None));
    }

    [Fact]
    public async Task VerifyRefusesAConnectionThatIsNotTaggedAsDisposable()
    {
        var prod = await AddTarget("PROD-1", "PROD");
        var result = Assert.IsType<BadRequestObjectResult>(await _controller.Verify(new VerifyMigrationsRequest(prod.Id, ["0001"])));
        Assert.Contains("SCRATCH", result.Value!.ToString());
    }

    [Fact]
    public async Task VerifyNeedsAConnectionAndAtLeastOneMigration()
    {
        Assert.IsType<BadRequestObjectResult>(await _controller.Verify(new VerifyMigrationsRequest(Guid.NewGuid(), ["0001"])));
        var scratch = await AddTarget("Sandbox", "sandbox");
        Assert.IsType<BadRequestObjectResult>(await _controller.Verify(new VerifyMigrationsRequest(scratch.Id, [])));
    }

    [Fact]
    public async Task VerifyReportsUnusableMigrationsBeforeTouchingTheDatabase()
    {
        var scratch = await AddTarget("Sandbox", "SCRATCH");
        _folder.Write("0001_one_way.sql", "CREATE TABLE dbo.A (Id int);");

        var view = Assert.IsType<MigrationVerificationView>(Assert.IsType<OkObjectResult>(
            await _controller.Verify(new VerifyMigrationsRequest(scratch.Id, ["0001", "0099"]))).Value);

        Assert.False(view.Passed);
        var step = Assert.Single(view.Steps);
        Assert.Equal(VerifyStatuses.Failed, step.Status);
        Assert.Contains("0001: it has no Down script", step.Detail);
        Assert.Contains("0099: no such migration file", step.Detail);
    }

    [Fact]
    public async Task AnUnreachableScratchDatabaseIsReportedAsAFailedStep()
    {
        var scratch = await AddTarget("Sandbox", "SCRATCH");
        _folder.Write("0001_a.sql", "-- +migrate Up\nCREATE TABLE dbo.A (Id int);\n-- +migrate Down\nDROP TABLE dbo.A;");

        var view = Assert.IsType<MigrationVerificationView>(Assert.IsType<OkObjectResult>(
            await _controller.Verify(new VerifyMigrationsRequest(scratch.Id, ["0001"]))).Value);

        Assert.False(view.Passed);
        Assert.Equal("Connect to scratch database", view.Steps.Last().Name);
    }

    public void Dispose() { _db.Dispose(); _app.Dispose(); _folder.Dispose(); }
}
