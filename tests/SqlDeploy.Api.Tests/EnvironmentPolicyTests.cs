using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SqlDeploy.Api.Controllers;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class EnvironmentPolicyTests
{
    [Fact]
    public async Task PolicyEditingRequiresProjectAdministrationAndAnUnchangedRevision()
    {
        using var factory=new TestAppDb();var actor=Guid.NewGuid();var scope="project:"+Guid.NewGuid();
        await using(var viewer=factory.CreateDbContext()){viewer.UseWorkspace(scope,actor,WorkspacePermission.View);Assert.IsType<ForbidResult>(await new EnvironmentPoliciesController(viewer).Save(new("prod",new())));}
        await using(var db=factory.CreateDbContext()) {
            db.UseWorkspace(scope,actor);var controller=new EnvironmentPoliciesController(db);
            Assert.IsType<OkObjectResult>(await controller.Save(new(" PROD ",new(ApprovalsRequired:2))));
            var policy=await db.EnvironmentPolicies.SingleAsync();Assert.Equal("prod",policy.Environment);Assert.Equal(scope,policy.WorkspaceId);
            Assert.IsType<ConflictObjectResult>(await controller.Save(new("prod",new(),"stale")));
            Assert.IsType<OkObjectResult>(await controller.Save(new("prod",new(ApprovalsRequired:3),policy.Revision)));
            Assert.Equal(3,EnvironmentPolicies.Read(policy).ApprovalsRequired);Assert.Equal(2,await db.AuditEvents.CountAsync(a=>a.Action=="SetEnvironmentPolicy"));
        }
        await using var other=factory.CreateDbContext();other.UseWorkspace("project:"+Guid.NewGuid(),actor);Assert.Empty(await other.EnvironmentPolicies.ToListAsync());
    }
    private static ClaimsPrincipal Principal(string name,params string[] groups)=>new(new ClaimsIdentity(new[]{new Claim(ClaimTypes.Name,name)}.Concat(groups.Select(g=>new Claim(ClaimTypes.Role,g))),"Test"));
    private static EnvironmentPolicy Policy(string environment,PolicyRules rules)
    {var json=JsonSerializer.Serialize(rules);return new(){Environment=environment,ContentJson=json,Revision=ReleaseService.Hash(json)};}

    [Fact]
    public void TimeBoundariesExceptionsAndEligibleGroupsAreExplicit()
    {
        var now=DateTimeOffset.UtcNow;var release=Guid.NewGuid();
        var rules=new PolicyRules(ApproverGroups:["Windows-Release"],IndependentApprover:true,MaintenanceWindows:[new(now,now.AddHours(1))],Freezes:[new(now.AddMinutes(10),now.AddMinutes(20))]);
        var policy=new PlanPolicy("prod","revision",rules);
        EnvironmentPolicies.CheckTime([policy],now);
        Assert.Throws<InvalidOperationException>(()=>EnvironmentPolicies.CheckTime([policy],now.AddHours(1)));
        Assert.Throws<InvalidOperationException>(()=>EnvironmentPolicies.CheckTime([policy],now.AddMinutes(10)));
        var exception=new PolicyException("incident",release,now.AddHours(2),"Restore service",["Window","Freeze"]);
        EnvironmentPolicies.CheckTime([policy with {Exception=exception}],now.AddHours(1));
        Assert.Throws<InvalidOperationException>(()=>EnvironmentPolicies.CheckTime([policy with {Exception=exception}],now.AddHours(2)));
        var sidPrincipal=new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.GroupSid,"S-1-5-32-544")],"Test"));
        Assert.Equal(new[]{"prod"},EnvironmentPolicies.CheckApprover([policy with {Rules=rules with {ApproverGroups=["S-1-5-32-544"],IndependentApprover=false}}],sidPrincipal,Guid.NewGuid(),Guid.NewGuid()));
        var user=Guid.NewGuid();Assert.Throws<UnauthorizedAccessException>(()=>EnvironmentPolicies.CheckApprover([policy],Principal("Requester","Windows-Release"),user,user));
        Assert.Throws<UnauthorizedAccessException>(()=>EnvironmentPolicies.CheckApprover([policy],Principal("Other"),Guid.NewGuid(),user));
        Assert.Equal(new[]{"prod"},EnvironmentPolicies.CheckApprover([policy,new("qa","revision",new(ApproverGroups:["Windows-QA"]))],Principal("Other","Windows-Release"),Guid.NewGuid(),user));
    }

    [Fact]
    public void SqlChecksAndStaticRiskCannotBeSilentlyBypassed()
    {
        var policy=new PlanPolicy("prod","revision",new(RequirePrechecks:true,RequirePostchecks:true,MaximumRisk:"NoHigh"));
        var checks=new[]{new ReleaseAssertion("pre","Pre","SELECT 1","Scalar","Int",Expected:"1"),new ReleaseAssertion("post","Post","SELECT 1 WHERE 1=0","ZeroRows")};
        Assert.Throws<InvalidOperationException>(()=>EnvironmentPolicies.CheckDefinitions([policy],[],[],DeployMode.Apply));
        Assert.Throws<InvalidOperationException>(()=>EnvironmentPolicies.CheckDefinitions([policy],checks,[],DeployMode.DryRunCompile));
        Assert.Throws<InvalidOperationException>(()=>EnvironmentPolicies.CheckDefinitions([policy with {Rules=policy.Rules with {RequiredAssertions=["critical-check"]}}],checks,[],DeployMode.Apply));
        var target=new PlanTarget(Guid.NewGuid(),new("host","db"),[],"history",[new("0001","Up","hash",[new("High","DROP_TABLE","Drops a table")])]);
        Assert.Throws<InvalidOperationException>(()=>EnvironmentPolicies.CheckDefinitions([policy],checks,[target],DeployMode.Apply));
        var exception=new PolicyException("risk",Guid.NewGuid(),DateTimeOffset.UtcNow.AddHours(1),"Reviewed data cleanup",["Risk"]);
        EnvironmentPolicies.CheckDefinitions([policy with {Exception=exception}],checks,[target],DeployMode.Apply);
        Assert.Throws<InvalidOperationException>(()=>EnvironmentPolicies.CheckDefinitions([policy with {Exception=exception}],[],[target],DeployMode.Apply));
        EnvironmentPolicies.CheckDefinitions([policy],checks,[target with {Steps=[new("0001","Up","hash",[new("High","DROP_TABLE","(Down script) Drops a table")])]}],DeployMode.Apply);
        Assert.Throws<InvalidOperationException>(()=>EnvironmentPolicies.Validate(new(Exceptions:[exception with {Waive=["Approvals"]}])));
    }

    [Fact]
    public async Task PlanningFreezesPoliciesAndRejectsChangedRevisionsAndExpiredExceptions()
    {
        using var factory=new TestAppDb();using var folder=new TempFolder();var crypto=TestAppDb.NewCrypto();
        await using var db=factory.CreateDbContext();var user=Guid.NewGuid();db.UseWorkspace("project:"+Guid.NewGuid(),user);
        var target=new Target {Environment=" Prod "};var profile=new ConnectionProfile {TargetId=target.Id,OwnerUserId=user,AllowBackgroundUse=true,EncryptedSecret=crypto.Encrypt("Server=test")};
        var rules=new PolicyRules(ApprovalsRequired:2,RequirePrechecks:true);
        var policy=Policy("prod",rules);db.AddRange(target,profile,policy);await db.SaveChangesAsync();
        folder.Write("0001_test.sql","SELECT 1;");
        var release=await ReleaseService.FreezeAsync(db,new(),folder.Migrations,new("Checks",Assertions:[new("ready","Pre","SELECT 1","Scalar","Int",Expected:"1")]));await db.SaveChangesAsync();
        var planner=new DeploymentPlanner(crypto,(_,_)=>Task.FromResult(new PlanDatabaseState(new("host","db"),[])));
        var plan=await planner.FreezeAsync(db,release,new(release.Id,DeployMode.Apply,[target.Id]),await db.BindProfilesAsync([target.Id]));await db.SaveChangesAsync();
        var document=DeploymentPlanner.Read(plan);Assert.Equal(2,Assert.Single(document.Policies!).Rules.ApprovalsRequired);Assert.Equal(policy.Revision,document.Policies![0].Revision);
        await EnvironmentPolicies.ValidateCurrentAsync(db,document,DateTimeOffset.UtcNow,true);
        var replacement=Policy("prod",rules with {ApprovalsRequired=3});policy.ContentJson=replacement.ContentJson;policy.Revision=replacement.Revision;await db.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(()=>EnvironmentPolicies.ValidateCurrentAsync(db,document,DateTimeOffset.UtcNow,true));
        await Assert.ThrowsAsync<InvalidOperationException>(()=>EnvironmentPolicies.ValidateCurrentAsync(db,document with {Policies=null},DateTimeOffset.UtcNow,true));
        var exception=new PolicyException("window",release.Id,DateTimeOffset.UtcNow.AddHours(1),"Reviewed incident",["Window"]);
        replacement=Policy("prod",rules with {Exceptions=[exception]});policy.ContentJson=replacement.ContentJson;policy.Revision=replacement.Revision;await db.SaveChangesAsync();
        var frozen=await EnvironmentPolicies.CaptureAsync(db,[target],release.Id,DateTimeOffset.UtcNow);
        Assert.Equal("window",Assert.Single(frozen).Exception!.Id);
        Assert.Null(Assert.Single(await EnvironmentPolicies.CaptureAsync(db,[target],Guid.NewGuid(),DateTimeOffset.UtcNow)).Exception);
        await Assert.ThrowsAsync<InvalidOperationException>(()=>EnvironmentPolicies.ValidateCurrentAsync(db,document with {Policies=frozen,PolicyVersion=EnvironmentPolicies.Version(frozen)},DateTimeOffset.UtcNow.AddHours(2),true));
    }

    [Fact]
    public async Task DistinctApprovalsRemainPendingUntilQuorumAndAreRecheckedForExpiryAndRevocation()
    {
        using var factory=new TestAppDb();using var folder=new TempFolder();var crypto=TestAppDb.NewCrypto();var configuration=new ConfigurationBuilder().Build();
        var project=new Project();var requester=new AppUser {IdentityKey="requester"};var first=new AppUser {IdentityKey="first"};var second=new AppUser {IdentityKey="second"};var scope="project:"+project.Id;
        var target=new Target {Environment="prod"};var profile=new ConnectionProfile {TargetId=target.Id,OwnerUserId=requester.Id,AllowBackgroundUse=true,EncryptedSecret=crypto.Encrypt("Server=test")};
        await using(var seed=factory.CreateDbContext()){seed.AddRange(project,requester,first,second);seed.ProjectMemberships.AddRange(new(){ProjectId=project.Id,UserId=requester.Id,Permissions=WorkspacePermission.All},new(){ProjectId=project.Id,UserId=first.Id,Permissions=WorkspacePermission.View|WorkspacePermission.Approve},new(){ProjectId=project.Id,UserId=second.Id,Permissions=WorkspacePermission.View|WorkspacePermission.Approve});await seed.SaveChangesAsync();}
        Deployment deployment;
        await using(var seed=factory.CreateDbContext()) {
            seed.UseWorkspace(scope,requester.Id);seed.AddRange(target,profile,Policy("prod",new(ApprovalsRequired:2,ApprovalExpiryMinutes:60,ApproverGroups:["Releases"])));await seed.SaveChangesAsync();
            folder.Write("0001_test.sql","SELECT 1;");var release=await ReleaseService.FreezeAsync(seed,new(),folder.Migrations,new("Two approvals"));await seed.SaveChangesAsync();
            var bindings=await seed.BindProfilesAsync([target.Id]);
            var plan=await new DeploymentPlanner(crypto,(_,_)=>Task.FromResult(new PlanDatabaseState(new("host","db"),[]))).FreezeAsync(seed,release,new(release.Id,DeployMode.Apply,[target.Id]),bindings);await seed.SaveChangesAsync();
            deployment=new(){Mode=DeployMode.Apply,Status=DeploymentStatuses.PendingApproval,ActorUserId=requester.Id,RequestedBy="requester",TargetIds=[target.Id],Versions=["0001"],ReleaseId=release.Id,ReleaseSha256=release.Sha256,PlanId=plan.Id,PlanSha256=plan.Sha256,ProfileBindingsJson=JsonSerializer.Serialize(bindings)};seed.Add(deployment);await seed.SaveChangesAsync();
        }
        var service=new DeploymentService(new(new SqlExecutor()),new(),null!,crypto,new(factory,configuration),new(),factory,new TestWebEnvironment(folder.Path),configuration);
        async Task<IActionResult> Approve(AppUser user,bool group=true) {
            await using var db=factory.CreateDbContext();db.UseWorkspace(scope,user.Id,WorkspacePermission.View|WorkspacePermission.Approve);
            var controller=new DeploymentsController(db,service,new(),new TestWebEnvironment(folder.Path)){ControllerContext=new(){HttpContext=new DefaultHttpContext {User=Principal(user.IdentityKey,group?["Releases"]:[])}}};return await controller.Approve(deployment.Id);
        }
        Assert.IsType<OkObjectResult>(await Approve(first));Assert.IsType<ConflictObjectResult>(await Approve(first));
        await using(var verify=factory.CreateDbContext()){Assert.Equal(DeploymentStatuses.PendingApproval,(await verify.Deployments.FindAsync(deployment.Id))!.Status);Assert.Single(await verify.DeploymentApprovals.ToListAsync());}
        Assert.Equal(403,Assert.IsType<ObjectResult>(await Approve(second,false)).StatusCode);
        Assert.IsType<OkObjectResult>(await Approve(second));
        await using var state=factory.CreateDbContext();state.UseWorkspace(scope,requester.Id);var saved=await state.Deployments.SingleAsync();Assert.Equal(DeploymentStatuses.Queued,saved.Status);
        var document=DeploymentPlanner.Read(await state.DeploymentPlans.SingleAsync());await EnvironmentPolicies.ValidateExecutionAsync(state,saved,document,DateTimeOffset.UtcNow);
        await Assert.ThrowsAsync<InvalidOperationException>(()=>EnvironmentPolicies.ValidateExecutionAsync(state,saved,document,DateTimeOffset.UtcNow.AddHours(2)));
        state.ProjectMemberships.Remove(await state.ProjectMemberships.SingleAsync(m=>m.UserId==first.Id));await state.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(()=>EnvironmentPolicies.ValidateExecutionAsync(state,saved,document,DateTimeOffset.UtcNow));
        var record=await state.DeploymentApprovals.FirstAsync();state.DeploymentApprovals.Remove(record);await Assert.ThrowsAsync<InvalidOperationException>(()=>state.SaveChangesAsync());
    }
}
