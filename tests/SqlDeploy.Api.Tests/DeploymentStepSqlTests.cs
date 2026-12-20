using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SqlDeploy.Api.Controllers;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Services;
using Xunit;
using SqlDatabase=SqlDeploy.Api.Tests.MigrationIntegritySqlTests.Database;

namespace SqlDeploy.Api.Tests;

public sealed class DeploymentStepSqlTests
{
    private static string Configured => SqlServerQualification.Connection;

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task ACommitWhoseClientLosesItsResponseIsRecoveredFromTheSqlReceiptBeforeAnyRetry()
    {
        await using var target=await SqlDatabase.CreateAsync(Configured);using var fixture=new Fixture(target.ConnectionString);
        fixture.Write("0001_receipt.sql","CREATE TABLE dbo.CommitOnce(Id int); INSERT INTO dbo.CommitOnce VALUES(1);");
        var attempt=(await fixture.Store.ClaimAsync("test",DateTime.UtcNow))!;
        var observer=new DeploymentStepJournal(fixture.Store).Observe(fixture.Deployment.Id,attempt.Id,fixture.Targets[0]);
        var lost=observer with {Finish=(id,state,message)=>state==StepStates.Committed?Task.FromException(new IOException("Lost completion response")):observer.Finish(id,state,message)};
        await Assert.ThrowsAsync<MigrationOutcomeUnknownException>(()=>fixture.Runner.RunUpAsync(target.ConnectionString,fixture.Migrations(),null,DryRunMode.None,"Requester",observer:lost));
        await fixture.Store.FailAsync(attempt.Id,"test","interrupted",true);
        await using(var blocked=fixture.Scoped())await Assert.ThrowsAsync<InvalidOperationException>(()=>blocked.BindProfilesAsync([fixture.Targets[0].Id]));
        Assert.Equal(1,await target.ScalarAsync("SELECT COUNT(*) FROM dbo.CommitOnce"));
        Assert.Equal(1,await target.ScalarAsync("SELECT COUNT(*) FROM dbo.__schema_migration_steps WHERE state='Committed'"));
        await using(var review=fixture.Scoped())Assert.IsType<OkObjectResult>(await fixture.Recovery(review).Reconcile(fixture.Deployment.Id,new("Verified database commit receipt."),default));
        await using(var verify=fixture.Scoped()){
            Assert.Equal(StepStates.Committed,Assert.Single(await verify.DeploymentSteps.ToListAsync()).State);
            var deployment=(await verify.Deployments.FindAsync(fixture.Deployment.Id))!;
            Assert.Equal(DeploymentStatuses.PartiallyApplied,deployment.Status);Assert.NotNull(deployment.ReconciledAtUtc);
            Assert.Single(await verify.BindProfilesAsync([fixture.Targets[0].Id]));
        }
        Assert.Empty(await fixture.Runner.RunUpAsync(target.ConnectionString,fixture.Migrations(),null,DryRunMode.None,"New reviewed request"));
        Assert.Equal(1,await target.ScalarAsync("SELECT COUNT(*) FROM dbo.CommitOnce"));
    }

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task AnUncertainExternalStepBlocksDatabaseAliasesUntilAnAuditedManualReview()
    {
        await using var target=await SqlDatabase.CreateAsync(Configured);using var fixture=new Fixture(target.ConnectionString);
        fixture.Write("0001_external.sql","-- +migrate Transaction External\nCREATE TABLE dbo.ExternalEffects(Id int);\nGO\nINSERT INTO dbo.MissingTable VALUES(1);");
        var attempt=(await fixture.Store.ClaimAsync("test",DateTime.UtcNow))!;
        var observer=new DeploymentStepJournal(fixture.Store).Observe(fixture.Deployment.Id,attempt.Id,fixture.Targets[0]);
        await Assert.ThrowsAsync<MigrationOutcomeUnknownException>(()=>fixture.Runner.RunUpAsync(target.ConnectionString,fixture.Migrations(),null,DryRunMode.None,"Requester",observer:observer));
        await fixture.Store.FailAsync(attempt.Id,"test","interrupted",true);
        var alias=new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(target.ConnectionString){ApplicationName="Different workspace alias"}.ConnectionString;
        var blocked=await Assert.ThrowsAsync<InvalidOperationException>(()=>new MigrationRunner(new SqlExecutor()).RunUpAsync(alias,[],null,DryRunMode.None,"Other user"));
        Assert.Contains("unresolved",blocked.Message);
        await using(var review=fixture.Scoped())Assert.IsType<ConflictObjectResult>(await fixture.Recovery(review).Reconcile(fixture.Deployment.Id,new("Need to inspect effects."),default));
        Assert.Equal(1,await target.ScalarAsync("SELECT COUNT(*) FROM dbo.__schema_migration_steps WHERE state='Running'"));
        // The reviewer restores this disposable test database before acknowledging.
        await target.ExecuteAsync("DROP TABLE dbo.ExternalEffects;");
        await using(var review=fixture.Scoped())Assert.IsType<OkObjectResult>(await fixture.Recovery(review).Reconcile(fixture.Deployment.Id,new("Inspected effects, removed the partial table, and verified migration history.",true),default));
        Assert.Equal(1,await target.ScalarAsync("SELECT COUNT(*) FROM dbo.__schema_migration_steps WHERE state='Reviewed'"));
        Assert.Empty(await fixture.Runner.RunUpAsync(alias,[],null,DryRunMode.None,"Other user"));
        await using var verify=fixture.Scoped();
        Assert.Equal(StepStates.Reviewed,Assert.Single(await verify.DeploymentSteps.ToListAsync()).State);
        Assert.Contains(await verify.AuditEvents.ToListAsync(),entry=>entry.Action=="ReconcileExecution");
    }

