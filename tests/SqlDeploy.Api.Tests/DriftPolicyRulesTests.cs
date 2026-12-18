using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class DriftPolicyRulesTests
{
    [Fact]
    public async Task ExactExceptionsExpireAndDoNotCarryAcrossDatabaseOrTargetBindings()
    {
        using var factory=new TestAppDb();await using var db=factory.CreateDbContext();var actor=Guid.NewGuid();db.UseWorkspace("user:"+actor,actor);const string key="View|dbo|V";
        var a=new SchemaSnapshotObject(key,"dbo","V","View","SELECT 1","CREATE VIEW dbo.V AS SELECT 1;");var b=a with{Definition="SELECT 2",CreateScript="CREATE VIEW dbo.V AS SELECT 2;"};var baseline=new SchemaSnapshot{SourceEnvironment="",ObjectTypes=["View"],Content=JsonSerializer.Serialize(new[]{a})};db.Add(baseline);await db.SaveChangesAsync();
        var target=new Target();var policy=new DriftPolicy{Name="Baseline",BaselineSnapshotId=baseline.Id,BaselineSha256=ReleaseService.Hash(baseline.Content),DefinitionJson=JsonSerializer.Serialize(new DriftDefinition([target.Id],["View"]))};policy.Revision=DriftPolicies.Hash(policy);db.Add(policy);await db.SaveChangesAsync();var before=new Dictionary<string,SchemaSnapshotObject>{{key,a}};var live=new Dictionary<string,SchemaSnapshotObject>{{key,b}};
        var finding=Assert.Single(DriftPolicies.Findings(policy,target,"database-one",before,live));Assert.NotEqual(finding.Fingerprint,Assert.Single(DriftPolicies.Findings(policy,target,"database-two",before,live)).Fingerprint);target.Revision="new-binding";Assert.NotEqual(finding.Fingerprint,Assert.Single(DriftPolicies.Findings(policy,target,"database-one",before,live)).Fingerprint);
        var observation=new DriftObservation{PolicyId=policy.Id,PolicyRevision=policy.Revision,BaselineSnapshotId=baseline.Id,BaselineSha256=policy.BaselineSha256,TargetId=target.Id,FindingsJson=JsonSerializer.Serialize(new[]{finding})};db.Add(observation);await db.SaveChangesAsync();db.Add(new DriftDecision{ObservationId=observation.Id,PolicyId=policy.Id,PolicyRevision=policy.Revision,TargetId=target.Id,ObjectKey=key,FindingFingerprint=finding.Fingerprint,Kind="Exception",Reason="Temporary",ExpiresAtUtc=DateTime.UtcNow.AddMinutes(1)});await db.SaveChangesAsync();
        var current=JsonSerializer.SerializeToElement(await DriftPolicies.ViewAsync(db,observation,DateTime.UtcNow));Assert.True(current.GetProperty("findings")[0].GetProperty("excepted").GetBoolean());var expired=JsonSerializer.SerializeToElement(await DriftPolicies.ViewAsync(db,observation,DateTime.UtcNow.AddMinutes(2)));Assert.False(expired.GetProperty("findings")[0].GetProperty("excepted").GetBoolean());
        policy.Enabled=false;policy.Revision=DriftPolicies.Hash(policy);await db.SaveChangesAsync();var disabled=JsonSerializer.SerializeToElement(await DriftPolicies.ViewAsync(db,observation,DateTime.UtcNow));Assert.False(disabled.GetProperty("currentRevision").GetBoolean());Assert.False(disabled.GetProperty("findings")[0].GetProperty("excepted").GetBoolean());
    }
}
