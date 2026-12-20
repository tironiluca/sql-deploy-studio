using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Controllers;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class ConnectionMetadataTests
{
    [Theory]
    [InlineData("Server= HOST \\ INSTANCE ;Database= One ;Password=secret", "host\\instance", "One")]
    [InlineData("Data Source=tcp:HOST, 1433;Initial Catalog=Two;User Id=hidden", "tcp:host,1433", "Two")]
    [InlineData("not a connection string", null, null)]
    public void EndpointsUseOnlyBuilderFields(string value, string? server, string? database)
    {
        Assert.Equal((server, database), ConnectionMetadata.Parse(value));
    }

    [Theory]
    [InlineData(DatabaseEngines.PostgreSql, "Host=shared.example;Username=fixture;Password=secret;Database=One", "shared.example:5432", "One")]
    [InlineData(DatabaseEngines.PostgreSql, "Host=shared.example;Port=5433;Username=fixture;Password=secret;Database=Two", "shared.example:5433", "Two")]
    [InlineData(DatabaseEngines.MySql, "Server=shared.example;User ID=fixture;Password=secret;Database=One", "shared.example:3306", "One")]
    [InlineData(DatabaseEngines.MySql, "Server=shared.example;Port=3307;User ID=fixture;Password=secret;Database=Two", "shared.example:3307", "Two")]
    public void NativeEndpointsKeepDistinctPortsAndNeverReturnCredentials(string engine, string value, string server, string database)
    {
        Assert.Equal((server, database), TargetConnections.Endpoint(engine, value));
    }

    [Fact]
    public async Task EntryMetadataSurvivesRenameAndCredentialReplacementWithoutCrossingOwners()
    {
        using var factory = new TestAppDb(); var crypto = TestAppDb.NewCrypto();
        var owner = Guid.NewGuid(); var other = Guid.NewGuid(); var workspace = "project:" + Guid.NewGuid();
        await using (var db = factory.CreateDbContext()) {
            db.UseWorkspace(workspace, owner);
            var controller = new TargetsController(db, crypto, new SqlExecutor());
            var created = Assert.IsType<TargetView>(Assert.IsType<OkObjectResult>(await controller.Create(
                new("One", "Server=HOST;Database=One;Password=hidden", [], HeaderColor: "#abcdef"))).Value);
            var profile = await db.ConnectionProfiles.SingleAsync();
            Assert.Equal(profile.Id, created.ConnectionContext!.EntryId);
            Assert.Equal("#ABCDEF", created.ConnectionContext.HeaderColor);
            var second = new ConnectionProfile { Id = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff"), TargetId = created.Id, OwnerUserId = owner, Name = "Second", HeaderColor = "#112233",
                EncryptedSecret = crypto.Encrypt("Server=HOST;Database=One;Password=other") };
            db.ConnectionProfiles.Add(second); await db.SaveChangesAsync();
            await controller.Update(created.Id, new("Renamed", "Server=HOST;Database=Two;Password=new", [], created.Revision, HeaderColor: "#abcdef"));
            Assert.Equal("#112233", second.HeaderColor);
            Assert.All(await db.ConnectionProfiles.ToListAsync(), p => Assert.DoesNotContain("hidden", p.Server ?? ""));
            Assert.IsType<BadRequestObjectResult>(await controller.Update(created.Id, new("Invalid", null, [], HeaderColor: "red;position:fixed")));
        }
        await using var otherDb = factory.CreateDbContext(); otherDb.UseWorkspace(workspace, other);
        var views = Assert.IsAssignableFrom<IEnumerable<TargetView>>(Assert.IsType<OkObjectResult>(await new TargetsController(otherDb, crypto, new SqlExecutor()).Get()).Value);
        Assert.Null(Assert.Single(views).ConnectionContext);
    }

    [Theory]
    [InlineData(null, true, null)]
    [InlineData("", true, null)]
    [InlineData("   ", true, null)]
    [InlineData("  Production SQL  ", true, "Production SQL")]
    [InlineData("bad\nname", false, null)]
    public void ServerAliasesAreTrimmedAndRejectControlCharacters(string? value, bool valid, string? normalized)
    {
        Assert.Equal(valid, ConnectionMetadata.ValidServerAlias(value));
        Assert.Equal(normalized, ConnectionMetadata.ServerAlias(value));
    }

    [Fact]
    public void ServerAliasesAreLimitedInLength()
    {
        Assert.True(ConnectionMetadata.ValidServerAlias(new string('x', ConnectionMetadata.ServerAliasMaxLength)));
        Assert.False(ConnectionMetadata.ValidServerAlias(new string('x', ConnectionMetadata.ServerAliasMaxLength + 1)));
    }

    [Fact]
    public void ConnectionContextsSavedBeforeServerAliasesStillRead()
    {
        var entry = Guid.NewGuid();
        var old = System.Text.Json.JsonSerializer.Deserialize<ConnectionContext>(
            $$"""{"EntryId":"{{entry}}","ProfileName":"Old","Server":"host","Database":"one","HeaderColor":"#112233"}""");
        Assert.Equal(new ConnectionContext(entry, "Old", "host", "one", "#112233"), old);
        Assert.Null(old!.ServerAlias);
    }

    [Fact]
    public async Task ServerAliasBelongsToTheCredentialAndOnlyChangesWhenSent()
    {
        using var factory = new TestAppDb(); var crypto = TestAppDb.NewCrypto();
        await using var db = factory.CreateDbContext(); db.UseWorkspace("project:" + Guid.NewGuid(), Guid.NewGuid());
        var controller = new TargetsController(db, crypto, new SqlExecutor());
        async Task<TargetView> Save(UpdateTargetDto dto, Guid id) => Assert.IsType<TargetView>(Assert.IsType<OkObjectResult>(await controller.Update(id, dto)).Value);

        var created = Assert.IsType<TargetView>(Assert.IsType<OkObjectResult>(await controller.Create(
            new("One", "Server=HOST;Database=One;Password=hidden", [], ServerAlias: "  Production SQL "))).Value);
        Assert.Equal("Production SQL", created.ConnectionContext!.ServerAlias);
        Assert.Equal("Production SQL", (await db.ConnectionProfiles.SingleAsync()).ServerAlias);

        var renamed = await Save(new("Renamed", null, [], created.Revision), created.Id);
        Assert.Equal("Production SQL", renamed.ConnectionContext!.ServerAlias);
        var changed = await Save(new("Renamed", null, [], renamed.Revision, ServerAlias: "Reporting"), created.Id);
        Assert.Equal("Reporting", changed.ConnectionContext!.ServerAlias);
        Assert.Equal("Reporting", changed.EditableConnectionContext!.ServerAlias);
        var cleared = await Save(new("Renamed", null, [], changed.Revision, ServerAlias: ""), created.Id);
        Assert.Null(cleared.ConnectionContext!.ServerAlias);
        Assert.Null((await db.ConnectionProfiles.SingleAsync()).ServerAlias);

        Assert.IsType<BadRequestObjectResult>(await controller.Update(created.Id, new("Invalid", null, [], cleared.Revision, ServerAlias: new string('x', 101))));
        Assert.IsType<BadRequestObjectResult>(await controller.Create(new("Two", "Server=HOST", [], ServerAlias: "bad\tname")));
    }

    [Fact]
    public async Task ServerAliasIsStoredOnTheConnectionWithoutAWorkspace()
    {
        using var factory = new TestAppDb(); var crypto = TestAppDb.NewCrypto();
        await using var db = factory.CreateDbContext();
        var controller = new TargetsController(db, crypto, new SqlExecutor());
        var created = Assert.IsType<TargetView>(Assert.IsType<OkObjectResult>(await controller.Create(
            new("One", "Server=HOST;Database=One;Password=hidden", [], ServerAlias: "Production SQL"))).Value);
        Assert.Equal("Production SQL", created.ConnectionContext!.ServerAlias);
        Assert.Equal("Production SQL", (await db.Targets.SingleAsync()).ServerAlias);

        var cleared = Assert.IsType<TargetView>(Assert.IsType<OkObjectResult>(await controller.Update(created.Id, new("One", null, [], ServerAlias: ""))).Value);
        Assert.Null(cleared.ConnectionContext!.ServerAlias);
        Assert.Null((await db.Targets.SingleAsync()).ServerAlias);
    }
}
