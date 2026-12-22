using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using SqlDeploy.Api.Models;
using Xunit;

namespace SqlDeploy.Api.Tests;

// Typed parameters and saved assets through the HTTP API against SQL Server (issue #15).
public sealed class QueryAssetSqlTests
{
    // Values are checked with literals on the server, so a conversion on the way in cannot hide behind the same one on the way out.
    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task SqlServerReceivesExactlyTheEnteredValueOfEveryType()
    {
        await using var pipeline = await ReviewedPipeline.StartAsync();
        var (target, database) = await pipeline.TargetAsync("Values");
        await database.ExecuteAsync("CREATE TABLE dbo.[Value] (Id int NOT NULL PRIMARY KEY, [Int] int NULL, [BigInt] bigint NULL, [Decimal] decimal(38,28) NULL, WholeDecimal decimal(38,0) NULL, [Bit] bit NULL, [NVarChar] nvarchar(4000) NULL, [UniqueIdentifier] uniqueidentifier NULL, [DateTime2] datetime2(7) NULL);");
        var full = string.Concat(Enumerable.Repeat("é", 4000));
        (string Column, string Type, string? Value, string Expected)[] cases =
        [
            ("Int", "Int", "-2147483648", "= -2147483648"), ("Int", "Int", " 7 ", "= 7"),
            ("BigInt", "BigInt", "-9223372036854775808", "= -9223372036854775808"), ("BigInt", "BigInt", "9007199254740993", "= 9007199254740993"),
            ("Decimal", "Decimal", "-0.0000000000000000000000000001", "= -0.0000000000000000000000000001"), ("Decimal", "Decimal", "1234.50", "= 1234.5"), ("Decimal", "Decimal", "+.5", "= 0.5"),
            ("WholeDecimal", "Decimal", "9999999999999999999999999999", "= 9999999999999999999999999999"),
            ("Bit", "Bit", "false", "= 0"), ("Bit", "Bit", "true", "= 1"),
            ("NVarChar", "NVarChar", "", "= N'' AND DATALENGTH([NVarChar]) = 0"), ("NVarChar", "NVarChar", "  é 日本 😀  ", "= N'  é 日本 😀  ' AND DATALENGTH([NVarChar]) = 22"),
            ("NVarChar", "NVarChar", "'); DROP TABLE dbo.[Value]; --", "= N'''); DROP TABLE dbo.[Value]; --'"), ("NVarChar", "NVarChar", full, "= REPLICATE(N'é', 4000)"),
            ("NVarChar", "NVarChar", "NULL", "= N'NULL'"),
            ("UniqueIdentifier", "UniqueIdentifier", "{00112233-4455-6677-8899-AABBCCDDEEFF}", "= '00112233-4455-6677-8899-aabbccddeeff'"),
            ("DateTime2", "DateTime2", "2026-12-31T23:59:59.9999999", "= '2026-12-31T23:59:59.9999999'"), ("DateTime2", "DateTime2", "0001-01-01", "= '0001-01-01'"),
            ("DateTime2", "DateTime2", "2026-03-04 05:06", "= '2026-03-04T05:06:00'"), ("DateTime2", "DateTime2", "2026-03-29T02:30:00Z", "= '2026-03-29T02:30:00'"),
            .. new[] { "Int", "BigInt", "Decimal", "Bit", "NVarChar", "UniqueIdentifier", "DateTime2" }.Select(type => (type, type, (string?)null, "IS NULL"))
        ];
        for (var id = 0; id < cases.Length; id++)
        {
            var (column, type, value, expected) = cases[id];
            ReleaseParameter[] definitions = [new("id", "Int"), new("value", type, Required: false), new("column", "NVarChar", Identifier: true)];
            Dictionary<string, object?> values = new() { ["id"] = id, ["value"] = value, ["column"] = column };
            // A script stages its values; a single SELECT binds them directly.
            await RunAsync(pipeline.Admin, target, "INSERT dbo.[Value] (Id, {{column}}) VALUES (@id, @value);\nGO\nUPDATE dbo.[Value] SET {{column}} = @value WHERE Id = @id;", definitions, values);
            Assert.True(await database.ScalarAsync($"SELECT COUNT(*) FROM dbo.[Value] WHERE Id = {id} AND [{column}] {expected}") == 1, $"Script: {type} {value}");
            var found = await RunAsync(pipeline.Admin, target, "SELECT COUNT(*) AS Found FROM dbo.[Value] WHERE Id = @id AND ({{column}} = @value OR {{column}} IS NULL AND @value IS NULL)", definitions, values);
            Assert.True(found.GetProperty("rows")[0][0].GetInt32() == 1, $"SELECT: {type} {value}");
        }
    }

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task IdentifiersReachOnlyTheNamedObject()
    {
        await using var pipeline = await ReviewedPipeline.StartAsync();
        var (target, database) = await pipeline.TargetAsync("Names");
        await database.ExecuteAsync("CREATE TABLE dbo.Keep (Id int);");
        ReleaseParameter[] definitions = [new("schema", "NVarChar", Identifier: true), new("table", "NVarChar", Identifier: true), new("column", "NVarChar", Identifier: true), new("value", "Int")];
        string[] names = ["Odd]Name", "a]; DROP TABLE dbo.Keep; --", "dbo.Keep", "[Quoted]", "It's \"here\"", "SELECT", " space ", "{{column}}", "@value", "日本", new string('n', 128)];
        foreach (var schema in new[] { "dbo", "Sales]; DROP TABLE dbo.Keep; --" })
        {
            if (schema != "dbo") await RunAsync(pipeline.Admin, target, "CREATE SCHEMA {{schema}}", [definitions[0]], new() { ["schema"] = schema });
            foreach (var name in names)
            {
                Dictionary<string, object?> values = new() { ["schema"] = schema, ["table"] = name, ["column"] = name, ["value"] = 42 };
                await RunAsync(pipeline.Admin, target, "CREATE TABLE {{schema}}.{{table}} ({{column}} int);\nGO\nINSERT {{schema}}.{{table}} ({{column}}) VALUES (@value);", definitions, values);
                var read = await RunAsync(pipeline.Admin, target, "SELECT {{column}} FROM {{schema}}.{{table}} WHERE {{column}} = @value", definitions, values);
                Assert.Equal((name, 42), (read.GetProperty("columns")[0].GetString(), read.GetProperty("rows")[0][0].GetInt32()));
                Assert.Equal(1, await database.ScalarAsync($"SELECT COUNT(*) FROM sys.tables WHERE name = N'{name.Replace("'", "''")}' AND schema_id = SCHEMA_ID(N'{schema}')"));
            }
        }
        Assert.Equal(1 + 2 * names.Length, await database.ScalarAsync("SELECT COUNT(*) FROM sys.tables"));
    }

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task RefusedInputRunsNothingAndIsNotRecorded()
    {
        await using var pipeline = await ReviewedPipeline.StartAsync();
        var (target, database) = await pipeline.TargetAsync("Refused");
        await database.ExecuteAsync("CREATE TABLE dbo.Hit (Id int);");
        const string Script = "INSERT dbo.Hit VALUES (1);\nGO\nSELECT @value, 1 AS {{name}};";
        async Task RefusedAsync(string sql, ReleaseParameter[] definitions, Dictionary<string, object?>? values, string reason)
        {
            var response = await pipeline.Admin.PostAsJsonAsync("/api/queries", new { targetIds = new[] { target }, sql, recordHistory = true, parameterDefinitions = definitions, parameters = values });
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.BadRequest && text.Contains(reason, StringComparison.Ordinal), $"{reason}: {(int)response.StatusCode} {text}");
        }
        (string Type, string Value)[] invalid =
        [
            ("Int", "1.5"), ("Int", "2147483648"), ("Int", "1; DROP TABLE dbo.Hit"), ("BigInt", "9223372036854775808"), ("BigInt", "1e3"),
            // A decimal comma, thousands separators and digits that do not fit used to be changed silently.
            ("Decimal", "1,5"), ("Decimal", "1,234.5"), ("Decimal", "1.234,5"), ("Decimal", "1.00000000000000000000000000001"), ("Decimal", "NaN"),
            ("Bit", "1"), ("Bit", "yes"), ("NVarChar", new string('x', 4001)), ("UniqueIdentifier", "00112233"),
            // The first is ambiguous, the second a date of today, the third depends on the time zone of the server.
            ("DateTime2", "03/04/2026"), ("DateTime2", "12:30"), ("DateTime2", "2026-10-19T12:00:00+02:00"), ("DateTime2", "2026-02-30"), ("DateTime2", "2026-10-19T12:00:00.12345678")
        ];
        ReleaseParameter name = new("name", "NVarChar", Identifier: true);
        foreach (var (type, value) in invalid) await RefusedAsync(Script, [new("value", type), name], new() { ["value"] = value, ["name"] = "Name" }, $"Parameter value is not a valid {type}.");
        ReleaseParameter[] valid = [new("value", "Int"), name];
        await RefusedAsync(Script, valid, null, "Parameter value is required.");
        await RefusedAsync(Script, valid, new() { ["value"] = null, ["name"] = "Name" }, "Parameter value is required.");
        await RefusedAsync(Script, valid, new() { ["value"] = 1 }, "Parameter name is required.");
        await RefusedAsync(Script, valid, new() { ["value"] = 1, ["name"] = new string('n', 129) }, "Identifier name must be one SQL identifier");
        await RefusedAsync(Script, valid, new() { ["value"] = 1, ["name"] = "Name", ["other"] = 1 }, "undeclared");
        await RefusedAsync(Script, [valid[0]], new() { ["value"] = 1 }, "unresolved identifier placeholder");
        await RefusedAsync(Script.Replace("{{name}}", "[{{name}}]"), valid, new() { ["value"] = 1, ["name"] = "Name" }, "outside quoted names");
        await RefusedAsync(Script.Replace("{{name}}", "@name"), valid, new() { ["value"] = 1, ["name"] = "Name" }, "use {{name}}");
        // Two names that SQL Server would treat as one.
        await RefusedAsync(Script, [.. valid, new("VALUE", "Int")], new() { ["value"] = 1, ["VALUE"] = 2, ["name"] = "Name" }, "unique SQL parameter names");
        await RefusedAsync(Script, [valid[0], new("Value", "NVarChar", Identifier: true)], new() { ["value"] = 1, ["Value"] = "Name" }, "unique SQL parameter names");
        Assert.Equal(0, await database.ScalarAsync("SELECT COUNT(*) FROM dbo.Hit"));
        Assert.Empty((await pipeline.Admin.GetFromJsonAsync<JsonElement[]>("/api/account/query-history"))!);

        // A name the script declares itself, and one that is not declared at all, are for SQL Server to refuse.
        foreach (var (sql, message) in new[] { ("DECLARE @value int = 1; INSERT dbo.Hit VALUES (@value);", "already been declared"), ("INSERT dbo.Hit VALUES (@missing);", "Must declare the scalar variable") })
            Assert.Contains(message, (await PostAsync(pipeline.Admin, target, sql, [valid[0]], new() { ["value"] = 1 })).GetProperty("error").GetString());
        Assert.Equal(0, await database.ScalarAsync("SELECT COUNT(*) FROM dbo.Hit"));
    }

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task EnteredValuesAreUsedOnceAndNeverStored()
    {
        await using var pipeline = await ReviewedPipeline.StartAsync();
        var (target, database) = await pipeline.TargetAsync("Private");
        await database.ExecuteAsync("CREATE TABLE dbo.Person (Id int NOT NULL, Name nvarchar(100) NULL); INSERT dbo.Person VALUES (1, N'value-marker-7f3a');");
        const string Marker = "value-marker-7f3a", Sql = "SELECT Id FROM {{table}} WHERE Name = @name";
        ReleaseParameter[] definitions = [new("name", "NVarChar"), new("table", "NVarChar", Identifier: true)];
        var editor = await pipeline.MemberAsync("Bob", "QueryUser"); var viewer = await pipeline.MemberAsync("Vera", "Viewer");

        // The same name in the project, and in the author's own workspace.
        var shared = await SaveAsync(pipeline.Admin, new { name = "People", sql = Sql, parameters = definitions, values = new { name = Marker } });
        var second = await SaveAsync(editor, new { name = "People", sql = Sql, kind = "Snippet", parameters = definitions });
        Assert.NotEqual(shared.Id, second.Id);
        Assert.Equal(2, (await viewer.GetFromJsonAsync<SavedQuery[]>("/api/account/queries"))!.Count(query => query.Name == "People"));
        Assert.Equal(HttpStatusCode.Forbidden, (await PostRawAsync(viewer, target, Sql, definitions, new() { ["name"] = Marker, ["table"] = "Person" })).StatusCode);

        // The opened asset asks for its values again and then finds the row.
        var opened = (await editor.GetFromJsonAsync<SavedQuery[]>("/api/account/queries"))!.Single(query => query.Id == shared.Id);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostRawAsync(pipeline.Admin, target, opened.Sql, opened.Parameters, null)).StatusCode);
        Assert.Equal(1, (await RunAsync(pipeline.Admin, target, opened.Sql, opened.Parameters, new() { ["name"] = Marker, ["table"] = "Person" })).GetProperty("rows")[0][0].GetInt32());
        // A failing value is recorded as a failure, still without the value.
        Assert.NotNull((await PostAsync(pipeline.Admin, target, "SELECT CAST(@name AS int) FROM {{table}}", definitions, new() { ["name"] = Marker, ["table"] = "Person" })).GetProperty("error").GetString());

