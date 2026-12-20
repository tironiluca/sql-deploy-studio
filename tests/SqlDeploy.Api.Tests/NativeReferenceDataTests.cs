using System.Data.Common;
using Dapper;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class NativeReferenceDataTests
{
    [Theory]
    [InlineData(DatabaseEngines.PostgreSql,"public")]
    [InlineData(DatabaseEngines.MySql,"current")]
    public void NativeScriptsQuoteValuesAndKeepOnlyUpInQuery(string engine,string schema)
    {
        ReferenceColumn[] columns=[new("id","int",NativeType:"integer"),new("label","varchar",NativeType:"varchar")];
        var spec = new ReferenceTableSpec(schema,"labels",["id"]);
        var capture = new ReferenceCapture(new(columns,[["1","O'Reilly -- +migrate Down"]]),new(columns,[]));
        var selected=ReferenceDataService.Compare(spec,capture).Single().Id;
        var draft=ReferenceDataService.Build(spec,capture,[selected],false,DateTime.UtcNow,engine);
        var query=ReferenceDataService.QueryScript(draft.Content,engine);
        Assert.DoesNotContain("O'Reilly",query);
        Assert.DoesNotContain("DELETE FROM",query);
        Assert.DoesNotContain("XACT_ABORT",query);
        Assert.Contains("INSERT INTO",query);
        Assert.Contains(engine==DatabaseEngines.MySql?"FOR UPDATE":"IN EXCLUSIVE MODE",query);
        Assert.Contains("COMMIT;",query);
    }

    [Theory]
    [InlineData(DatabaseEngines.PostgreSql,"SQLDEPLOY_TEST_POSTGRES_CONNECTION")]
    [InlineData(DatabaseEngines.MySql,"SQLDEPLOY_TEST_MYSQL_CONNECTION")]
    public async Task NativeCatalogDependenciesPreviewGuardsAndRollback(string engine,string variable)
    {
        var value=Environment.GetEnvironmentVariable(variable);
        if(string.IsNullOrEmpty(value))return;
        await using var db=TargetConnections.Create(engine,value);
        await db.OpenAsync();
        if (string.IsNullOrEmpty(db.Database)) return;
        bool pg=engine==DatabaseEngines.PostgreSql;
        var schema=pg?"public":"current";
        var parent="ref_parent_"+Guid.NewGuid().ToString("N");
        var child="ref_child_"+Guid.NewGuid().ToString("N");
        var view="ref_view_"+Guid.NewGuid().ToString("N");
        var otherParent=parent+"_other";
        var otherChild=child+"_other";
        var sharedForeignKey="ref_fk_"+Guid.NewGuid().ToString("N");
        var identity=pg?"GENERATED ALWAYS AS IDENTITY":"AUTO_INCREMENT";
        try
        {
            await db.ExecuteAsync($"CREATE TABLE {parent}(id INT {identity} PRIMARY KEY,label VARCHAR(60),cost DECIMAL(10,2));");
            await db.ExecuteAsync($"CREATE TABLE {child}(seq INT NOT NULL,pid INT NOT NULL, PRIMARY KEY(seq,pid), CONSTRAINT {sharedForeignKey} FOREIGN KEY(pid) REFERENCES {parent}(id));");
            if (pg)
            {
                // PostgreSQL permits the same constraint name on separate tables
                // in one schema. Graph joins must use object OIDs instead of names.
                await db.ExecuteAsync($"CREATE TABLE {otherParent}(id int PRIMARY KEY);");
                await db.ExecuteAsync($"CREATE TABLE {otherChild}(id int PRIMARY KEY,pid int,CONSTRAINT {sharedForeignKey} FOREIGN KEY(pid) REFERENCES {otherParent}(id));");
            }
            await db.ExecuteAsync($"CREATE VIEW {view} AS SELECT id FROM {parent};");
            await db.ExecuteAsync($"INSERT INTO {parent}(label,cost) VALUES('before',0.10);");
            var tables=await ReferenceDataService.CatalogAsync(value,default,engine);
            var request=new ReferenceBatchRequest(Guid.NewGuid(),Guid.NewGuid(),[new(schema,child),new(schema,parent)]);
            var specs=ReferenceDataService.ResolveTables(request,tables,tables);
            Assert.Equal(parent,specs[0].Table);
            Assert.Equal(new[]{"seq","pid"},specs[1].Keys);
            var captures=await ReferenceDataService.ReadBatchAsync(value,value,request,default,engine);
            var before=captures[0].Capture.Destination;
            Assert.True(before.Columns[0].Identity);
            var next=new ReferenceRows(before.Columns,[["1","updated","2.1"],["2","test '値'","3.45"]]);
            var capture=new ReferenceCapture(next,before);
            var changes=ReferenceDataService.Compare(specs[0],capture);
            var draft=ReferenceDataService.Build(specs[0],capture,changes.Select(c=>c.Id).ToArray(),false,DateTime.UtcNow,engine);
            var sections=MigrationParser.Sections(draft.Content);
            var migration=new Migration("001",draft.Content[sections.Up],draft.Content[sections.Down!.Value],[],"001.sql");
            NativeMigrations.ValidateScript(engine,migration,"Up",DryRunMode.None);
            NativeMigrations.ValidateScript(engine,migration,"Down",DryRunMode.None);
            var query=ReferenceDataService.QueryScript(draft.Content,engine);
            await db.ExecuteAsync(query);
            Assert.Equal("test '値'",await db.ExecuteScalarAsync<string>($"SELECT label FROM {parent} WHERE id=2"));
            await db.ExecuteAsync((pg?"BEGIN;":"START TRANSACTION;")+migration.DownSql+"COMMIT;");
            Assert.Equal("before",await db.ExecuteScalarAsync<string>($"SELECT label FROM {parent} WHERE id=1"));
            Assert.Equal(1,await db.ExecuteScalarAsync<int>($"SELECT COUNT(*) FROM {parent}"));
            await db.ExecuteAsync($"UPDATE {parent} SET label='stale' WHERE id=1");
            await Assert.ThrowsAnyAsync<DbException>(()=>db.ExecuteAsync(query));
            await db.ExecuteAsync("ROLLBACK;");
            Assert.Equal("stale",await db.ExecuteScalarAsync<string>($"SELECT label FROM {parent} WHERE id=1"));
            var impact=await new ImpactCapture().ReadAsync(value,true,default,engine);
            var actualSchema=pg?"public":db.Database;
            var graph=ImpactGraphs.Build(impact.Catalog,[$"Table|{actualSchema}|{parent}"],1,"UsedBy");
            Assert.Contains(graph.Edges,e=>e.Kind=="ForeignKey" && e.From==$"Table|{actualSchema}|{child}");
            Assert.DoesNotContain(graph.Edges,e=>e.From==$"Table|{actualSchema}|{otherChild}" && e.To==$"Table|{actualSchema}|{parent}");
            Assert.Contains(graph.Edges,e=>e.Kind=="View" && e.From==$"View|{actualSchema}|{view}");
            Assert.Contains(graph.Nodes,n=>n.Name==parent && n.AllocatedBytes.HasValue);
        }
        finally
        {
            await db.ExecuteAsync("ROLLBACK;");
            await db.ExecuteAsync($"DROP VIEW IF EXISTS {view}; DROP TABLE IF EXISTS {child}; DROP TABLE IF EXISTS {parent};");
            if (pg) await db.ExecuteAsync($"DROP TABLE IF EXISTS {otherChild}; DROP TABLE IF EXISTS {otherParent};");
        }
    }
}
