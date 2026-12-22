using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

// Two credential entries of one connection, used by two people against each engine (issue #14).
// The database itself reports which login ran a query.
public sealed class ConnectionEntryTests
{
    [SqlServerLoginFact]
    public Task SqlServerEntriesStaySeparate() => EntriesStaySeparateAsync(DatabaseEngines.SqlServer, SqlServerQualification.Connection);

    [Theory]
    [InlineData(DatabaseEngines.PostgreSql, "SQLDEPLOY_TEST_POSTGRES_CONNECTION")]
    [InlineData(DatabaseEngines.MySql, "SQLDEPLOY_TEST_MYSQL_CONNECTION")]
    public async Task NativeEntriesStaySeparate(string engine, string variable)
    {
        if (Environment.GetEnvironmentVariable(variable) is { Length: > 0 } configured) await EntriesStaySeparateAsync(engine, configured);
    }

    private static async Task EntriesStaySeparateAsync(string engine, string configured)
    {
        await using var server = await Server.CreateAsync(engine, configured);
        await using var pipeline = await ReviewedPipeline.StartAsync();
        var responses = new ConcurrentQueue<string>();
        async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(HttpClient client, HttpMethod method, string path, object? body = null, Guid? target = null, Guid? selected = null)
        {
            using var request = new HttpRequestMessage(method, path) { Content = body is null ? null : JsonContent.Create(body) };
            if (selected is not null) request.Headers.Add("X-SqlDeploy-Profiles", JsonSerializer.Serialize(new Dictionary<Guid, Guid> { [target!.Value] = selected.Value }));
            using var response = await client.SendAsync(request); var text = await response.Content.ReadAsStringAsync(); responses.Enqueue(text);
            return (response.StatusCode, text.Length > 0 && text[0] is '{' or '[' ? JsonSerializer.Deserialize<JsonElement>(text) : default);
        }
        async Task<JsonElement> OkAsync(HttpClient client, HttpMethod method, string path, object? body = null, Guid? target = null, Guid? selected = null)
        {
            var (status, result) = await SendAsync(client, method, path, body, target, selected);
            Assert.True(status == HttpStatusCode.OK, $"{path}: {(int)status} {result}"); return result;
        }

        var connection = await OkAsync(pipeline.Admin, HttpMethod.Post, "/api/targets", new CreateTargetDto("Shared", server.For("first"), [], HeaderColor: "#ffffff", ServerAlias: "Test server", Engine: engine));
        var target = connection.GetProperty("id").GetGuid(); var first = connection.GetProperty("connectionContext").GetProperty("entryId").GetGuid();
        async Task<JsonElement> EntryAsync(HttpClient client, Guid id) => (await OkAsync(client, HttpMethod.Get, $"/api/workspace/profiles/{target}")).EnumerateArray().Single(p => p.GetProperty("id").GetGuid() == id);
        // Saves an entry as the credential editor does, with the revision that it last read.
        async Task<Guid> SaveAsync(HttpClient client, Guid? id, string? connectionString = null, string name = "Second", string purpose = "ReadWrite", bool disabled = false, DateTime? expires = null, string? color = null, bool service = false) =>
            (await OkAsync(client, HttpMethod.Put, $"/api/workspace/profiles/{target}", new { id, name, purpose, connectionString, isService = service, allowBackgroundUse = false, disabled, expiresAtUtc = expires, headerColor = color,
                revision = id is null ? null : (await EntryAsync(client, id.Value)).GetProperty("revision").GetString() })).GetProperty("id").GetGuid();
        // Selected for one query, or for the session as the header picker does.
        Task<(HttpStatusCode Status, JsonElement Body)> QueryAsync(HttpClient client, Guid? entry, bool session = false) => SendAsync(client, HttpMethod.Post, "/api/queries",
            new { targetIds = new[] { target }, sql = server.WhoAmI, recordHistory = true, profileSelections = entry is null || session ? null : new Dictionary<Guid, Guid> { [target] = entry.Value } }, target, session ? entry : null);
        async Task RanAsAsync(HttpClient client, Guid? entry, string login, Guid expected, string? color)
        {
            foreach (var session in new[] { false, true })
            {
                var (status, body) = await QueryAsync(client, entry, session); Assert.True(status == HttpStatusCode.OK, body.ToString());
                Assert.StartsWith(server.Login(login), body[0].GetProperty("result").GetProperty("rows")[0][0].GetString());
                var context = body[0].GetProperty("connectionContext");
                Assert.Equal((expected, color), (context.GetProperty("entryId").GetGuid(), context.GetProperty("headerColor").GetString()));
            }
        }
        async Task RefusedAsync(HttpClient client, Guid? entry)
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await QueryAsync(client, entry)).Status); Assert.Equal(HttpStatusCode.Forbidden, (await QueryAsync(client, entry, session: true)).Status);
        }

        // Each entry uses its own login and has its own color.
        var second = await SaveAsync(pipeline.Admin, null, server.For("second"), color: "#101010");
        await RanAsAsync(pipeline.Admin, first, "first", first, "#FFFFFF"); await RanAsAsync(pipeline.Admin, second, "second", second, "#101010");
        await OkAsync(pipeline.Admin, HttpMethod.Post, $"/api/targets/{target}/test?profileId={second}");
        Assert.NotEqual(JsonValueKind.Null, (await EntryAsync(pipeline.Admin, second)).GetProperty("lastSuccessfulTestAtUtc").ValueKind);
        Assert.Equal(JsonValueKind.Null, (await EntryAsync(pipeline.Admin, first)).GetProperty("lastSuccessfulTestAtUtc").ValueKind);

        // Replaced with a wrong password: that entry fails, and the working one is not used in its place.
        var before = await EntryAsync(pipeline.Admin, second);
        await SaveAsync(pipeline.Admin, second, server.For("second", "Wrong-Password-1"));
        var replaced = await EntryAsync(pipeline.Admin, second);
        Assert.Equal(("#101010", JsonValueKind.Null), (replaced.GetProperty("headerColor").GetString(), replaced.GetProperty("lastSuccessfulTestAtUtc").ValueKind));
        Assert.NotEqual(before.GetProperty("rotatedAtUtc").GetRawText(), replaced.GetProperty("rotatedAtUtc").GetRawText());
        var (_, failed) = await QueryAsync(pipeline.Admin, second);
        Assert.Equal((0, second), (failed[0].GetProperty("result").GetProperty("rows").GetArrayLength(), failed[0].GetProperty("connectionContext").GetProperty("entryId").GetGuid())); Assert.NotEmpty(failed[0].GetProperty("error").GetString()!);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(pipeline.Admin, HttpMethod.Post, $"/api/targets/{target}/test?profileId={second}")).Status);
        // An editor that still shows the old entry cannot save over the new one.
        Assert.Equal(HttpStatusCode.Conflict, (await SendAsync(pipeline.Admin, HttpMethod.Put, $"/api/workspace/profiles/{target}", new { id = second, name = "Second", purpose = "ReadWrite", isService = false, allowBackgroundUse = false, disabled = false, revision = before.GetProperty("revision").GetString() })).Status);
        await SaveAsync(pipeline.Admin, second, server.For("second")); await RanAsAsync(pipeline.Admin, second, "second", second, "#101010");

        // Expired, disabled, read-only or unknown: refused, never replaced. Without a selection the other entry is used.
        foreach (var unavailable in new Func<Task<Guid>>[] { () => SaveAsync(pipeline.Admin, second, expires: DateTime.UtcNow.AddMinutes(-1)), () => SaveAsync(pipeline.Admin, second, disabled: true) })
        {
            await unavailable(); await RefusedAsync(pipeline.Admin, second); await RanAsAsync(pipeline.Admin, null, "first", first, "#FFFFFF");
            var (status, body) = await SendAsync(pipeline.Admin, HttpMethod.Post, $"/api/targets/{target}/test?profileId={second}");
            Assert.Equal(HttpStatusCode.Forbidden, status); Assert.Contains("credential is unavailable", body.GetProperty("message").GetString());
        }
        await SaveAsync(pipeline.Admin, second, purpose: "ReadOnly");
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(pipeline.Admin, HttpMethod.Post, "/api/queries", new { targetIds = new[] { target }, sql = "CREATE TABLE never_created (id int)", profileSelections = new Dictionary<Guid, Guid> { [target] = second } })).Status);
        await RefusedAsync(pipeline.Admin, Guid.NewGuid());
        await SaveAsync(pipeline.Admin, second);

        // Someone else sees the connection, but neither the entries nor their server, name and color.
        var bob = await pipeline.MemberAsync("Bob", "Deployer");
        var seen = Assert.Single((await OkAsync(bob, HttpMethod.Get, "/api/targets")).EnumerateArray());
        Assert.Equal((JsonValueKind.Null, JsonValueKind.Null), (seen.GetProperty("connectionContext").ValueKind, seen.GetProperty("editableConnectionContext").ValueKind));
        Assert.Empty((await OkAsync(bob, HttpMethod.Get, $"/api/workspace/profiles/{target}")).EnumerateArray());
        Assert.DoesNotContain("Test server", seen.GetRawText()); Assert.DoesNotContain("#FFFFFF", seen.GetRawText());
        await RefusedAsync(bob, null); await RefusedAsync(bob, first);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(bob, HttpMethod.Put, $"/api/workspace/profiles/{target}", new { id = first, name = "Taken", purpose = "ReadWrite", isService = false, allowBackgroundUse = false, disabled = false, revision = (await EntryAsync(pipeline.Admin, first)).GetProperty("revision").GetString() })).Status);
        var own = await SaveAsync(bob, null, server.For("second"), name: "Bob's", color: "#336699");
        await RanAsAsync(bob, null, "second", own, "#336699"); await RefusedAsync(pipeline.Admin, own);
        // A service entry is shared, and only people who manage connections may change it.
        var service = await SaveAsync(pipeline.Admin, null, server.For("first"), name: "Service", color: "#00FF00", service: true);
        await RanAsAsync(bob, service, "first", service, "#00FF00");
        Assert.Equal(HttpStatusCode.Forbidden, (await SendAsync(bob, HttpMethod.Put, $"/api/workspace/profiles/{target}", new { id = service, name = "Service", purpose = "ReadWrite", isService = true, allowBackgroundUse = true, disabled = false, revision = (await EntryAsync(bob, service)).GetProperty("revision").GetString() })).Status);

        // Everything is still there after a restart.
        await pipeline.RestartAsync(); bob = pipeline.As("Bob");
        await RanAsAsync(bob, own, "second", own, "#336699"); await RanAsAsync(pipeline.Admin, first, "first", first, "#FFFFFF");
        var history = (await OkAsync(pipeline.Admin, HttpMethod.Get, "/api/account/query-history")).EnumerateArray().ToArray();
        Assert.Contains(second.ToString(), history.Select(entry => entry.GetProperty("profileBindingsJson").GetString()!).Aggregate(string.Concat));
        // Revoking a person's access takes their entry with it.
        await SaveAsync(bob, own, name: "Bob's", disabled: true); await SaveAsync(pipeline.Admin, service, name: "Service", disabled: true, service: true);
        await RefusedAsync(bob, null); Assert.Equal(JsonValueKind.Null, (await OkAsync(bob, HttpMethod.Get, "/api/targets"))[0].GetProperty("connectionContext").ValueKind);

        foreach (var secret in server.Secrets.Append("Wrong-Password-1"))
        {
            Assert.DoesNotContain(responses, text => text.Contains(secret, StringComparison.Ordinal));
            Assert.Empty(await pipeline.ReadAsync(db => GitDeliveryHttpTests.TablesContainingAsync(db, secret)));
        }
    }

    [Fact]
    public async Task ServersAreGroupedByTheirAddressAndAnUnreadableEntryStaysListed()
    {
        await using var pipeline = await ReviewedPipeline.StartAsync();
        (string Name, string Engine, string ConnectionString, string Server)[] entries =
        [
            ("One", DatabaseEngines.SqlServer, "Server=DB-East;Database=one;Integrated Security=true", "db-east"),
            ("Two", DatabaseEngines.SqlServer, "Data Source= db-east ;Initial Catalog=two;User ID=u;Password=p", "db-east"),
            ("Instance", DatabaseEngines.SqlServer, @"Server=db-east \ SQL2019;Database=one;Integrated Security=true", @"db-east\sql2019"),
            ("Port", DatabaseEngines.SqlServer, "Server=db-east, 1444;Database=one;Integrated Security=true", "db-east,1444"),
            ("Postgres", DatabaseEngines.PostgreSql, "Host=db-east;Port=5433;Database=one;Username=u;Password=p", "db-east:5433"),
            ("MySQL", DatabaseEngines.MySql, "Server=db-east;Port=3307;Database=one;User ID=u;Password=p", "db-east:3307")
        ];
        foreach (var entry in entries) await pipeline.PostAsync(pipeline.Admin, "/api/targets", new CreateTargetDto(entry.Name, entry.ConnectionString, [], Engine: entry.Engine));
        // An entry from before server names were stored, whose secret this installation can no longer decrypt.
        await pipeline.ChangeAsync(async db =>
        {
            var target = await db.Targets.SingleAsync(t => t.Name == "One"); var profile = await db.ConnectionProfiles.SingleAsync(p => p.TargetId == target.Id);
            (target.Server, profile.Server, profile.Database, profile.EncryptedSecret) = (null, null, null, TestAppDb.NewCrypto().Encrypt("x")[..^4] + "AAAA");
        });
        var listed = (await pipeline.Admin.GetFromJsonAsync<JsonElement>("/api/targets")).EnumerateArray().ToDictionary(t => t.GetProperty("name").GetString()!, t => t.GetProperty("connectionContext").GetProperty("server").GetString());
        Assert.Equal(entries.Length, listed.Count); Assert.Null(listed["One"]);
        foreach (var entry in entries.Skip(1)) Assert.Equal(entry.Server, listed[entry.Name]);
    }

    // A database with two logins that both may use it.
    private sealed class Server : IAsyncDisposable
    {
        private readonly string engine, configured, suffix = Guid.NewGuid().ToString("N")[..12];
        private readonly Dictionary<string, string> passwords = new() { ["first"] = "Aa1!" + Guid.NewGuid().ToString("N"), ["second"] = "Aa1!" + Guid.NewGuid().ToString("N") };

        private Server(string engine, string configured) => (this.engine, this.configured) = (engine, configured);
        public IEnumerable<string> Secrets => passwords.Values;
        public string Login(string name) => $"entry_{name}_{suffix}";
        public string WhoAmI => engine switch { DatabaseEngines.SqlServer => "SELECT SUSER_SNAME() AS Login", DatabaseEngines.PostgreSql => "SELECT current_user", _ => "SELECT CURRENT_USER()" };
        private string Database => "entry_" + suffix;
        private string With(params (string Key, string Value)[] values)
        {
            DbConnectionStringBuilder builder = engine switch
            {
                DatabaseEngines.SqlServer => new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(configured),
                DatabaseEngines.PostgreSql => new Npgsql.NpgsqlConnectionStringBuilder(configured),
                _ => new MySqlConnector.MySqlConnectionStringBuilder(configured)
            };
            foreach (var (key, value) in values) builder[key] = value;
            return builder.ConnectionString;
        }
        private string UserKey => engine == DatabaseEngines.PostgreSql ? "Username" : "User ID";
        public string For(string login, string? password = null) => With(("Database", Database), (UserKey, Login(login)), ("Password", password ?? passwords[login]));

        public static async Task<Server> CreateAsync(string engine, string configured)
        {
            var server = new Server(engine, configured);
            await server.ExecuteAsync(configured, "CREATE DATABASE " + server.Database);
            foreach (var (name, password) in server.passwords)
            {
                var login = server.Login(name);
                if (engine == DatabaseEngines.SqlServer)
                {
                    await server.ExecuteAsync(configured, $"CREATE LOGIN {login} WITH PASSWORD = '{password}'");
                    await server.ExecuteAsync(server.With(("Database", server.Database)), $"CREATE USER {login} FOR LOGIN {login}; ALTER ROLE db_owner ADD MEMBER {login};");
                }
                else if (engine == DatabaseEngines.PostgreSql) await server.ExecuteAsync(configured, $"CREATE ROLE {login} LOGIN PASSWORD '{password}'");
                else await server.ExecuteAsync(configured, $"CREATE USER {login} IDENTIFIED BY '{password}'; GRANT ALL ON {server.Database}.* TO {login};");
            }
            return server;
        }

        private async Task ExecuteAsync(string connectionString, string sql) { await using var connection = TargetConnections.Create(engine, connectionString); await connection.OpenAsync(); await connection.ExecuteAsync(sql); }

        public async ValueTask DisposeAsync()
        {
            Microsoft.Data.SqlClient.SqlConnection.ClearAllPools(); Npgsql.NpgsqlConnection.ClearAllPools(); await MySqlConnector.MySqlConnection.ClearAllPoolsAsync();
            await ExecuteAsync(configured, (engine == DatabaseEngines.SqlServer ? $"ALTER DATABASE {Database} SET SINGLE_USER WITH ROLLBACK IMMEDIATE; " : "") + $"DROP DATABASE {Database}{(engine == DatabaseEngines.PostgreSql ? " WITH (FORCE)" : "")}");
            foreach (var name in passwords.Keys) await ExecuteAsync(configured, $"DROP {(engine switch { DatabaseEngines.SqlServer => "LOGIN", DatabaseEngines.PostgreSql => "ROLE", _ => "USER" })} {Login(name)}");
        }
    }
}
