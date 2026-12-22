using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

// Uses only disposable databases with unique names, never the configured catalog.
public sealed class MigrationIntegritySqlTests
{
    [SqlServerTheory]
    [Trait("Qualification", "SqlServer")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedValidationBlocksSqlOrPromotionAndRetainsCommittedChangesForReview(bool post)
    {
        await using var database=await Database.CreateAsync(Configured);using var factory=new TestAppDb();using var folder=new TempFolder();
        var crypto=TestAppDb.NewCrypto();var configuration=new ConfigurationBuilder().Build();
        var target=new SqlDeploy.Api.Models.Target {EncryptedConnectionString=crypto.Encrypt(database.ConnectionString)};
        folder.Write("0001_gated.sql","-- +migrate Up\nCREATE TABLE dbo.GatedChange(Id int);\n-- +migrate Down\nDROP TABLE dbo.GatedChange;");
        await using var db=factory.CreateDbContext();db.Targets.Add(target);await db.SaveChangesAsync();
        var release=await ReleaseService.FreezeAsync(db,new(),folder.Migrations,new("Gated",Assertions:[new("must-pass",post?"Post":"Pre","SELECT 0","Scalar","Int","Equal","1")]));await db.SaveChangesAsync();
        var frozen=await new DeploymentPlanner(crypto).FreezeAsync(db,release,new(release.Id,DeployMode.Apply,[target.Id]),[]);await db.SaveChangesAsync();
        var pipeline=new SqlDeploy.Api.Models.DeploymentPipeline();
        var deployment=new SqlDeploy.Api.Models.Deployment {PlanId=frozen.Id,ReleaseId=release.Id,PipelineId=pipeline.Id,StageIndex=0,TargetIds=[target.Id],Mode=DeployMode.Apply};
        var next=new SqlDeploy.Api.Models.Deployment {PipelineId=pipeline.Id,StageIndex=1,Status=SqlDeploy.Api.Models.DeploymentStatuses.Blocked};
        db.AddRange(pipeline,deployment,next);await db.SaveChangesAsync();
        var service=new DeploymentService(Runner(),new(),null!,crypto,new(factory,configuration),new(),factory,new TestWebEnvironment(folder.Path),configuration);
        await service.RunAsync(deployment.Id,DeployMode.Apply,[],null,"tester",[target],new MigrationParser().Load(folder.Migrations),plan:DeploymentPlanner.Read(frozen));
        db.ChangeTracker.Clear();
        Assert.Equal(post?SqlDeploy.Api.Models.DeploymentStatuses.PartiallyApplied:SqlDeploy.Api.Models.DeploymentStatuses.Failed,(await db.Deployments.FindAsync(deployment.Id))!.Status);
        Assert.Equal(SqlDeploy.Api.Models.DeploymentStatuses.Cancelled,(await db.Deployments.FindAsync(next.Id))!.Status);
        Assert.Equal("Failed",(await db.ValidationEvidence.SingleAsync()).Status);
        Assert.Equal(post?1:0,await database.ScalarAsync("SELECT COUNT(*) FROM sys.tables WHERE name='GatedChange'"));
        Assert.DoesNotContain(await db.DeploymentSteps.ToListAsync(),s=>s.Direction=="Down");
    }

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task AssertionsDistinguishSqlErrorsTimeoutAndCancellation()
    {
        await using var database=await Database.CreateAsync(Configured);await database.ExecuteAsync("CREATE TABLE dbo.LockedCheck(Id int); INSERT dbo.LockedCheck VALUES(1);");
        await using var connection=new SqlConnection(database.ConnectionString);await connection.OpenAsync();
        var assertion=new SqlDeploy.Api.Models.ReleaseAssertion("error","Pre","SELECT CAST('not an integer' AS int)","Scalar","Int",Expected:"1");
        Assert.Equal("SqlError",(await ValidationGateService.EvaluateSqlAsync(connection,null,assertion,[],default)).Status);
        await using var holder=new SqlConnection(database.ConnectionString);await holder.OpenAsync();await using var transaction=(SqlTransaction)await holder.BeginTransactionAsync();
        await using(var command=new SqlCommand("UPDATE dbo.LockedCheck WITH (TABLOCKX) SET Id=2",holder,transaction))await command.ExecuteNonQueryAsync();
        assertion=assertion with {Sql="SELECT Id FROM dbo.LockedCheck WITH (READCOMMITTEDLOCK)",TimeoutSeconds=1};
        Assert.Equal("Timeout",(await ValidationGateService.EvaluateSqlAsync(connection,null,assertion,[],default)).Status);
        using var cancelled=new CancellationTokenSource();cancelled.Cancel();Assert.Equal("Cancelled",(await ValidationGateService.EvaluateSqlAsync(connection,null,assertion,[],cancelled.Token)).Status);
        await transaction.RollbackAsync();
    }

    [SqlServerTheory]
    [Trait("Qualification", "SqlServer")]
    [InlineData("SELECT CAST(42 AS int)", "Scalar", "Int", "42", "Passed", false)]
    [InlineData("SELECT CAST(NULL AS int)", "Scalar", "Int", null, "Passed", false)]
    [InlineData("SELECT CAST('42' AS varchar(2))", "Scalar", "Int", "42", "UnexpectedType", false)]
    [InlineData("SELECT 1 WHERE 1=0", "Scalar", "Int", "1", "UnexpectedShape", false)]
    [InlineData("SELECT 1, 2", "Scalar", "Int", "1", "UnexpectedShape", false)]
    [InlineData("SELECT 1; SELECT 1", "Scalar", "Int", "1", "UnexpectedShape", false)]
    [InlineData("SELECT 1 WHERE 1=0", "ZeroRows", null, null, "Passed", false)]
    [InlineData("SELECT 1", "ZeroRows", null, null, "Failed", false)]
    [InlineData("SELECT REPLICATE(CAST(N'x' AS nvarchar(max)),10000)", "Scalar", "NVarChar", "x", "TruncatedEvidence", true)]
    public async Task LiveAssertionsDistinguishTypedValuesShapesAndEvidenceBounds(
        string sql, string kind, string? type, string? expected, string status, bool truncated)
    {
        await using var database = await Database.CreateAsync(Configured);
        await using var connection = new SqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        var assertion = new ReleaseAssertion("shape","Pre",sql,kind,type ?? "NVarChar",Expected:expected);
        var result = await ValidationGateService.EvaluateSqlAsync(connection,null,assertion,[],default);
        Assert.Equal(status,result.Status);
        Assert.Equal(truncated,result.Truncated);
        Assert.True(result.Evidence.Length < 300);
    }

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task ReviewedHistoryIsRecheckedUnderTheDatabaseLockAndDataValuesAreBound()
    {
        await using var database=await Database.CreateAsync(Configured);using var folder=new TempFolder();var runner=Runner();
        folder.Write("0001_first.sql","CREATE TABLE dbo.PlannedValue(Id int, Text nvarchar(4000)); INSERT dbo.PlannedValue VALUES(@Id,@Text);");
        var all=new MigrationParser().Load(folder.Migrations);
        var observer=new MigrationRunObserver(Guid.NewGuid(),(_,_,_)=>Task.FromResult(Guid.NewGuid()),(_,_,_)=>Task.CompletedTask,
            Parameters:[new("Id","Int",System.Text.Json.JsonSerializer.SerializeToElement(42)),new("Text","NVarChar",System.Text.Json.JsonSerializer.SerializeToElement("'; DROP TABLE dbo.PlannedValue;--"))]);
        await runner.RunUpAsync(database.ConnectionString,all,null,DryRunMode.None,"tester",observer:observer);
        Assert.Equal(42,await database.ScalarAsync("SELECT Id FROM dbo.PlannedValue"));
        await using var connection=new SqlConnection(database.ConnectionString);await connection.OpenAsync();
        var identity=await TargetMigrationJournal.IdentityAsync(connection,CancellationToken.None);
        var target=new SqlDeploy.Api.Models.PlanTarget(Guid.NewGuid(),identity,[],DeploymentPlanner.HistoryHash([]),[]);
        folder.Write("0002_pending.sql","CREATE TABLE dbo.MustRemainPending(Id int);");
        await Assert.ThrowsAsync<InvalidOperationException>(()=>runner.RunUpAsync(database.ConnectionString,new MigrationParser().Load(folder.Migrations),["0002"],DryRunMode.None,"tester",observer:observer with {Plan=target}));
        Assert.Equal(0,await database.ScalarAsync("SELECT COUNT(*) FROM sys.tables WHERE name='MustRemainPending'"));
    }

    private static string Configured => SqlServerQualification.Connection;
    private static MigrationRunner Runner()=>new(new SqlExecutor());

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task ConcurrentAliasesApplyOneMigrationOnlyOnce()
    {
        await using var database=await Database.CreateAsync(Configured);using var folder=new TempFolder();
        folder.Write("0001_once.sql","CREATE TABLE dbo.OnceOnly(Id int); INSERT INTO dbo.OnceOnly VALUES(1); WAITFOR DELAY '00:00:01';");
        var all=new MigrationParser().Load(folder.Migrations);
        var alias=new SqlConnectionStringBuilder(database.ConnectionString){ApplicationName="Another target alias"}.ConnectionString;
        var results=await Task.WhenAll(Runner().RunUpAsync(database.ConnectionString,all,null,DryRunMode.None,"first"),Runner().RunUpAsync(alias,all,null,DryRunMode.None,"second"));
        Assert.Equal(1,results.Sum(result=>result.Count));
        Assert.Equal(1,await database.ScalarAsync("SELECT COUNT(*) FROM dbo.OnceOnly"));
        Assert.Equal(1,await database.ScalarAsync("SELECT COUNT(*) FROM dbo.__schema_migrations"));
    }

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task HistoryInsertFailureRollsBackTheSqlOnTheSameTransaction()
    {
        await using var database=await Database.CreateAsync(Configured);using var folder=new TempFolder();var runner=Runner();
        await runner.EnsureHistoryTableAsync(database.ConnectionString);
        await database.ExecuteAsync("CREATE TRIGGER RejectHistory ON dbo.__schema_migrations AFTER INSERT AS THROW 50001, 'history insert rejected', 1;");
        folder.Write("0001_atomic.sql","CREATE TABLE dbo.AtomicChange(Id int);");
        await Assert.ThrowsAnyAsync<InvalidOperationException>(()=>runner.RunUpAsync(database.ConnectionString,new MigrationParser().Load(folder.Migrations),null,DryRunMode.None,"tester"));
        Assert.Equal(0,await database.ScalarAsync("SELECT COUNT(*) FROM sys.tables WHERE name='AtomicChange'"));
        Assert.Equal(0,await database.ScalarAsync("SELECT COUNT(*) FROM dbo.__schema_migrations"));
    }

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task ChangedAppliedHashesBlockPendingWorkBeforeAnyMigrationRuns()
    {
        await using var database=await Database.CreateAsync(Configured);using var folder=new TempFolder();var runner=Runner();var parser=new MigrationParser();
        folder.Write("0001_first.sql","CREATE TABLE dbo.FirstChange(Id int);");
        await runner.RunUpAsync(database.ConnectionString,parser.Load(folder.Migrations),null,DryRunMode.None,"tester");
        folder.Write("0001_first.sql","CREATE TABLE dbo.FirstChange(Id bigint);");folder.Write("0002_pending.sql","CREATE TABLE dbo.PendingChange(Id int);");
        var error=await Assert.ThrowsAsync<InvalidOperationException>(()=>runner.RunUpAsync(database.ConnectionString,parser.Load(folder.Migrations),null,DryRunMode.None,"tester"));
        Assert.Contains("Drift",error.Message);
        Assert.Equal(0,await database.ScalarAsync("SELECT COUNT(*) FROM sys.tables WHERE name='PendingChange'"));
    }

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task RollbackUsesRecordedVersionsInsteadOfRunningEveryDownScript()
    {
        await using var database=await Database.CreateAsync(Configured);using var folder=new TempFolder();var runner=Runner();
        for(var i=1;i<=3;i++)folder.Write($"000{i}_table.sql",$"-- +migrate Up\nCREATE TABLE dbo.Table{i}(Id int);\n-- +migrate Down\nDROP TABLE dbo.Table{i};");
        var all=new MigrationParser().Load(folder.Migrations);
        await runner.RunUpAsync(database.ConnectionString,all,["0001","0003"],DryRunMode.None,"tester");
        var attempted=new List<string>();
        await runner.RunDownToAsync(database.ConnectionString,all,"0000",DryRunMode.None,"tester",captureScript:(migration,_)=>{attempted.Add(migration.Version);return Task.CompletedTask;});
        Assert.Equal(["0003","0001"],attempted);
        Assert.Equal(0,await database.ScalarAsync("SELECT COUNT(*) FROM dbo.__schema_migrations"));
    }

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task CompileChecksAndDependentTransactionSimulationsLeaveNoHistoryObjects()
    {
        await using var database=await Database.CreateAsync(Configured);using var folder=new TempFolder();var runner=Runner();
        folder.Write("0001_first.sql","CREATE TABLE dbo.Simulated(Id int);");
        var parser=new MigrationParser();
        await runner.RunUpAsync(database.ConnectionString,parser.Load(folder.Migrations),null,DryRunMode.CompileOnly,"tester");
        Assert.Equal(0,await database.ScalarAsync("SELECT COUNT(*) FROM sys.tables WHERE name IN('Simulated','__schema_migrations')"));
        folder.Write("0002_second.sql","INSERT INTO dbo.Simulated VALUES(42);");
        await runner.RunUpAsync(database.ConnectionString,parser.Load(folder.Migrations),null,DryRunMode.TransactionSimulated,"tester");
        Assert.Equal(0,await database.ScalarAsync("SELECT COUNT(*) FROM sys.tables WHERE name IN('Simulated','__schema_migrations')"));
    }

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task TransactionControlNeedsAnExplicitModeAndExternalFailuresRequireReconciliation()
    {
        await using var database=await Database.CreateAsync(Configured);using var folder=new TempFolder();var runner=Runner();var parser=new MigrationParser();
        const string sql="-- +migrate Up\nBEGIN TRAN; CREATE TABLE dbo.ManagedTransaction(Id int); COMMIT;\n-- +migrate Down\nDROP TABLE dbo.ManagedTransaction;";
        folder.Write("0001_external.sql",sql);
        await Assert.ThrowsAsync<InvalidOperationException>(()=>runner.RunUpAsync(database.ConnectionString,parser.Load(folder.Migrations),null,DryRunMode.None,"tester"));
        Assert.Equal(0,await database.ScalarAsync("SELECT COUNT(*) FROM sys.tables WHERE name IN('ManagedTransaction','__schema_migrations')"));
        folder.Write("0001_external.sql","-- +migrate Transaction External\n"+sql);
        await Assert.ThrowsAsync<InvalidOperationException>(()=>runner.RunUpAsync(database.ConnectionString,parser.Load(folder.Migrations),null,DryRunMode.TransactionSimulated,"tester"));
        await runner.RunUpAsync(database.ConnectionString,parser.Load(folder.Migrations),null,DryRunMode.None,"tester");
        folder.Write("0002_partial.sql","-- +migrate Transaction External\nCREATE TABLE dbo.ExternalPartial(Id int);\nGO\nINSERT INTO dbo.DoesNotExist VALUES(1);");
        await Assert.ThrowsAsync<MigrationOutcomeUnknownException>(()=>runner.RunUpAsync(database.ConnectionString,parser.Load(folder.Migrations),null,DryRunMode.None,"tester"));
        Assert.Equal(1,await database.ScalarAsync("SELECT COUNT(*) FROM sys.tables WHERE name='ExternalPartial'"));
        Assert.Equal(1,await database.ScalarAsync("SELECT COUNT(*) FROM dbo.__schema_migrations"));
    }

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task DatabaseLocksHaveABoundedWaitAndDoNotRunSqlOnTimeout()
    {
        await using var database=await Database.CreateAsync(Configured);using var folder=new TempFolder();
        await using var holder=new SqlConnection(database.ConnectionString);await holder.OpenAsync();
        await using(var command=holder.CreateCommand()){command.CommandText="EXEC sys.sp_getapplock @Resource='SqlDeploy.SchemaMigrations.v1',@LockMode='Exclusive',@LockOwner='Session',@DbPrincipal='public'";await command.ExecuteNonQueryAsync();}
        folder.Write("0001_blocked.sql","CREATE TABLE dbo.MustNotRun(Id int);");
        var configuration=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{["Deployment:DatabaseLockTimeoutSeconds"]="1"}).Build();
        var runner=new MigrationRunner(new SqlExecutor(),configuration);
        var error=await Assert.ThrowsAsync<InvalidOperationException>(()=>runner.RunUpAsync(database.ConnectionString,new MigrationParser().Load(folder.Migrations),null,DryRunMode.None,"tester"));
        Assert.Contains("lock",error.Message);
        Assert.Equal(0,await database.ScalarAsync("SELECT COUNT(*) FROM sys.tables WHERE name='MustNotRun'"));
    }

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task CloneDestinationUsesTheSameDatabaseLockAsMigrations()
    {
        await using var source=await Database.CreateAsync(Configured);await using var destination=await Database.CreateAsync(Configured);
        await source.ExecuteAsync("CREATE TABLE dbo.CloneSource(Id int);");
        await using var holder=new SqlConnection(destination.ConnectionString);await holder.OpenAsync();
        await using var lease=await DatabaseWriteLock.AcquireAsync(holder,1,CancellationToken.None);
        var configuration=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{["Deployment:DatabaseLockTimeoutSeconds"]="1"}).Build();
        var clone=new DatabaseCloneService(new SchemaCompareService(),configuration);
        var error=await Assert.ThrowsAsync<InvalidOperationException>(()=>clone.CloneAsync(source.ConnectionString,destination.ConnectionString));
        Assert.Contains("lock",error.Message);
        Assert.Equal(0,await destination.ScalarAsync("SELECT COUNT(*) FROM sys.tables WHERE name='CloneSource'"));
    }

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task CompensationCannotRemoveAMigrationThatLaterChangesMayDependOn()
    {
        await using var database=await Database.CreateAsync(Configured);using var folder=new TempFolder();var runner=Runner();
        folder.Write("0001_first.sql","-- +migrate Up\nCREATE TABLE dbo.FirstChange(Id int);\n-- +migrate Down\nDROP TABLE dbo.FirstChange;");
        folder.Write("0002_later.sql","-- +migrate Up\nALTER TABLE dbo.FirstChange ADD Later int;\n-- +migrate Down\nALTER TABLE dbo.FirstChange DROP COLUMN Later;");
        var all=new MigrationParser().Load(folder.Migrations);
        var first=await runner.RunUpAsync(database.ConnectionString,all,["0001"],DryRunMode.None,"first");
        await runner.RunUpAsync(database.ConnectionString,all,["0002"],DryRunMode.None,"later");
        var error=await Assert.ThrowsAsync<InvalidOperationException>(()=>runner.RollbackAppliedAsync(database.ConnectionString,all,first));
        Assert.Contains("Other migrations",error.Message);
        Assert.Equal(2,await database.ScalarAsync("SELECT COUNT(*) FROM dbo.__schema_migrations"));
        Assert.Equal(1,await database.ScalarAsync("SELECT COUNT(*) FROM sys.columns WHERE object_id=OBJECT_ID('dbo.FirstChange') AND name='Later'"));
    }

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task VerifierDoesNotClaimCleanupWhenAnExternalCommitIsUncertain()
    {
        await using var database=await Database.CreateAsync(Configured);using var folder=new TempFolder();
        folder.Write("0001_partial.sql","-- +migrate Transaction External\n-- +migrate Up\nCREATE TABLE dbo.UncertainEffects(Id int);\nGO\nINSERT INTO dbo.MissingTable VALUES(1);\n-- +migrate Down\nDROP TABLE dbo.UncertainEffects;");
        var result=await new MigrationVerifyService(Runner()).VerifyAsync(database.ConnectionString,"Scratch",new MigrationParser().Load(folder.Migrations),["0001"],"tester");
        Assert.False(result.Passed);
        Assert.Contains(result.Steps,step=>step.Name=="Clean up" && step.Status==VerifyStatuses.Skipped && step.Detail!.Contains("uncertain"));
        Assert.Equal(1,await database.ScalarAsync("SELECT COUNT(*) FROM sys.tables WHERE name='UncertainEffects'"));
    }

    internal sealed class Database(string master,string name,string connectionString) : IAsyncDisposable
    {
        public string ConnectionString=>connectionString;
        public static async Task<Database> CreateAsync(string configured)
        {
            var name="SqlDeploy_IntegrityTests_"+Guid.NewGuid().ToString("N");
            var builder=new SqlConnectionStringBuilder(configured){InitialCatalog="master",Pooling=false};var master=builder.ConnectionString;
            await using(var connection=new SqlConnection(master)){await connection.OpenAsync();await using var create=new SqlCommand($"CREATE DATABASE [{name}]",connection);await create.ExecuteNonQueryAsync();}
            builder.InitialCatalog=name;return new Database(master,name,builder.ConnectionString);
        }
        public async Task ExecuteAsync(string sql){await using var connection=new SqlConnection(connectionString);await connection.OpenAsync();await using var command=new SqlCommand(sql,connection);await command.ExecuteNonQueryAsync();}
        public async Task<int> ScalarAsync(string sql){await using var connection=new SqlConnection(connectionString);await connection.OpenAsync();await using var command=new SqlCommand(sql,connection);return Convert.ToInt32(await command.ExecuteScalarAsync());}
        public async ValueTask DisposeAsync(){await using var connection=new SqlConnection(master);await connection.OpenAsync();await using var drop=new SqlCommand($"IF DB_ID(N'{name}') IS NOT NULL BEGIN ALTER DATABASE [{name}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{name}]; END;",connection);await drop.ExecuteNonQueryAsync();}
    }
}
