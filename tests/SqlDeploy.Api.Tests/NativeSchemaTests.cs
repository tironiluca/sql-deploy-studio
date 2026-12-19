using System.Text.Json;
using System.Data.Common;
using Dapper;
using Microsoft.AspNetCore.Mvc;
using SqlDeploy.Api.Controllers;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class NativeSchemaTests
{
    private static SchemaSnapshotObject Table(string engine, string name, string extra = "")
    {
        var pg = engine == DatabaseEngines.PostgreSql;
        var schema = pg ? "public" : "";
        var qualified = (pg ? "\"public\"." : "") + NativeSql.Quote(engine, name);
        var sql = $"CREATE TABLE {qualified} (\n  id integer{extra}\n);";
        return new($"Table|{schema}|{name}", schema, name, "Table", sql, sql, Engine:engine);
    }

    private static Dictionary<string, SchemaSnapshotObject> Objects(params SchemaSnapshotObject[] objects) =>
        objects.ToDictionary(o => o.Key, StringComparer.Ordinal);

    [Fact]
    public void NativeCompareHonorsQuotedCaseAndEngine()
    {
        var first = Table("postgresql", "Orders");
        var second = Table("postgresql", "orders");
        var objects = Objects(first, second);
        var result = SchemaCompareService.Compare(objects, Objects(first with { Definition = first.Definition.ToLowerInvariant() }),
            new(true,true,true,true,"dbo",true));
        Assert.Contains(result, o => o.Key == first.Key && o.Status == "Different");
        Assert.Contains(result, o => o.Key == second.Key && o.Status == "SourceOnly");
        Assert.Throws<InvalidOperationException>(() => SchemaCompareService.Compare(objects, Objects(Table("mysql", "orders")), null));
        Assert.Throws<InvalidOperationException>(() => NativeSchema.Types("mysql", ["Sequence"]));
    }

    [Fact]
    public async Task EmptySnapshotsStillRequireMatchingEngines()
    {
        using var app = new TestAppDb();
        await using var db = app.CreateDbContext();
        var user = Guid.NewGuid();
        db.UseWorkspace("user:" + user, user);
        var first = new SchemaSnapshot { Engine = "mysql", Content = "[]" };
        var second = new SchemaSnapshot { Engine = "postgresql", Content = "[]" };
        db.SchemaSnapshots.AddRange(first, second);
        await db.SaveChangesAsync();
        var compare = new SchemaCompareController(db, TestAppDb.NewCrypto());
        var result = await compare.Compare(new(new(null, first.Id), new(null, second.Id), null, null));
        Assert.Contains(NativeSchema.DifferentEngines, JsonSerializer.Serialize(Assert.IsType<BadRequestObjectResult>(result).Value));
    }

    [Theory]
    [InlineData("postgresql", "a\"b", "\"public\".\"a\"\"b\"")]
    [InlineData("mysql", "a`b", "`a``b`")]
    public void DraftAndExportUseNativeAlterAndEscapedIdentifiers(string engine, string name, string expected)
    {
        var before = Objects(Table(engine,name));
        var after = Objects(Table(engine,name,",\n  amount integer"));
        var draft = SchemaMigrationDraftBuilder.Build(after,before,null,false,null,null,"new","old","tester",DateTime.UtcNow,null,null);
        Assert.Equal(engine == "mysql", draft.Content.StartsWith("-- +migrate Transaction External", StringComparison.Ordinal));
        Assert.Contains($"ALTER TABLE {expected} ADD COLUMN amount integer;", draft.Content);
        Assert.Contains($"ALTER TABLE {expected} DROP COLUMN amount;", draft.Content);
        var bytes = SchemaCompareExport.Build(new("new","snapshot",after,Engine:engine),
            new("old","snapshot",before,Engine:engine),null,false,null,null,null,"tester",DateTime.UtcNow);
        using var result = JsonDocument.Parse(bytes);
        Assert.Equal(engine, result.RootElement.GetProperty("source").GetProperty("engine").GetString());
        Assert.Contains($"ALTER TABLE {expected} ADD COLUMN", result.RootElement.GetProperty("updateScript").GetProperty("text").GetString());
    }

    [Fact]
    public void BlockedChangesNeverProducePartialScriptsOrDangerousRollbacks()
    {
        var before = Objects(Table("postgresql","x",",\n  a text"));
        var after = Objects(Table("postgresql","x",",\n  a integer"),Table("postgresql","y"));
        var built = SchemaCompareService.BuildUpdateScriptWithIssues(after,before,null,true,null);
        Assert.Contains(built.Issues,i => i.Severity == "Blocked");
        Assert.DoesNotContain("CREATE TABLE",built.Script);
        Assert.Throws<InvalidOperationException>(() => SchemaMigrationDraftBuilder.Build(after,before,null,true,null,null,"A","B","tester",DateTime.UtcNow,null,null));
        var blocked = SchemaCompareService.BuildUpdateScriptWithIssues(Objects(),before,null,true,new(false,false,false,false,null,false,BlockOnPossibleDataLoss:true));
        Assert.Contains(blocked.Issues,i => i.Severity == "Blocked");
        Assert.DoesNotContain("DROP TABLE",blocked.Script);
    }

    [Theory]
    [InlineData("postgresql","SQLDEPLOY_TEST_POSTGRES_CONNECTION")]
    [InlineData("mysql","SQLDEPLOY_TEST_MYSQL_CONNECTION")]
    public async Task CaptureNativeTableAndReplayGeneratedAlter(string engine, string variable)
    {
        var connection = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrEmpty(connection)) return;
        await WithDatabase(engine, connection, async db =>
        {
            var name = "orders";
            var key = $"Table|{(engine == "postgresql" ? "public" : "")}|{name}";
            async Task<SchemaSnapshotObject> Read() => (await NativeSchema.CaptureAsync(engine,db,["Table"],default))[key];
            await db.ExecuteAsync($"CREATE TABLE {name} (id integer PRIMARY KEY)");
            var before = await Read();
            await db.ExecuteAsync($"ALTER TABLE {name} ADD COLUMN quantity integer");
            var after = await Read();
            Assert.Equal(engine, after.Engine);
            Assert.NotEqual(before.Definition, after.Definition);
            await db.ExecuteAsync($"ALTER TABLE {name} DROP COLUMN quantity");
            var script = SchemaCompareService.BuildUpdateScriptWithIssues(Objects(after), Objects(before), null, false, null);
            Assert.Empty(script.Issues);
            await db.ExecuteAsync(script.Script);
            Assert.Equal(after.Definition, (await Read()).Definition);
        });
    }

    [Fact]
    public async Task PostgreSqlOwnedSequencesRetainOptionsAndAreNotScriptedTwice()
    {
        var connection = Environment.GetEnvironmentVariable("SQLDEPLOY_TEST_POSTGRES_CONNECTION");
        if (string.IsNullOrEmpty(connection)) return;
        await WithDatabase("postgresql", connection, async db =>
        {
            var name = "sequence_columns";
            await db.ExecuteAsync($"CREATE TABLE {name} (id bigserial, counter integer GENERATED ALWAYS AS IDENTITY (START WITH 33 INCREMENT BY 5 CACHE 9))");
            await db.ExecuteAsync($"ALTER SEQUENCE {name}_id_seq START WITH 44 CACHE 6");
            var objects = await NativeSchema.CaptureAsync("postgresql", db, ["Table","Sequence"], default);
            Assert.DoesNotContain(objects.Values,o => o.Type == "Sequence" && o.Name.StartsWith(name,StringComparison.Ordinal));
            var ddl = objects[$"Table|public|{name}"].CreateScript;
            Assert.Contains("START WITH 33 CACHE 9",ddl);
            Assert.Contains("START WITH 44 CACHE 6",ddl);
            await db.ExecuteAsync($"DROP TABLE {name}");
            await db.ExecuteAsync(ddl);
            Assert.Equal(ddl, await NativeCatalog.DefinitionAsync("postgresql",db,"public",name,"table",default));
            await db.ExecuteAsync($"CREATE VIEW sequence_view (identifier) WITH (security_invoker=true, security_barrier=true) AS SELECT id FROM {name}");
            var view = await NativeCatalog.DefinitionAsync("postgresql", db, "public", "sequence_view", "view", default);
            Assert.Contains("(identifier) WITH (", view);
            Assert.Contains("security_invoker=true", view);
            Assert.Contains("security_barrier=true", view);
            await db.ExecuteAsync("DROP VIEW sequence_view");
            await db.ExecuteAsync(view);
            Assert.Equal(view, await NativeCatalog.DefinitionAsync("postgresql", db, "public", "sequence_view", "view", default));
        });
    }

    private static async Task WithDatabase(string engine, string connection, Func<DbConnection, Task> test)
    {
        var name = "schema_" + Guid.NewGuid().ToString("N");
        await using var admin = TargetConnections.Create(engine, connection);
        await admin.OpenAsync();
        await admin.ExecuteAsync("CREATE DATABASE " + name);
        try
        {
            var builder = new DbConnectionStringBuilder { ConnectionString = connection, ["Database"] = name };
            await using var db = TargetConnections.Create(engine, builder.ConnectionString);
            await db.OpenAsync();
            await test(db);
        }
        finally { await admin.ExecuteAsync("DROP DATABASE " + name); }
    }
}