    [SqlServerTheory]
    [Trait("Qualification", "SqlServer")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EarlierStepsOnAFailedTargetStayJournaledAndOnlyUnscopedRunsCompensate(bool reviewed)
    {
        await using var target=await SqlDatabase.CreateAsync(Configured);using var fixture=new Fixture(reviewed,target.ConnectionString);
        fixture.Write("0001_first.sql","-- +migrate Up\nCREATE TABLE dbo.EarlierStep(Id int);\n-- +migrate Down\nDROP TABLE dbo.EarlierStep;");
        fixture.Write("0002_fail.sql","-- +migrate Up\nRAISERROR('stop second step',16,1);\n-- +migrate Down\nSELECT 1;");
        await fixture.ExecuteAsync();
        await using var verify=fixture.Scoped();
        Assert.Equal(reviewed ? DeploymentStatuses.PartiallyApplied : DeploymentStatuses.RolledBack,(await verify.Deployments.FindAsync(fixture.Deployment.Id))!.Status);
        var steps=await verify.DeploymentSteps.ToListAsync();
        Assert.Contains(steps,s=>s.Version=="0001"&&s.Direction=="Up"&&s.State==StepStates.Committed);
        Assert.Contains(steps,s=>s.Version=="0002"&&s.State==StepStates.Failed);
        if (reviewed) Assert.DoesNotContain(steps, step => step.Direction == "Down");
        else Assert.Contains(steps,s=>s.Version=="0001"&&s.Direction=="Down"&&s.State==StepStates.Committed);
        Assert.Equal(reviewed ? 2 : 3,await verify.DeploymentScripts.CountAsync(script=>script.StepId!=null));
        Assert.Equal(reviewed ? 1 : 0,await target.ScalarAsync("SELECT COUNT(*) FROM dbo.__schema_migrations"));
        Assert.Equal(reviewed ? 1 : 0,await target.ScalarAsync("SELECT COUNT(*) FROM sys.tables WHERE name='EarlierStep'"));
    }

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task MissingRecoverySqlReportsPartialApplicationInsteadOfClaimingRollback()
    {
        await using var target=await SqlDatabase.CreateAsync(Configured);using var fixture=new Fixture(false,target.ConnectionString);
        fixture.Write("0001_oneway.sql","CREATE TABLE dbo.OneWayStep(Id int);");
        fixture.Write("0002_fail.sql","RAISERROR('stop second step',16,1);");
        await fixture.ExecuteAsync();await using var verify=fixture.Scoped();
        Assert.Equal(DeploymentStatuses.PartiallyApplied,(await verify.Deployments.FindAsync(fixture.Deployment.Id))!.Status);
        Assert.Equal(1,await target.ScalarAsync("SELECT COUNT(*) FROM dbo.__schema_migrations"));
        Assert.DoesNotContain(await verify.DeploymentSteps.ToListAsync(),step=>step.Direction=="Down");
    }

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task ASuccessfulCompensationElsewhereCannotHideAnotherTargetsRollbackFailure()
    {
        await using var first=await SqlDatabase.CreateAsync(Configured);await using var second=await SqlDatabase.CreateAsync(Configured);
        using var fixture=new Fixture(false,first.ConnectionString,second.ConnectionString);
        var failName=new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(second.ConnectionString).InitialCatalog;
        fixture.Write("0001_first.sql",$"-- +migrate Up\nCREATE TABLE dbo.FirstStep(Id int);\n-- +migrate Down\nIF DB_NAME()=N'{failName}' RAISERROR('cannot compensate here',16,1); ELSE DROP TABLE dbo.FirstStep;");
        fixture.Write("0002_second.sql",$"-- +migrate Up\nIF DB_NAME()=N'{failName}' RAISERROR('fail second target',16,1); ELSE SELECT 1;\n-- +migrate Down\nSELECT 1;");
        await fixture.ExecuteAsync();await using var verify=fixture.Scoped();
        Assert.Equal(DeploymentStatuses.RollbackFailed,(await verify.Deployments.FindAsync(fixture.Deployment.Id))!.Status);
        Assert.Equal(0,await first.ScalarAsync("SELECT COUNT(*) FROM dbo.__schema_migrations"));
        Assert.Equal(1,await second.ScalarAsync("SELECT COUNT(*) FROM dbo.__schema_migrations"));
    }

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task ReceiptHashMismatchCannotBeAcknowledgedAsAnOrdinaryManualReview()
    {
        await using var target=await SqlDatabase.CreateAsync(Configured);using var fixture=new Fixture(target.ConnectionString);
        fixture.Write("0001_receipt.sql","CREATE TABLE dbo.ProvenCommit(Id int);");
        var attempt=(await fixture.Store.ClaimAsync("test",DateTime.UtcNow))!;
        var observer=new DeploymentStepJournal(fixture.Store).Observe(fixture.Deployment.Id,attempt.Id,fixture.Targets[0]);
        var lost=observer with {Finish=(id,state,message)=>state==StepStates.Committed?Task.FromException(new IOException("Lost response")):observer.Finish(id,state,message)};
        await Assert.ThrowsAsync<MigrationOutcomeUnknownException>(()=>fixture.Runner.RunUpAsync(target.ConnectionString,fixture.Migrations(),null,DryRunMode.None,"Requester",observer:lost));
        await fixture.Store.FailAsync(attempt.Id,"test","interrupted",true);
        await target.ExecuteAsync("UPDATE dbo.__schema_migration_steps SET script_hash=0x00;");
        await using var review=fixture.Scoped();
        Assert.IsType<ConflictObjectResult>(await fixture.Recovery(review).Reconcile(fixture.Deployment.Id,new("Review cannot override a receipt hash mismatch.",true),default));
        Assert.Null((await review.Deployments.FindAsync(fixture.Deployment.Id))!.ReconciledAtUtc);
    }

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task SimulatedJournalStepsNeverClaimACommitOrLeaveASqlSideReceipt()
    {
        await using var target=await SqlDatabase.CreateAsync(Configured);using var fixture=new Fixture(target.ConnectionString);
        fixture.Write("0001_simulate.sql","CREATE TABLE dbo.SimulatedStep(Id int);");
        var attempt=(await fixture.Store.ClaimAsync("test",DateTime.UtcNow))!;
        var observer=new DeploymentStepJournal(fixture.Store).Observe(fixture.Deployment.Id,attempt.Id,fixture.Targets[0]);
        await fixture.Runner.RunUpAsync(target.ConnectionString,fixture.Migrations(),null,DryRunMode.TransactionSimulated,"Requester",observer:observer);
        await using var verify=fixture.Scoped();
        Assert.Equal(StepStates.Simulated,Assert.Single(await verify.DeploymentSteps.ToListAsync()).State);
        Assert.Equal(0,await target.ScalarAsync("SELECT COUNT(*) FROM sys.tables WHERE name IN('SimulatedStep','__schema_migration_steps','__schema_migrations')"));
    }

    [SqlServerFact]
    [Trait("Qualification", "SqlServer")]
    public async Task AHistoricalReceiptDoesNotSilentlyApproveChangedCurrentMigrationHistory()
    {
        await using var target=await SqlDatabase.CreateAsync(Configured);using var fixture=new Fixture(target.ConnectionString);
        fixture.Write("0001_receipt.sql","CREATE TABLE dbo.HistoryMismatch(Id int);");
        var attempt=(await fixture.Store.ClaimAsync("test",DateTime.UtcNow))!;
        var observer=new DeploymentStepJournal(fixture.Store).Observe(fixture.Deployment.Id,attempt.Id,fixture.Targets[0]);
        var lost=observer with {Finish=(id,state,message)=>state==StepStates.Committed?Task.FromException(new IOException("Lost response")):observer.Finish(id,state,message)};
        await Assert.ThrowsAsync<MigrationOutcomeUnknownException>(()=>fixture.Runner.RunUpAsync(target.ConnectionString,fixture.Migrations(),null,DryRunMode.None,"Requester",observer:lost));
        await fixture.Store.FailAsync(attempt.Id,"test","interrupted",true);
        await target.ExecuteAsync("DELETE FROM dbo.__schema_migrations WHERE version='0001';");
        await using var review=fixture.Scoped();
        Assert.IsType<ConflictObjectResult>(await fixture.Recovery(review).Reconcile(fixture.Deployment.Id,new("A historical receipt alone does not prove the current history is intact."),default));
        Assert.Null((await review.Deployments.FindAsync(fixture.Deployment.Id))!.ReconciledAtUtc);
    }

    [SqlServerTheory]
    [Trait("Qualification", "SqlServer")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApprovedWorkerExecutesFrozenSqlAfterDraftChangesOrDeletion(bool delete)
    {
        await using var first = await SqlDatabase.CreateAsync(Configured);
        await using var second = await SqlDatabase.CreateAsync(Configured);
        using var fixture = new Fixture(first.ConnectionString, second.ConnectionString);
        const string filename = "0001_immutable.sql";
        const string approved = "CREATE TABLE dbo.ApprovedOnly(Id int); INSERT dbo.ApprovedOnly VALUES(42);";
        fixture.Write(filename, approved);
        await fixture.ExecuteAsync(() =>
        {
            if (delete) fixture.DeleteDraft(filename);
            else fixture.Write(filename,"CREATE TABLE dbo.ChangedDraft(Id int);");
        });
        foreach (var target in new[]{first,second})
        {
            Assert.Equal(42,await target.ScalarAsync("SELECT Id FROM dbo.ApprovedOnly"));
            Assert.Equal(0,await target.ScalarAsync("SELECT COUNT(*) FROM sys.tables WHERE name='ChangedDraft'"));
            Assert.Equal(1,await target.ScalarAsync("SELECT COUNT(*) FROM dbo.__schema_migrations WHERE version='0001'"));
        }
        await using var verify=fixture.Scoped();
        var saved=await verify.Deployments.SingleAsync();
        Assert.Equal(DeploymentStatuses.Succeeded,saved.Status);
        Assert.NotNull(saved.ReleaseId);
        Assert.NotNull(saved.PlanId);
        Assert.Equal(2,await verify.DeploymentSteps.CountAsync(s=>s.State==StepStates.Committed));
        Assert.All(await verify.DeploymentScripts.Where(s=>s.StepId!=null).ToListAsync(),script=>Assert.DoesNotContain("ChangedDraft",script.Sql));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly TempFolder folder=new();private readonly FileDatabase app=new();
        private readonly CryptoService crypto=TestAppDb.NewCrypto();
        private readonly IConfiguration configuration=new ConfigurationBuilder().Build();
        private readonly Guid actor=Guid.NewGuid();
        public string? Scope {get;}
        public Target[] Targets {get;}
        public Deployment Deployment {get;}
        public DeploymentWorkStore Store {get;}
        public MigrationRunner Runner {get;}=new(new SqlExecutor());
        private string MigrationsPath=>AppDbContext.WorkspaceMigrationPath(folder.Path, Scope);
        public Fixture(params string[] connections) : this(true, connections) { }
        public Fixture(bool scoped, params string[] connections)
        {
            var project = new Project { Name = "Journal tests" };
            Scope = scoped ? "project:" + project.Id : null;
            Targets = connections.Select((connection, i) => new Target
            {
                WorkspaceId = Scope, Name = "Target " + (i + 1), EncryptedConnectionString = scoped ? "" : crypto.Encrypt(connection)
            }).ToArray();
            Deployment = new Deployment
            {
                WorkspaceId = Scope, ActorUserId = scoped ? actor : null, Mode = DeployMode.Apply, Status = DeploymentStatuses.Queued,
                RequestedBy = "Requester", ApprovedBy = "Reviewer", TargetIds = Targets.Select(t => t.Id).ToArray()
            };
            using var db = app.CreateDbContext();
            if (scoped)
            {
                var profiles = Targets.Select((target, i) => new ConnectionProfile
                {
                    WorkspaceId = Scope, TargetId = target.Id, OwnerUserId = actor, EncryptedSecret = crypto.Encrypt(connections[i]), AllowBackgroundUse = true
                }).ToArray();
                Deployment.ProfileBindingsJson = JsonSerializer.Serialize(Targets.Select((target, i) => new ProfileBinding(target.Id, profiles[i].Id, profiles[i].Revision, target.Revision)));
                db.AddRange(project, new AppUser { Id = actor, IdentityKey = "test:requester", DisplayName = "Requester" },
                    new ProjectMembership { ProjectId = project.Id, UserId = actor, Permissions = WorkspacePermission.All });
                db.AddRange(profiles);
            }
            db.Add(Deployment);
            db.AddRange(Targets);
            db.SaveChanges();
            Store = new DeploymentWorkStore(app, configuration);
        }
        public void Write(string name,string sql){Directory.CreateDirectory(MigrationsPath);File.WriteAllText(Path.Combine(MigrationsPath,name),sql);}
        public void DeleteDraft(string name)=>File.Delete(Path.Combine(MigrationsPath,name));
        public IReadOnlyList<Migration> Migrations()=>new MigrationParser().Load(MigrationsPath);
        public AppDbContext Scoped(){var db=app.CreateDbContext();if(Scope is not null)db.UseWorkspace(Scope,actor);return db;}
        public DeploymentRecoveryController Recovery(AppDbContext db)=>new(db,crypto,app){ControllerContext=new ControllerContext {HttpContext=new DefaultHttpContext {User=new ClaimsPrincipal(new ClaimsIdentity([new(ClaimTypes.Name,"Requester")],"Test"))}}};
        public async Task ExecuteAsync(Action? afterApproval = null){
            if (Scope is not null)
            {
                await using var db = Scoped();
                var deployment = await db.Deployments.SingleAsync(item => item.Id == Deployment.Id);
                var release = await ReleaseService.FreezeAsync(db, new MigrationParser(), MigrationsPath, new("Journal tests"));
                await db.SaveChangesAsync();
                var bindings = JsonSerializer.Deserialize<ProfileBinding[]>(deployment.ProfileBindingsJson)!;
                var plan = await new DeploymentPlanner(crypto).FreezeAsync(db, release, new(release.Id, deployment.Mode, deployment.TargetIds), bindings);
                var reviewed = DeploymentPlanner.Read(plan);
                deployment.ReleaseId = release.Id;
                deployment.ReleaseSha256 = release.Sha256;
                deployment.PlanId = plan.Id;
                deployment.PlanSha256 = plan.Sha256;
                deployment.Versions = reviewed.Versions;

                var reviewer = new AppUser { IdentityKey = "test:reviewer", DisplayName = "Reviewer" };
                var now = DateTime.UtcNow;
                deployment.ApprovedAt = now;
                db.AddRange(reviewer,
                    new ProjectMembership { ProjectId = Guid.Parse(Scope["project:".Length..]), UserId = reviewer.Id, Permissions = WorkspacePermission.All },
                    new DeploymentApproval
                    {
                        DeploymentId = deployment.Id,
                        UserId = reviewer.Id,
                        UserName = reviewer.DisplayName,
                        PlanSha256 = plan.Sha256,
                        PolicyVersion = reviewed.PolicyVersion,
                        EnvironmentsJson = JsonSerializer.Serialize(reviewed.Policies!.Select(policy => policy.Environment)),
                        ApprovedAtUtc = now,
                        ExpiresAtUtc = now.AddHours(1)
                    });
                await db.SaveChangesAsync();
            }
            afterApproval?.Invoke();
            var attempt=(await Store.ClaimAsync("test",DateTime.UtcNow))!;
            var service=new DeploymentService(Runner,new MigrationParser(),null!,crypto,Store,new DeploymentWorkSignal(),app,new TestWebEnvironment(folder.Path),configuration);
            await service.ExecuteAttemptAsync(attempt,default);await Store.CompleteAsync(attempt.Id,"test");
        }
        public void Dispose(){app.Dispose();folder.Dispose();}
    }

    private sealed class FileDatabase : IDbContextFactory<AppDbContext>,IDisposable
    {
        private readonly TempFolder folder=new();private readonly DbContextOptions<AppDbContext> options;
        public FileDatabase(){options=new DbContextOptionsBuilder<AppDbContext>().UseSqlite("Data Source="+Path.Combine(folder.Path,"metadata.db")+";Pooling=False").Options;using var db=CreateDbContext();db.Database.EnsureCreated();}
        public AppDbContext CreateDbContext()=>new(options);
        public void Dispose()=>folder.Dispose();
    }
}
