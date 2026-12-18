using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class AutomationEnvironmentTests
{
    [Fact]
    public async Task BothIssuerAndServiceNeedEnvironmentActionsAndServiceGroupsCannotExpandScope()
    {
        var groups=new MutableWindowsGroups();using var factory=new TestAppDb(groups);
        var project=new Project();var scope="project:"+project.Id;
        var owner=new AppUser{IdentityKey="test:owner",DisplayName="Owner"};
        var identity=new AutomationIdentity{WorkspaceId=scope,OwnerUserId=owner.Id,Permissions=WorkspacePermission.View|WorkspacePermission.Query|WorkspacePermission.Deploy,TargetIdsJson=JsonSerializer.Serialize(new[]{Guid.NewGuid()}),ExpiresAtUtc=DateTime.UtcNow.AddDays(1)};
        var service=new AppUser{IdentityKey="automation:"+identity.Id,DisplayName="CI"};identity.ServiceUserId=service.Id;
        const string sid="S-1-5-21-111-222-333-1002";groups.Memberships[service.DisplayName]=new(StringComparer.OrdinalIgnoreCase){sid};
        await using var db=factory.CreateDbContext();
        var policy=new EnvironmentPolicy{WorkspaceId=scope,Environment="prod"};
        void Set(params EnvironmentActionGrant[] grants){policy.ContentJson=JsonSerializer.Serialize(new PolicyRules(ActionGrants:grants));policy.Revision=ReleaseService.Hash(policy.ContentJson);}
        Set(new(owner.Id,null,WorkspacePermission.Deploy),new(null,sid,WorkspacePermission.Deploy));
        db.AddRange(owner,service,identity,project,policy,new ProjectMembership{ProjectId=project.Id,UserId=owner.Id,Permissions=WorkspacePermission.All},new ProjectMembership{ProjectId=project.Id,UserId=service.Id,Permissions=identity.Permissions});await db.SaveChangesAsync();
        Assert.False(await ProjectAuthorization.EnvironmentAllowedAsync(db,scope,service,"prod",WorkspacePermission.Deploy));
        Set(new(owner.Id,null,WorkspacePermission.Deploy),new(service.Id,null,WorkspacePermission.Deploy));await db.SaveChangesAsync();
        Assert.True(await ProjectAuthorization.EnvironmentAllowedAsync(db,scope,service,"prod",WorkspacePermission.Deploy));
        Set(new EnvironmentActionGrant(service.Id,null,WorkspacePermission.Deploy));await db.SaveChangesAsync();
        Assert.False(await ProjectAuthorization.EnvironmentAllowedAsync(db,scope,service,"prod",WorkspacePermission.Deploy));
        Assert.False(await ProjectAuthorization.EnvironmentAllowedAsync(db,scope,service,"prod",WorkspacePermission.Approve));
        Assert.Equal(identity.Permissions,await ProjectAuthorization.PermissionsAsync(db,project.Id,service));
    }
}
