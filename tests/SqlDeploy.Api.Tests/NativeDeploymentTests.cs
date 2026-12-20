using System.Data.Common;
using System.Text.Json;
using Dapper;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class NativeDeploymentTests
{
    private static Migration Script(string sql) => new("0001",sql,"DROP TABLE accounts",new byte[32],"0001_test.sql");

    [Theory]
    [InlineData("mysql","CREATE TABLE accounts(id int)")]
    [InlineData("mysql","INSERT INTO accounts VALUES (1); TRUNCATE accounts")]
    [InlineData("mysql","SELECT 1; /*! COMMIT */")]
    [InlineData("mysql","DELIMITER $$\nSELECT 1$$")]
    [InlineData("postgresql","SELECT 1; COMMIT")]
    [InlineData("postgresql","SELECT pg_advisory_unlock_all()")]
    [InlineData("postgresql","DELETE FROM public.__schema_migrations")]
    public void AtomicScriptsRejectControlStatementsAndImplicitCommits(string engine,string sql)
        => Assert.Throws<InvalidOperationException>(()=>NativeMigrations.ValidateScript(engine,Script(sql),"Up",DryRunMode.None));

    [Theory]
    [InlineData("CREATE FUNCTION f() RETURNS integer LANGUAGE plpgsql AS $$ BEGIN RETURN 1; END $$;")]
    [InlineData("SELECT CASE WHEN 1=1 THEN 1 ELSE 0 END;")]
    [InlineData("SELECT $abc$COMMIT;$abc$;")]
    [InlineData("/* outer /* nested */ comment */ SELECT 'COMMIT';")]
    public void PostgreSqlAtomicAllowsRoutineDefinitionsAndLiterals(string sql)
        => NativeMigrations.ValidateScript("postgresql",Script(sql),"Up",DryRunMode.TransactionSimulated);

    [Theory]
    [InlineData("SELECT 1; /* comment */ COMMIT")]
    [InlineData("SELECT 1; /* nested /* comment */ */ END")]
    [InlineData("SELECT '$abc$'; COMMIT; SELECT '$abc$'")]
    [InlineData("SELECT 1; PREPARE TRANSACTION 'name'")]
    public void PostgreSqlAtomicRejectsOuterControlEvenWithCommentsAndQuotes(string sql)
        => Assert.Throws<InvalidOperationException>(()=>NativeMigrations.ValidateScript("postgresql",Script(sql),"Up",DryRunMode.None));

    [Fact]
    public void ExternalScriptsRequireExplicitExecutionAndPlansUseOneDialect()
    {
        var external = Script("CREATE TABLE accounts (id int)") with {TransactionMode=MigrationTransactionMode.External};
        NativeMigrations.ValidateScript("mysql",external,"Up",DryRunMode.None);
        Assert.Throws<InvalidOperationException>(()=>NativeMigrations.ValidateScript("postgresql",external,"Up",DryRunMode.TransactionSimulated));
        Assert.Throws<InvalidOperationException>(()=>DeploymentPlanner.TargetEngine([new() {Engine="mysql"},new() {Engine="postgresql"}]));
    }

    [Fact]
    public async Task MySqlExternalBoundaryDetectsOpenTransactions()
    {
        var configured = Environment.GetEnvironmentVariable("SQLDEPLOY_TEST_MYSQL_CONNECTION");
        if (string.IsNullOrEmpty(configured)) return;
        await using var db = TargetConnections.Create("mysql",configured);
        await db.OpenAsync();
        await NativeMigrations.RequireMySqlExternalBoundaryAsync(db,default);
        await db.ExecuteAsync("START TRANSACTION");
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(()=>NativeMigrations.RequireMySqlExternalBoundaryAsync(db,default));
        }
        finally { await db.ExecuteAsync("ROLLBACK"); }
        await NativeMigrations.RequireMySqlExternalBoundaryAsync(db,default);
        await db.ExecuteAsync("SET autocommit=0");
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(()=>NativeMigrations.RequireMySqlExternalBoundaryAsync(db,default));
        }
        finally { await db.ExecuteAsync("SET autocommit=1"); }
    }

    [Theory]
    [InlineData("postgresql", "SQLDEPLOY_TEST_POSTGRES_CONNECTION")]
    [InlineData("mysql", "SQLDEPLOY_TEST_MYSQL_CONNECTION")]
    public async Task LivePlanCompileApplyValidateAndRollback(string engine,string variable)
    {
        var configured = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrEmpty(configured)) return;
        var name = "deploy_" + Guid.NewGuid().ToString("N");
        await using var admin = TargetConnections.Create(engine,configured);
        await admin.OpenAsync();
        await admin.ExecuteAsync("CREATE DATABASE " + name);
        try
        {
            var value = new DbConnectionStringBuilder { ConnectionString=configured, ["Database"]=name }.ConnectionString;
            using var factory = new TestAppDb();
            using var folder = new TempFolder();
            var crypto = TestAppDb.NewCrypto();
            await using var context = factory.CreateDbContext();
            var user = Guid.NewGuid();
            context.UseWorkspace("project:native",user);
            var target = new Target {Engine=engine};
            context.AddRange(target,new ConnectionProfile {TargetId=target.Id,OwnerUserId=user,AllowBackgroundUse=true,EncryptedSecret=crypto.Encrypt(value)});
            await context.SaveChangesAsync();
            var directive = engine == "mysql" ? "-- +migrate Transaction External\n" : "";
            folder.Write("0001_test.sql",directive+"-- +migrate Up\nCREATE TABLE accounts (id int PRIMARY KEY);\n-- +migrate Down\nDROP TABLE accounts;");
            var release = await ReleaseService.FreezeAsync(context,new(),folder.Migrations,new("Native",Prerequisites:[new("db","DatabaseName",name)]));
            await context.SaveChangesAsync();
            var bindings = await context.BindProfilesAsync([target.Id],allowNative:true);
            var plan = await new DeploymentPlanner(crypto).FreezeAsync(context,release,new(release.Id,DeployMode.Apply,[target.Id]),bindings);
            var planned = Assert.Single(DeploymentPlanner.Read(plan).Targets);
            var create = Assert.Single(ReleaseService.Read(release).Migrations).Migration;
            await using var db = TargetConnections.Create(engine,value);
            await db.OpenAsync();
            await using var lease = await NativeMigrations.LockAsync(db,2,default);
            var completed = new List<(Guid Id,string State)>();
            var observer = new MigrationRunObserver(Guid.NewGuid(),(m,d,i)=>Task.FromResult(Guid.NewGuid()),
                (id,state,message)=>{completed.Add((id,state));return Task.CompletedTask;}, Plan:planned);
            await NativeMigrations.RunLockedAsync(db,[create],["0001"],"Up","tester",default,observer,DryRunMode.CompileOnly);
            Assert.Equal(StepStates.CompileChecked,Assert.Single(completed).State);
            if (engine == "postgresql")
                await NativeMigrations.RunLockedAsync(db,[create],["0001"],"Up","tester",default,observer,DryRunMode.TransactionSimulated);
            var schema = engine == "postgresql" ? "public" : name;
            Assert.Equal(0,await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM information_schema.tables WHERE table_schema=@schema",new {schema}));
            await NativeMigrations.RunLockedAsync(db,[create],["0001"],"Up","tester",default,observer);
            Assert.Equal("0001",Assert.Single(await NativeMigrations.HistoryAsync(db,default)).Version);
            Assert.Equal(StepStates.Committed,(await NativeMigrations.ReadReceiptAsync(db,completed.Last().Id,default))!.State);
            await Assert.ThrowsAsync<InvalidOperationException>(()=>NativeMigrations.RunLockedAsync(db,[create],["0001"],"Up","tester",default,observer));
            var insert = Script("INSERT INTO accounts VALUES (@value)") with {Version="0002",DownSql="DELETE FROM accounts WHERE id=@value"};
            observer = observer with {Plan=null,Parameters=[new("value","Int",JsonSerializer.SerializeToElement(5))]};
            await NativeMigrations.RunLockedAsync(db,[create,insert],["0002"],"Up","tester",default,observer);
            var outcome = await ValidationGateService.EvaluateNativeAsync(db,null,new("rows","Post","SELECT COUNT(*) FROM accounts","Scalar","BigInt","Equal","1"),[],default);
            Assert.Equal("Passed",outcome.Status);
            var duplicate = insert with {Version="0003"};
            await Assert.ThrowsAsync<InvalidOperationException>(()=>NativeMigrations.RunLockedAsync(db,[create,insert,duplicate],["0003"],"Up","tester",default,observer));
            Assert.Equal(StepStates.Failed,(await NativeMigrations.ReadReceiptAsync(db,completed.Last().Id,default))!.State);
            await NativeMigrations.RunLockedAsync(db,[create,insert],["0001","0002"],"Down","tester",default,observer);
            Assert.Empty(await NativeMigrations.HistoryAsync(db,default));
        }
        finally { await admin.ExecuteAsync("DROP DATABASE " + name); }
    }
}