        await pipeline.RestartAsync();
        var history = (await pipeline.Admin.GetFromJsonAsync<JsonElement[]>("/api/account/query-history"))!;
        Assert.Equal([1, 0], history.Select(entry => entry.GetProperty("failedTargets").GetInt32()));
        Assert.Equal((Sql, "name"), (history[1].GetProperty("sql").GetString(), history[1].GetProperty("parameters")[0].GetProperty("name").GetString()));
        Assert.Empty((await pipeline.As("Bob").GetFromJsonAsync<JsonElement[]>("/api/account/query-history"))!);
        Assert.Empty(await pipeline.ReadAsync(db => GitDeliveryHttpTests.TablesContainingAsync(db, Marker)));
        Assert.Contains("SavedQueries", await pipeline.ReadAsync(db => GitDeliveryHttpTests.TablesContainingAsync(db, "WHERE Name = @name")));
    }

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task PresetsBelongToThePersonAndSurviveARestart()
    {
        await using var pipeline = await ReviewedPipeline.StartAsync(); await pipeline.MemberAsync("Bob", "Viewer");
        const string Path = "/api/account/preferences/schema-compare-presets";
        var presets = new[] { new { id = "one", name = "Tables only", objectTypes = new[] { "Table" }, options = new { defaultSchema = "dbo", ignoreCase = true } } };
        Assert.Equal(JsonValueKind.Null, (await pipeline.Admin.GetFromJsonAsync<JsonElement>(Path)).GetProperty("value").ValueKind);
        var saved = await pipeline.Admin.PutAsJsonAsync(Path, new { value = presets }); saved.EnsureSuccessStatusCode();
        var revision = (await saved.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("revision").GetString();
        // A second browser that has not seen this revision cannot replace it.
        Assert.Equal(HttpStatusCode.Conflict, (await pipeline.Admin.PutAsJsonAsync(Path, new { value = Array.Empty<object>(), revision = "older" })).StatusCode);
        await pipeline.RestartAsync();
        var project = await pipeline.Admin.GetFromJsonAsync<JsonElement>(Path);
        Assert.Equal((revision, "Tables only"), (project.GetProperty("revision").GetString(), project.GetProperty("value")[0].GetProperty("name").GetString()));
        using var personal = new HttpClient { BaseAddress = pipeline.Address }; personal.DefaultRequestHeaders.Add("X-Test-User", "Alice");
        Assert.Equal(project.GetRawText(), (await personal.GetFromJsonAsync<JsonElement>(Path)).GetRawText());
        Assert.Equal(JsonValueKind.Null, (await pipeline.As("Bob").GetFromJsonAsync<JsonElement>(Path)).GetProperty("value").ValueKind);
    }

    private static async Task<SavedQuery> SaveAsync(HttpClient client, object body)
    {
        var response = await client.PutAsJsonAsync("/api/account/queries", body); response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<SavedQuery>())!;
    }

    private static Task<HttpResponseMessage> PostRawAsync(HttpClient client, Guid target, string sql, ReleaseParameter[] definitions, Dictionary<string, object?>? values) =>
        client.PostAsJsonAsync("/api/queries", new { targetIds = new[] { target }, sql, recordHistory = true, parameterDefinitions = definitions, parameters = values });

    private static async Task<JsonElement> PostAsync(HttpClient client, Guid target, string sql, ReleaseParameter[] definitions, Dictionary<string, object?> values)
    {
        var response = await PostRawAsync(client, target, sql, definitions, values);
        var text = await response.Content.ReadAsStringAsync(); Assert.True(response.IsSuccessStatusCode, text);
        return JsonSerializer.Deserialize<JsonElement>(text)[0];
    }

    private static async Task<JsonElement> RunAsync(HttpClient client, Guid target, string sql, ReleaseParameter[] definitions, Dictionary<string, object?> values)
    {
        var result = await PostAsync(client, target, sql, definitions, values);
        Assert.True(result.GetProperty("error").ValueKind == JsonValueKind.Null, result.GetProperty("error").ToString());
        return result.GetProperty("result");
    }
}
