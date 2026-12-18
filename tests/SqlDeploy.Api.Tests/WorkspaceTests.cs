using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Authorization;
using SqlDeploy.Api.Controllers;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class WorkspaceTests
{
    [Fact]
    public async Task PrivateResourcesAndDerivedHistoryAreInvisibleAcrossUsers()
    {
        using var app = new TestAppDb();
        var alice = Guid.NewGuid(); var bob = Guid.NewGuid();
        Guid targetId, deploymentId, snapshotId;
        await using (var db = app.CreateDbContext())
        {
            db.UseWorkspace("user:" + alice, alice);
            var target = new Target { Name = "Private" }; targetId = target.Id;
            var deployment = new Deployment { TargetIds = [target.Id] }; deploymentId = deployment.Id;
            var snapshot = new SchemaSnapshot { SourceTargetId = target.Id }; snapshotId = snapshot.Id;
            db.AddRange(target, deployment, snapshot, new SavedQuery { Name = "Private query", Sql = "SELECT 1" },
                new SchemaPollingTask { TargetId = target.Id }, new ConnectionProfile { TargetId = target.Id, OwnerUserId = alice });
            db.DeploymentLogs.Add(new DeploymentLog { DeploymentId = deployment.Id, Message = "private result" });
            db.DeploymentScripts.Add(new DeploymentScript { DeploymentId = deployment.Id, Sql = "private script" });
            db.DeploymentTargetStatuses.Add(new DeploymentTargetStatus { DeploymentId = deployment.Id });
            await db.SaveChangesAsync();
        }
        await using (var db = app.CreateDbContext())
        {
            db.UseWorkspace("user:" + bob, bob);
            Assert.Empty(await db.Targets.ToListAsync());
            Assert.Null(await db.Targets.FindAsync(targetId));
            Assert.Null(await db.Deployments.FindAsync(deploymentId));
            Assert.Null(await db.SchemaSnapshots.FindAsync(snapshotId));
            Assert.Empty(await db.ConnectionProfiles.ToListAsync());
            Assert.Empty(await db.SchemaPollingTasks.ToListAsync());
            Assert.Empty(await db.DeploymentLogs.ToListAsync());
            Assert.Empty(await db.DeploymentScripts.ToListAsync());
            Assert.Empty(await db.DeploymentTargetStatuses.ToListAsync());
            Assert.Empty(await db.SavedQueries.ToListAsync());
            Assert.Empty(await db.AuditEvents.ToListAsync());
        }
    }

    [Fact]
    public async Task SharedTargetDoesNotSharePersonalCredentialsAndUsesPurposeSpecificProfiles()
    {
        using var app = new TestAppDb(); var crypto = TestAppDb.NewCrypto();
        var alice = Guid.NewGuid(); var bob = Guid.NewGuid(); var project = "project:" + Guid.NewGuid();
        Guid targetId;
        await using (var db = app.CreateDbContext())
        {
            db.UseWorkspace(project, alice);
            var target = new Target { Name = "Shared" }; targetId = target.Id;
            db.AddRange(target, new ConnectionProfile { TargetId = target.Id, OwnerUserId = alice, EncryptedSecret = crypto.Encrypt("Alice secret") });
            await db.SaveChangesAsync();
        }
        await using (var db = app.CreateDbContext())
        {
            db.UseWorkspace(project, bob, WorkspacePermission.View | WorkspacePermission.Query);
            var target = await db.Targets.SingleAsync();
            Assert.Empty(await db.ConnectionProfiles.ToListAsync());
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => db.ConnectionAsync(target, crypto));
            db.ConnectionProfiles.Add(new ConnectionProfile { TargetId = targetId, OwnerUserId = bob, Purpose = "ReadOnly", EncryptedSecret = crypto.Encrypt("Bob secret") });
            await db.SaveChangesAsync();
            Assert.Equal("Bob secret", await db.ConnectionAsync(target, crypto));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => db.ConnectionAsync(target, crypto, "Write"));
        }
    }

    [Fact]
    public async Task BulkImportCannotOverwriteAnotherUsersSameNamedConnection()
    {
        using var app = new TestAppDb(); var crypto = TestAppDb.NewCrypto();
        var alice=Guid.NewGuid(); var bob=Guid.NewGuid();
        foreach (var user in new[] { alice,bob })
        {
            await using var db=app.CreateDbContext(); db.UseWorkspace("user:"+user,user);
            var controller=new TargetsBulkController(db,crypto);
            Assert.IsType<OkObjectResult>(await controller.BulkImport(JsonSerializer.Deserialize<JsonElement>("{\"SharedName\":\"Server="+user+"\"}")));
        }
        await using var verify=app.CreateDbContext();
        Assert.Equal(2,await verify.Targets.CountAsync());
        Assert.Equal(2,await verify.ConnectionProfiles.CountAsync());
        Assert.All(await verify.Targets.ToListAsync(),t=>Assert.Equal("",t.EncryptedConnectionString));
    }

    [Fact]
    public async Task ConnectionEditsRequireCurrentRevisionAndNeverReturnSecrets()
    {
        using var app=new TestAppDb(); var crypto=TestAppDb.NewCrypto(); var user=Guid.NewGuid();
        await using var db=app.CreateDbContext(); db.UseWorkspace("user:"+user,user);
        var controller=new TargetsController(db,crypto,new SqlExecutor());
        var created=Assert.IsType<TargetView>(Assert.IsType<OkObjectResult>(await controller.Create(new("Personal","Server=private;Password=secret",[]))).Value);
        Assert.Equal("********",created.ConnectionStringMasked);
        Assert.IsType<ConflictObjectResult>(await controller.Update(created.Id,new("Changed",null,[],"stale")));
        Assert.IsType<OkObjectResult>(await controller.Update(created.Id,new("Changed",null,[],created.Revision)));
        Assert.DoesNotContain("secret",JsonSerializer.Serialize(await db.AuditEvents.ToListAsync()));
    }

    [Fact]
    public async Task EditingAConnectionReadsAndChangesTheBackgroundGrantOfTheCallersOwnCredential()
    {
        using var app=new TestAppDb(); var crypto=TestAppDb.NewCrypto(); var alice=Guid.NewGuid(); var bob=Guid.NewGuid(); var project="project:"+Guid.NewGuid();
        TargetView created;
        await using (var db=app.CreateDbContext())
        {
            db.UseWorkspace(project,alice);
            var controller=new TargetsController(db,crypto,new SqlExecutor());
            created=Assert.IsType<TargetView>(Assert.IsType<OkObjectResult>(await controller.Create(new("Shared","Server=alice;Password=secret",[]))).Value);
            Assert.False(created.AllowBackgroundUse);
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.BindProfilesAsync([created.Id]));

            var enabled=Assert.IsType<TargetView>(Assert.IsType<OkObjectResult>(await controller.Update(created.Id,new("Shared",null,[],created.Revision,AllowBackgroundUse:true))).Value);
            Assert.True(enabled.AllowBackgroundUse);
            Assert.True(Assert.Single(Assert.IsAssignableFrom<IEnumerable<TargetView>>(Assert.IsType<OkObjectResult>(await controller.Get()).Value)).AllowBackgroundUse);
            Assert.Single(await db.BindProfilesAsync([created.Id]));

            var unchanged=Assert.IsType<TargetView>(Assert.IsType<OkObjectResult>(await controller.Update(created.Id,new("Renamed",null,[],enabled.Revision))).Value);
            Assert.True(unchanged.AllowBackgroundUse);
            var disabled=Assert.IsType<TargetView>(Assert.IsType<OkObjectResult>(await controller.Update(created.Id,new("Renamed",null,[],unchanged.Revision,AllowBackgroundUse:false))).Value);
            Assert.False(disabled.AllowBackgroundUse);
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.BindProfilesAsync([created.Id]));
        }
        await using (var db=app.CreateDbContext())
        {
            // Bob shares the connection but holds no credential of his own, so he can neither see nor grant Alice's setting.
            db.UseWorkspace(project,bob);
            var controller=new TargetsController(db,crypto,new SqlExecutor());
            var shared=Assert.IsType<TargetView>(Assert.IsType<OkObjectResult>(await controller.GetById(created.Id)).Value);
            Assert.Null(shared.AllowBackgroundUse);
            var denied=await controller.Update(created.Id,new("Shared",null,[],shared.Revision,AllowBackgroundUse:true));
            Assert.IsType<BadRequestObjectResult>(denied);
        }
    }

    [Fact]
    public async Task MixedTargetRequestsAreRejectedBeforeStartingAnyQueries()
    {
        using var app=new TestAppDb(); var user=Guid.NewGuid();
        await using var db=app.CreateDbContext(); db.UseWorkspace("user:"+user,user);
        var target=new Target { Name="Owned" }; db.Targets.Add(target); await db.SaveChangesAsync();
        var controller=new QueriesController(db,TestAppDb.NewCrypto(),new SqlExecutor());
        Assert.IsType<NotFoundObjectResult>(await controller.Run(new([target.Id,Guid.NewGuid()],"SELECT 1")));
    }

    [Fact]
    public async Task ExecutionRechecksMembershipAndCredentialRevision()
    {
        using var app=new TestAppDb(); var user=new AppUser { IdentityKey="test:alice" }; var project=new Project();
        var target=new Target { WorkspaceId="project:"+project.Id };
        var profile=new ConnectionProfile { WorkspaceId=target.WorkspaceId,TargetId=target.Id,OwnerUserId=user.Id,AllowBackgroundUse=true };
        await using(var db=app.CreateDbContext())
        {
            db.AddRange(user,project,target,profile,new ProjectMembership { ProjectId=project.Id,UserId=user.Id,Permissions=WorkspacePermission.All }); await db.SaveChangesAsync();
        }
        var bindings=JsonSerializer.Serialize(new[]{new ProfileBinding(target.Id,profile.Id,profile.Revision,target.Revision)});
        await using(var db=app.CreateDbContext())
        {
            await ExecutionAccess.ApplyAsync(db,target.WorkspaceId,user.Id,WorkspacePermission.Deploy);
            Assert.Single(await ExecutionAccess.TargetsAsync(db,[target.Id],bindings,true));
        }
        await using(var db=app.CreateDbContext())
        {
            await db.ConnectionProfiles.Where(p=>p.Id==profile.Id).ExecuteUpdateAsync(s=>s.SetProperty(p=>p.Revision,"rotated"));
        }
        await using(var db=app.CreateDbContext())
        {
            await ExecutionAccess.ApplyAsync(db,target.WorkspaceId,user.Id,WorkspacePermission.Deploy);
            await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>ExecutionAccess.TargetsAsync(db,[target.Id],bindings,true));
        }
        await using(var db=app.CreateDbContext()) { await db.ProjectMemberships.ExecuteDeleteAsync(); }
        await using(var db=app.CreateDbContext())
            await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>ExecutionAccess.ApplyAsync(db,target.WorkspaceId,user.Id,WorkspacePermission.Deploy));
    }

    [Fact]
    public async Task CrossWorkspaceWritesAreRejectedAndPreferencesArePerUser()
    {
        using var app=new TestAppDb(); var alice=Guid.NewGuid();var bob=Guid.NewGuid();
        await using(var db=app.CreateDbContext())
        {
            db.UserPreferences.Add(new UserPreference { UserId=alice,Key="sql",Json="{}" }); await db.SaveChangesAsync();
        }
        await using(var db=app.CreateDbContext())
        {
            db.UseWorkspace("user:"+bob,bob); Assert.Empty(await db.UserPreferences.ToListAsync());
            db.Targets.Add(new Target { WorkspaceId="user:"+alice });
            await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>db.SaveChangesAsync());
        }
    }

    [Theory]
    [InlineData("Mcp","Post","POST",WorkspacePermission.Query)]
    [InlineData("DeploymentRecovery","Reconcile","POST",WorkspacePermission.Query|WorkspacePermission.Deploy|WorkspacePermission.Approve)]
    [InlineData("DatabaseClone","Clone","POST",WorkspacePermission.Query|WorkspacePermission.Deploy)]
    [InlineData("Deployments","Approve","POST",WorkspacePermission.Approve)]
    [InlineData("TargetsBulk","BulkImport","POST",WorkspacePermission.ManageConnections)]
    public void RoleChecksProtectAllEntryPoints(string controller,string action,string method,WorkspacePermission expected)
        => Assert.Equal(expected,WorkspaceAuthorizationFilter.Required(controller,action,method));

    [Fact]
    public void IdentityMappingUsesTrustedSidBeforeDisplayName()
    {
        var principal=new ClaimsPrincipal(new ClaimsIdentity([new(ClaimTypes.Name,"DOMAIN\\renamed"),new(ClaimTypes.PrimarySid,"S-1-5-test")],"Windows"));
        Assert.Equal("sid:S-1-5-test",WorkspaceAccess.IdentityKey(principal));
    }

    [Fact]
    public async Task LiveLogRecipientsExcludeOtherUsersViewersAndRevokedOrDisabledMembers()
    {
        using var app=new TestAppDb();await using var db=app.CreateDbContext();
        var alice=new AppUser {IdentityKey="alice"};var bob=new AppUser {IdentityKey="bob"};var viewer=new AppUser {IdentityKey="viewer"};var project=new Project();
        db.AddRange(alice,bob,viewer,project,
            new ProjectMembership {UserId=alice.Id,ProjectId=project.Id,Permissions=WorkspacePermission.All},
            new ProjectMembership {UserId=bob.Id,ProjectId=project.Id,Permissions=WorkspacePermission.Query|WorkspacePermission.View},
            new ProjectMembership {UserId=viewer.Id,ProjectId=project.Id,Permissions=WorkspacePermission.View});
        await db.SaveChangesAsync();
        Assert.Equal(alice.Id,Assert.Single(await WorkspaceLogRecipients.ResolveAsync(db,"user:"+alice.Id)));
        Assert.Equal(2,(await WorkspaceLogRecipients.ResolveAsync(db,"project:"+project.Id)).Length);
        await db.ProjectMemberships.Where(m=>m.UserId==bob.Id).ExecuteDeleteAsync();
        Assert.Equal(alice.Id,Assert.Single(await WorkspaceLogRecipients.ResolveAsync(db,"project:"+project.Id)));
        alice.Disabled=true;await db.SaveChangesAsync();
        Assert.Empty(await WorkspaceLogRecipients.ResolveAsync(db,"project:"+project.Id));
        Assert.Empty(await WorkspaceLogRecipients.ResolveAsync(db,"user:"+alice.Id));
    }
}
