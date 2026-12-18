using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class ProjectGroupAccessTests
{
    [Fact]
    public async Task SlowDirectoryCallsHaveBoundedAdmissionAndFailWithoutReturningNativeErrors()
    {
        using var release=new ManualResetEventSlim();var started=0;
        var cfg=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?> { ["Authorization:DirectoryTimeoutSeconds"]="1",["Authorization:GroupCacheSeconds"]="0" }).Build();
        using var directory=new WindowsGroupDirectory(cfg,_=>{Interlocked.Increment(ref started);release.Wait(TimeSpan.FromSeconds(10));throw new InvalidOperationException("sensitive directory diagnostic");});
        try {
            var lookups=Enumerable.Range(0,8).Select(async i=>{
                var error=await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>directory.GroupsAsync(new AppUser {IdentityKey="test:"+i}));
                Assert.DoesNotContain("sensitive",error.Message);
            });
            await Task.WhenAll(lookups);Assert.InRange(Volatile.Read(ref started),1,4);
        }finally{release.Set();}
    }
    private const string ProjectGroup="S-1-5-21-111-222-333-1001",EnvironmentGroup="S-1-5-21-111-222-333-1002";
    private static EnvironmentPolicy Restricted(string scope,EnvironmentActionGrant[] grants)
    {var json=JsonSerializer.Serialize(new PolicyRules(ActionGrants:grants));return new(){WorkspaceId=scope,Environment="prod",ContentJson=json,Revision=ReleaseService.Hash(json)};}

    [Fact]
    public async Task GroupRolesCombineWithDirectRolesAndRevocationDoesNotLeaveCopiedMembership()
    {
        var directory=new MutableWindowsGroups();using var factory=new TestAppDb(directory);var user=new AppUser {DisplayName="Group user",IdentityKey="test:group"};var project=new Project();var scope="project:"+project.Id;
        directory.Memberships[user.DisplayName]=new(StringComparer.OrdinalIgnoreCase){ProjectGroup};
        await using(var seed=factory.CreateDbContext()){seed.AddRange(user,project,new ProjectMembership {ProjectId=project.Id,UserId=user.Id,Permissions=WorkspacePermission.View|WorkspacePermission.Approve},new ProjectGroupGrant {ProjectId=project.Id,GroupSid=ProjectGroup,Permissions=WorkspacePermission.View|WorkspacePermission.Query|WorkspacePermission.Deploy});await seed.SaveChangesAsync();}
        await using(var db=factory.CreateDbContext()){await ExecutionAccess.ApplyAsync(db,scope,user.Id,WorkspacePermission.Deploy);Assert.True(db.Permissions.HasFlag(WorkspacePermission.Approve|WorkspacePermission.Deploy|WorkspacePermission.Query));Assert.Equal(WorkspacePermission.View|WorkspacePermission.Approve,(await db.ProjectMemberships.SingleAsync()).Permissions);}
        directory.Memberships[user.DisplayName].Clear();
        await using(var db=factory.CreateDbContext())await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>ExecutionAccess.ApplyAsync(db,scope,user.Id,WorkspacePermission.Deploy));
        directory.Unavailable=true;
        await using(var db=factory.CreateDbContext()){await ExecutionAccess.ApplyAsync(db,scope,user.Id,WorkspacePermission.Approve);Assert.False(db.Permissions.HasFlag(WorkspacePermission.Query));}
    }

    [Fact]
    public async Task EnvironmentGrantsRestrictEvenAdministratorsAndPreventMovingAroundAGrant()
    {
        var directory=new MutableWindowsGroups();using var factory=new TestAppDb(directory);var crypto=TestAppDb.NewCrypto();var user=new AppUser {DisplayName="Operator",IdentityKey="test:operator"};var project=new Project();var scope="project:"+project.Id;
        directory.Memberships[user.DisplayName]=new(StringComparer.OrdinalIgnoreCase){EnvironmentGroup};
        var target=new Target {WorkspaceId=scope,Environment="Prod"};var profile=new ConnectionProfile {WorkspaceId=scope,TargetId=target.Id,OwnerUserId=user.Id,AllowBackgroundUse=true,EncryptedSecret=crypto.Encrypt("Server=fixture;")};
        await using(var seed=factory.CreateDbContext()){seed.AddRange(user,project,target,profile,new ProjectMembership {ProjectId=project.Id,UserId=user.Id,Permissions=WorkspacePermission.All},Restricted(scope,[new(null,EnvironmentGroup,WorkspacePermission.Query)]));await seed.SaveChangesAsync();}
        await using(var db=factory.CreateDbContext()) {
            await ExecutionAccess.ApplyAsync(db,scope,user.Id,WorkspacePermission.Deploy);var row=await db.Targets.SingleAsync();
            Assert.Equal("Server=fixture;",await db.ConnectionAsync(row,crypto));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>db.ConnectionAsync(row,crypto,"Write"));
            row.Environment="Dev";await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>db.SaveChangesAsync());
        }
        directory.Memberships[user.DisplayName].Clear();
        await using(var db=factory.CreateDbContext()){await ExecutionAccess.ApplyAsync(db,scope,user.Id,WorkspacePermission.Query);await Assert.ThrowsAsync<UnauthorizedAccessException>(async()=>await db.ConnectionAsync(await db.Targets.SingleAsync(),crypto));}
        await using var verify=factory.CreateDbContext();Assert.Equal("Prod",(await verify.Targets.SingleAsync()).Environment);Assert.Single(await verify.AuditEvents.Where(e=>e.Action=="UseCredentialRead").ToListAsync());
    }

    [Fact]
    public async Task FrozenEvidenceAndConnectedLogRecipientsUseTheOriginalEnvironmentAndCurrentGrants()
    {
        var directory=new MutableWindowsGroups();using var factory=new TestAppDb(directory);var user=new AppUser {DisplayName="Reader",IdentityKey="test:reader"};var project=new Project();var scope="project:"+project.Id;
        directory.Memberships[user.DisplayName]=new(StringComparer.OrdinalIgnoreCase){ProjectGroup,EnvironmentGroup};
        var historical=new Target {WorkspaceId=scope,Environment="Dev"};var live=new Target {WorkspaceId=scope,Environment="Prod"};
        var snapshot=new SchemaSnapshot {WorkspaceId=scope,SourceTargetId=historical.Id,SourceEnvironment="prod",Content="[]"};
        await using(var seed=factory.CreateDbContext()){seed.AddRange(user,project,historical,live,snapshot,new ProjectGroupGrant {ProjectId=project.Id,GroupSid=ProjectGroup,Permissions=WorkspacePermission.View|WorkspacePermission.Query},Restricted(scope,[new(null,EnvironmentGroup,WorkspacePermission.Query)]));await seed.SaveChangesAsync();}
        var plan=new PlanDocument(1,Guid.NewGuid(),"hash",DeployMode.Apply,null,[],[],[new(historical.Id,new("host","db"),[],"history",[],Environment:"prod")],[],new());
        await using(var db=factory.CreateDbContext()){await ExecutionAccess.ApplyAsync(db,scope,user.Id,WorkspacePermission.Query);Assert.Contains(historical.Id,await EnvironmentVisibility.TargetsAsync(db,[historical.Id],WorkspacePermission.Query,plan));await EnvironmentVisibility.RequireSnapshotAsync(db,snapshot);}
        await using(var db=factory.CreateDbContext()){Assert.Equal([user.Id],await WorkspaceLogRecipients.ResolveAsync(db,scope,live.Id,[user.Id]));Assert.Empty(await WorkspaceLogRecipients.ResolveAsync(db,scope,live.Id,[]));}
        directory.Memberships[user.DisplayName].Remove(EnvironmentGroup);
        await using(var db=factory.CreateDbContext()){await ExecutionAccess.ApplyAsync(db,scope,user.Id,WorkspacePermission.Query);Assert.Empty(await EnvironmentVisibility.TargetsAsync(db,[historical.Id],WorkspacePermission.Query,plan));await Assert.ThrowsAsync<UnauthorizedAccessException>(()=>EnvironmentVisibility.RequireSnapshotAsync(db,snapshot));}
        await using(var db=factory.CreateDbContext())Assert.Empty(await WorkspaceLogRecipients.ResolveAsync(db,scope,live.Id,[user.Id]));
        directory.Memberships[user.DisplayName].Clear();
        await using(var db=factory.CreateDbContext())Assert.Empty(await WorkspaceLogRecipients.ResolveAsync(db,scope,live.Id,[user.Id]));
    }

    [Fact]
    public void UnrestrictedPoliciesKeepTheirExistingCanonicalRepresentation()
    {
        const string oldJson="[{\"Environment\":\"prod\",\"Revision\":\"default-v1\",\"Rules\":{\"ApprovalsRequired\":1,\"ApprovalExpiryMinutes\":1440,\"ApproverGroups\":null,\"IndependentApprover\":false,\"RequirePrechecks\":false,\"RequirePostchecks\":false,\"MaximumRisk\":\"Any\",\"MaintenanceWindows\":null,\"Freezes\":null,\"Exceptions\":null,\"RequiredAssertions\":null},\"Exception\":null}]";
        var policies=JsonSerializer.Deserialize<PlanPolicy[]>(oldJson)!;Assert.Equal(ReleaseService.Hash(oldJson),EnvironmentPolicies.Version(policies));
        Assert.Throws<InvalidOperationException>(()=>EnvironmentPolicies.Validate(new(ActionGrants:[new(Guid.NewGuid(),ProjectGroup,WorkspacePermission.Query)])));
        Assert.Throws<InvalidOperationException>(()=>EnvironmentPolicies.Validate(new(ActionGrants:[new(null,ProjectGroup,WorkspacePermission.ManageMembers)])));
    }
}
