using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Controllers;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class DatabaseEngineTests
{
    private const string Pg = "Host=db.example;Username=reader;Password=\"semi;quo\"\"te\";Database=Sales";
    private const string My = "Server=db.example;User ID=reader;Password=sample;Database=Sales";

    [Theory]
    [InlineData("postgresql", Pg, "db.example:5432")]
    [InlineData("mysql", My, "db.example:3306")]
    public async Task EngineAndEndpointSurviveEditsAndAreExcludedFromSqlServerOperations(string engine, string value, string server)
    {
        using var app = new TestAppDb();
        await using var db = app.CreateDbContext();
        var user = Guid.NewGuid();
        db.UseWorkspace("user:" + user, user);
        var crypto = TestAppDb.NewCrypto();
        var controller = new TargetsController(db, crypto, new());
        var created = Assert.IsType<TargetView>(Assert.IsType<OkObjectResult>(
            await controller.Create(new("Sales", value, [], Engine: engine))).Value);
        Assert.Equal(engine, created.Engine);
        Assert.Equal(server, created.ConnectionContext?.Server);
        Assert.Equal("Sales", created.ConnectionContext?.Database);
        db.ChangeTracker.Clear();
        var edited = Assert.IsType<TargetView>(Assert.IsType<OkObjectResult>(
            await controller.Update(created.Id, new("New name", null, [], created.Revision))).Value);
        Assert.Equal(engine, edited.Engine);
        Assert.Equal(value, crypto.Decrypt((await db.ConnectionProfiles.SingleAsync()).EncryptedSecret));
        var target = await db.Targets.SingleAsync();
        await Assert.ThrowsAsync<UnsupportedEngineException>(() => db.ConnectionAsync(target, crypto));
        await Assert.ThrowsAsync<UnsupportedEngineException>(() => db.BindProfilesAsync([created.Id]));
        await Assert.ThrowsAsync<UnsupportedEngineException>(() => ExecutionAccess.TargetsAsync(db, [created.Id], "[]", true));
        await Assert.ThrowsAsync<InvalidOperationException>(() => db.BindProfilesAsync([created.Id], allowNative:true));
        Assert.IsType<OkObjectResult>(await controller.Update(created.Id, new("New name", value, [], edited.Revision, AllowBackgroundUse:true)));
        var bindings = await db.BindProfilesAsync([created.Id], allowNative:true);
        var execution = await ExecutionAccess.TargetsAsync(db, [created.Id], System.Text.Json.JsonSerializer.Serialize(bindings), true, crypto, allowNative:true);
        Assert.Equal(value, crypto.Decrypt(Assert.Single(execution).EncryptedConnectionString));
    }

    [Theory]
    [InlineData("unknown", Pg)]
    [InlineData("postgresql", "Host=/tmp;Username=reader;Password=x")]
    [InlineData("postgresql", Pg + ";Passfile=/tmp/foo")]
    [InlineData("postgresql", Pg + ";Port=65536")]
    [InlineData("mysql", My + ";AllowLoadLocalInfile=true")]
    [InlineData("mysql", My + ";SSL Mode=Preferred")]
    [InlineData("mysql", "Server=db.example;User ID=reader")]
    public async Task InvalidSettingsCannotBeDiscoveredOrSaved(string engine, string value)
    {
        using var app = new TestAppDb();
        await using var db = app.CreateDbContext();
        var controller = new TargetsController(db, TestAppDb.NewCrypto(), new());
        Assert.IsType<BadRequestObjectResult>(await controller.Create(new("No", value, [], Engine:engine)));
        Assert.IsType<BadRequestObjectResult>(await controller.DiscoverDatabases(new(value, engine), default));
        Assert.Empty(db.Targets);
    }

    [Theory]
    [InlineData(WorkspacePermission.View | WorkspacePermission.Query, "ReadWrite")]
    [InlineData(WorkspacePermission.All, "ReadOnly")]
    public async Task NativeQueriesAlwaysRequireWriteAccess(WorkspacePermission permissions, string purpose)
    {
        using var app = new TestAppDb();
        await using var db = app.CreateDbContext();
        var actor = Guid.NewGuid();
        const string workspace = "project:engine-test";
        var target = new Target { WorkspaceId = workspace, Engine = "postgresql" };
        var other = new Target { WorkspaceId = workspace };
        db.AddRange(target, other, new ConnectionProfile { WorkspaceId = workspace, TargetId = target.Id, OwnerUserId = actor, Purpose = purpose });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        db.UseWorkspace(workspace, actor, permissions);
        var crypto = TestAppDb.NewCrypto();
        var queries = new QueriesController(db, crypto, new());
        Assert.IsType<BadRequestObjectResult>(await queries.Run(new([target.Id, other.Id], "SELECT 1")));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => queries.Run(new([target.Id], "SELECT @n", ParameterDefinitions:[new("n","Int",Required:false)])));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => queries.Run(new([target.Id], "SELECT 1")));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => new TargetsController(db, crypto, new()).Query(target.Id, new("SELECT 1")));
    }

    [Theory]
    [InlineData("postgresql", "SQLDEPLOY_TEST_POSTGRES_CONNECTION", "PostgreSQL")]
    [InlineData("mysql", "SQLDEPLOY_TEST_MYSQL_CONNECTION", "MySQL")]
    public async Task NativeDiscoveryTestAndScript(string engine, string variable, string label)
    {
        var value = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrEmpty(value)) return;
        using var app = new TestAppDb();
        await using var db = app.CreateDbContext();
        var user = Guid.NewGuid();
        db.UseWorkspace("user:" + user, user);
        var crypto = TestAppDb.NewCrypto();
        var controller = new TargetsController(db, crypto, new());
        var discovery = await DatabaseDiscovery.DiscoverNativeAsync(engine, value, default);
        Assert.Equal(label, discovery.Engine);
        Assert.True(discovery.Databases.Count <= 250);
        var target = Assert.IsType<TargetView>(Assert.IsType<OkObjectResult>(
            await controller.Create(new("Test", value, [], Engine: engine))).Value);
        Assert.IsType<OkObjectResult>(await controller.Test(target.Id));
        var queries = new QueriesController(db, crypto, new());
        var result = Assert.Single(Assert.IsType<QueryTargetResultView[]>(Assert.IsType<OkObjectResult>(
            await queries.Run(new([target.Id], "SELECT 42 AS answer, NULL AS missing; SELECT 'ok' AS status;"))).Value));
        Assert.Null(result.Error);
        Assert.Equal(2, result.Result!.ResultSets!.Length);
        Assert.Equal(42, Convert.ToInt32(result.Result.Rows[0][0]));
        Assert.Null(result.Result.Rows[0][1]);
        Assert.Equal("ok", result.Result.ResultSets[1].Rows[0][0]);
        Assert.True(Assert.Single(result.Result.Batches!).Succeeded);
        if (engine == DatabaseEngines.PostgreSql)
        {
            var literal = Assert.Single(Assert.IsType<QueryTargetResultView[]>(Assert.IsType<OkObjectResult>(
                await queries.Run(new([target.Id], "SELECT $${{literal}}$$"))).Value));
            Assert.Equal("{{literal}}", literal.Result!.Rows[0][0]);
        }
        var failed = Assert.IsType<QueryResultView>(Assert.IsType<OkObjectResult>(
            await controller.Query(target.Id, new("SELECT * FROM private_missing_table"))).Value);
        Assert.NotNull(failed.Error);
        Assert.DoesNotContain("private_missing_table", failed.Error);
    }
}
