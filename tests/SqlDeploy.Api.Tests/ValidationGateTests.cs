using System.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SqlDeploy.Api.Controllers;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Services;
using Xunit;

namespace SqlDeploy.Api.Tests;

public sealed class ValidationGateTests
{
    private static ReleaseAssertion Scalar(string type="Int",string? expected="42",string op="Equal")=>new("check","Pre","SELECT 42","Scalar",type,op,expected);

    [Theory]
    [InlineData("Int","42","Equal",42,"Passed")]
    [InlineData("Int","42","Greater",43,"Passed")]
    [InlineData("Int","42","Less",41,"Passed")]
    [InlineData("BigInt","42","Equal",42,"Passed")]
    [InlineData("Decimal","42.0","Equal",42,"Passed")]
    [InlineData("Int","42","NotEqual",42,"Failed")]
    [InlineData("Int","42","Equal","42","UnexpectedType")]
    [InlineData("Bit","true","Equal",true,"Passed")]
    [InlineData("NVarChar","A","Equal","a","Failed")]
    public void ScalarsUseTypedComparisons(string type,string expected,string op,object actual,string status)
        =>Assert.Equal(status,ValidationGateService.CompareScalar(actual,Scalar(type,expected,op)).Status);

    [Fact]
    public void NullsDatesAndGuidsHaveExplicitTypes()
    {
        Assert.Equal("Passed",ValidationGateService.CompareScalar(null,Scalar(expected:null)).Status);
        Assert.Equal("Failed",ValidationGateService.CompareScalar(null,Scalar()).Status);
        var id=Guid.NewGuid();Assert.Equal("Passed",ValidationGateService.CompareScalar(id,Scalar("UniqueIdentifier",id.ToString())).Status);
        var date=new DateTime(2026,10,19,12,0,0,DateTimeKind.Unspecified);
        Assert.Equal("Passed",ValidationGateService.CompareScalar(date,Scalar("DateTime2",date.ToString("O"))).Status);
    }

    private static DataTable Table(Type type,params object[] values)
    {
        var table=new DataTable();table.Columns.Add("Value",type);foreach(var value in values)table.Rows.Add(value);return table;
    }

    [Fact]
    public async Task ReaderRequiresExactlyOneScalarAndOneResultSet()
    {
        using var valid=Table(typeof(int),42).CreateDataReader();Assert.Equal("Passed",(await ValidationGateService.EvaluateReaderAsync(valid,Scalar())).Status);
        using var empty=Table(typeof(int)).CreateDataReader();Assert.Equal("UnexpectedShape",(await ValidationGateService.EvaluateReaderAsync(empty,Scalar())).Status);
        using var many=Table(typeof(int),42,42).CreateDataReader();Assert.Equal("UnexpectedShape",(await ValidationGateService.EvaluateReaderAsync(many,Scalar())).Status);
        var wide=Table(typeof(int),42);wide.Columns.Add("Other",typeof(int));using var columns=wide.CreateDataReader();Assert.Equal("UnexpectedShape",(await ValidationGateService.EvaluateReaderAsync(columns,Scalar())).Status);
        using var sets=new DataTableReader([Table(typeof(int),42),Table(typeof(int),42)]);Assert.Equal("UnexpectedShape",(await ValidationGateService.EvaluateReaderAsync(sets,Scalar())).Status);
        using var binary=Table(typeof(byte[]),new object[]{new byte[100]}).CreateDataReader();Assert.Equal("UnexpectedType",(await ValidationGateService.EvaluateReaderAsync(binary,Scalar())).Status);
        using var nulls=Table(typeof(int),DBNull.Value).CreateDataReader();Assert.Equal("Passed",(await ValidationGateService.EvaluateReaderAsync(nulls,Scalar(expected:null))).Status);
    }

    [Fact]
    public async Task ZeroRowsChecksAndTextEvidenceAreBounded()
    {
        var assertion=new ReleaseAssertion("empty","Post","SELECT 1 WHERE 1=0","ZeroRows");
        using var empty=Table(typeof(int)).CreateDataReader();Assert.Equal("Passed",(await ValidationGateService.EvaluateReaderAsync(empty,assertion)).Status);
        using var nonempty=Table(typeof(int),1).CreateDataReader();Assert.Equal("Failed",(await ValidationGateService.EvaluateReaderAsync(nonempty,assertion)).Status);
        using var extra=new DataTableReader([Table(typeof(int)),Table(typeof(int))]);Assert.Equal("UnexpectedShape",(await ValidationGateService.EvaluateReaderAsync(extra,assertion)).Status);
        var text=new string('a',1000);using var longText=Table(typeof(string),text).CreateDataReader();
        var bounded=await ValidationGateService.EvaluateReaderAsync(longText,Scalar("NVarChar",text));Assert.Equal("Passed",bounded.Status);Assert.True(bounded.Truncated);Assert.True(bounded.Evidence.Length<300);
        using var oversize=Table(typeof(string),new string('a',10000)).CreateDataReader();var truncated=await ValidationGateService.EvaluateReaderAsync(oversize,Scalar("NVarChar","a"));
        Assert.Equal("TruncatedEvidence",truncated.Status);Assert.True(truncated.Truncated);
    }

