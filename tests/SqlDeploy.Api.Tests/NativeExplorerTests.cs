using System.Data.Common;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Controllers;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class NativeExplorerTests
{
    [Theory]
    [InlineData("postgresql")]
    [InlineData("mysql")]
    public async Task BulkImportChecksEnginesAndKeepsCredentialsPrivate(string engine)
    {
        using var app = new TestAppDb(); await using var db = app.CreateDbContext();
        var user = Guid.NewGuid(); db.UseWorkspace("user:" + user, user);
        var crypto = TestAppDb.NewCrypto(); var bulk = new TargetsBulkController(db, crypto);
        var value = engine == "postgresql" ? "Host=localhost;Username=demo;Password=secret;Database=sales" : "Server=localhost;User ID=demo;Password=secret;Database=sales";
        JsonElement Payload(object payload) => JsonSerializer.SerializeToElement(payload);
        var imported = await bulk.BulkImport(Payload(new { first = new { engine, connectionString = value }, second = "Server=sql" }));
        Assert.IsType<OkObjectResult>(imported);
        var target = await db.Targets.SingleAsync(t => t.Name == "first");
        Assert.Equal(engine, target.Engine);
        Assert.Equal("", target.EncryptedConnectionString);
        var profile = await db.ConnectionProfiles.SingleAsync(p => p.TargetId == target.Id);
        Assert.Equal("sales", profile.Database);
        Assert.Equal(value, crypto.Decrypt(profile.EncryptedSecret));
        Assert.False(profile.AllowBackgroundUse);
        Assert.IsType<BadRequestObjectResult>(await bulk.BulkImport(Payload(new { first = "Server=other" })));
        Assert.IsType<BadRequestObjectResult>(await bulk.BulkImport(Payload(new { third = "Server=new", invalid = new { engine, connectionString = "not valid" } })));
        Assert.Equal(2, await db.Targets.CountAsync());
        Assert.Equal(value, crypto.Decrypt(profile.EncryptedSecret));
    }

    [Theory]
    [InlineData("SELECT id FROM items;",true)]
    [InlineData("SELECT count(*) FROM items",true)]
    [InlineData("SELECT 1; DELETE FROM items",false)]
    [InlineData("SELECT 1 INTO OUTFILE '/tmp/file'",false)]
    [InlineData("SELECT pg_catalog.pg_sleep(10)",false)]
    [InlineData("SELECT some_function()",false)]
    [InlineData("SELECT 1 /*!50000 INTO OUTFILE 'x' */",false)]
    [InlineData("SELECT @x := 1",false)]
    public void ReadOnlySubsetRejectsUnsafeCommands(string sql,bool allowed) =>
        Assert.Equal(allowed,NativeSql.IsSelect(sql));

    [Theory]
    [InlineData("postgresql","\"orders\"")]
    [InlineData("mysql","`orders`")]
    public void IdentifierSubstitutionOnlyAcceptsUnquotedIdentifiers(string engine, string quoted)
    {
        var names = new Dictionary<string,string> { ["table"] = "orders" };
        Assert.Equal($"SELECT * FROM {quoted} WHERE name='sample'", NativeSql.RenderIdentifiers(engine,
            "SELECT * FROM {{table}} WHERE name='sample'", names));
        Assert.Throws<InvalidOperationException>(() => NativeSql.RenderIdentifiers(engine, "SELECT '{{table}}'", names));
        Assert.Throws<InvalidOperationException>(() => NativeSql.RenderIdentifiers(engine, "SELECT 1 /* {{table}} */", names));
        if (engine == "postgresql")
            Assert.Throws<InvalidOperationException>(() => NativeSql.RenderIdentifiers(engine, "SELECT $$ {{table}} $$", names));
    }

    [Theory]
    [InlineData("postgresql","SQLDEPLOY_TEST_POSTGRES_CONNECTION")]
    [InlineData("mysql","SQLDEPLOY_TEST_MYSQL_CONNECTION")]
    public async Task NativeCatalogRelationshipsScriptsAndParameters(string engine,string variable)
    {
        var value = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrEmpty(value)) return;
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var parent = "parent_" + suffix; var child = "child_" + suffix; var view = "view_" + suffix;
        await using var connection = TargetConnections.Create(engine, value);
        await connection.OpenAsync();
        var schema = engine == "postgresql" ? "public" : connection.Database;
        string Q(string name) => NativeSql.Quote(engine,schema) + "." + NativeSql.Quote(engine,name);
        async Task Exec(string sql)
        {
            await using var cmd = connection.CreateCommand(); cmd.CommandText = sql; await cmd.ExecuteNonQueryAsync();
        }
        try
        {
            await Exec($"CREATE TABLE {Q(parent)} (id integer PRIMARY KEY, label varchar(40) NOT NULL)");
            await Exec($"CREATE TABLE {Q(child)} (id integer PRIMARY KEY, parent_id integer, FOREIGN KEY(parent_id) REFERENCES {Q(parent)}(id))");
            await Exec($"INSERT INTO {Q(parent)} (id,label) VALUES (7,'sample')");
            await Exec($"CREATE VIEW {Q(view)} AS SELECT id,label FROM {Q(parent)}");
            var catalog = await NativeCatalog.CatalogAsync(engine,value,default);
            Assert.Equal(engine,catalog.Engine);
            Assert.Contains(catalog.Tables,t=>t.Name==parent && t.ColumnCount==2);
            Assert.Contains(catalog.Views,t=>t.Name==view);
            var detail = await NativeCatalog.ObjectAsync(engine,value,schema,parent,default);
            Assert.Equal("id",detail!.Columns[0].Name);
            Assert.False(detail.Columns[1].IsNullable);
            var relationships = await NativeCatalog.RelationshipsAsync(engine,value,default);
            Assert.Contains(relationships,r=>r.FromTable==child && r.FromColumn=="parent_id" && r.ToTable==parent && r.ToColumn=="id");
            var script = await NativeCatalog.ScriptAsync(engine,value,schema,parent,"create",default);
            Assert.StartsWith("CREATE TABLE",script!.Script);
            var read = await NativeQuery.ReadAsync(engine,value,$"SELECT id FROM {Q(parent)}",default);
            Assert.Equal(7,Convert.ToInt32(read.Rows[0][0]));
            var (sql,parameters) = NativeSql.Bind(engine,$"SELECT label FROM {Q(parent)} WHERE id=@id",[new("id","Int",true)],new(){["id"]=JsonSerializer.SerializeToElement(7)});
            var result = await NativeQuery.ExecuteAsync(engine,value,sql,default,parameters:parameters,readOnly:true);
            Assert.Null(result.Error);
            Assert.Equal("sample",Assert.Single(result.ResultSets).Rows[0][0]);
            await Assert.ThrowsAsync<ArgumentException>(()=>NativeQuery.ReadAsync(engine,value,$"DELETE FROM {Q(parent)}",default));
        }
        finally
        {
            await Exec($"DROP VIEW IF EXISTS {Q(view)}");
            await Exec($"DROP TABLE IF EXISTS {Q(child)}");
            await Exec($"DROP TABLE IF EXISTS {Q(parent)}");
        }
    }
}