    [Theory]
    [InlineData("Failed")]
    [InlineData("Timeout")]
    [InlineData("SqlError")]
    [InlineData("UnexpectedType")]
    [InlineData("UnexpectedShape")]
    [InlineData("TruncatedEvidence")]
    public async Task FailedGatesPersistLinkedEvidenceBeforeStopping(string status)
    {
        using var factory=new TestAppDb();var deployment=new Deployment {WorkspaceId="project:one",PlanId=Guid.NewGuid()};var target=new Target();
        var attempt=new DeploymentAttempt {DeploymentId=deployment.Id,LeaseExpiresAtUtc=DateTime.UtcNow.AddMinutes(5)};
        await using(var seed=factory.CreateDbContext()){seed.AddRange(deployment,attempt);await seed.SaveChangesAsync();}
        var calls=0;var service=new ValidationGateService(new(factory,new ConfigurationBuilder().Build()),(_,_,_,_,_)=>{calls++;return Task.FromResult(new ValidationOutcome(status,"Bounded result"));});
        var plan=new PlanDocument(1,Guid.NewGuid(),"hash",DeployMode.Apply,null,[],[],[],[],new(),Assertions:[Scalar(),Scalar() with {Id="later"}]);
        var json=System.Text.Json.JsonSerializer.Serialize(plan);
        await using(var seed=factory.CreateDbContext()){seed.DeploymentPlans.Add(new DeploymentPlan {Id=deployment.PlanId.Value,WorkspaceId=deployment.WorkspaceId,ReleaseId=plan.ReleaseId,ContentJson=json,Sha256=ReleaseService.Hash(json)});await seed.SaveChangesAsync();}
        await Assert.ThrowsAsync<ValidationGateException>(()=>service.RunAsync(deployment,attempt.Id,target,plan,"Pre",new SqlConnection(),null,default));Assert.Equal(1,calls);
        await using var db=factory.CreateDbContext();var evidence=await db.ValidationEvidence.SingleAsync();Assert.Equal(status,evidence.Status);
        Assert.Equal(deployment.Id,evidence.DeploymentId);Assert.Equal(plan.ReleaseId,evidence.ReleaseId);Assert.Equal(deployment.PlanId,evidence.PlanId);Assert.Equal(attempt.Id,evidence.AttemptId);Assert.Equal(target.Id,evidence.TargetId);
        db.ChangeTracker.Clear();db.UseWorkspace("project:two",Guid.NewGuid());Assert.Empty(await db.ValidationEvidence.ToListAsync());
        await using var viewer=factory.CreateDbContext();viewer.UseWorkspace("project:one",Guid.NewGuid(),WorkspacePermission.View);
        using var folder=new TempFolder();var controller=new DeploymentsController(viewer,null!,new(),new TestWebEnvironment(folder.Path));Assert.IsType<ForbidResult>(await controller.Validation(deployment.Id));
        await using var reader=factory.CreateDbContext();reader.UseWorkspace("project:one",Guid.NewGuid(),WorkspacePermission.Query);
        Assert.IsType<OkObjectResult>(await new DeploymentsController(reader,null!,new(),new TestWebEnvironment(folder.Path)).Validation(deployment.Id));
        reader.ValidationEvidence.Remove(await reader.ValidationEvidence.SingleAsync());await Assert.ThrowsAsync<InvalidOperationException>(()=>reader.SaveChangesAsync());
    }

    [Fact]
    public async Task CompilePostchecksAreExplicitlySkippedAndCancellationIsEvidence()
    {
        using var factory=new TestAppDb();var deployment=new Deployment {PlanId=Guid.NewGuid()};await using(var db=factory.CreateDbContext()){db.Add(deployment);await db.SaveChangesAsync();}
        var calls=0;var service=new ValidationGateService(new(factory,new ConfigurationBuilder().Build()),(_,_,_,_,_)=>{calls++;return Task.FromResult(new ValidationOutcome("Cancelled","Validation was cancelled."));});
        var plan=new PlanDocument(1,Guid.NewGuid(),"hash",DeployMode.DryRunCompile,null,[],[],[],[],new(),Assertions:[Scalar() with {Phase="Post"}]);
        await service.RunAsync(deployment,null,new(),plan,"Post",new SqlConnection(),null,default);Assert.Equal(0,calls);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>service.RunAsync(deployment,null,new(),plan with {Mode=DeployMode.Apply},"Post",new SqlConnection(),null,default));
        await using var saved=factory.CreateDbContext();Assert.Equal(new[]{"Skipped","Cancelled"},await saved.ValidationEvidence.OrderBy(e=>e.CreatedAtUtc).Select(e=>e.Status).ToArrayAsync());
    }

    [Theory]
    [InlineData("Int","not-a-number","Equal")]
    [InlineData("Int",null,"Greater")]
    [InlineData("Int","999999999999999999999","Equal")]
    public async Task InvalidExpectationsAreRejectedBeforeReleaseCapture(string type,string? expected,string op)
    {
        using var factory=new TestAppDb();using var folder=new TempFolder();folder.Write("0001_test.sql","SELECT 1");await using var db=factory.CreateDbContext();
        await Assert.ThrowsAsync<InvalidOperationException>(()=>ReleaseService.FreezeAsync(db,new(),folder.Migrations,new("Invalid",Assertions:[Scalar(type,expected,op)])));
        Assert.Empty(db.ChangeTracker.Entries<ReleaseBundle>());
    }
}
