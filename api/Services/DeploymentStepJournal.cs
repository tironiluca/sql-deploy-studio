using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Models;
using SqlDeploy.Api.Persistence;

namespace SqlDeploy.Api.Services;

public sealed class DeploymentStepJournal(DeploymentWorkStore work)
{
    internal MigrationRunObserver Observe(Guid deploymentId,Guid? attemptId,Target target)=>new(deploymentId,async(migration,direction,identity)=>{
        var step=new DeploymentStep {DeploymentId=deploymentId,AttemptId=attemptId,TargetId=target.Id,TargetName=target.Name,Version=migration.Version,Direction=direction,
            TransactionMode=migration.TransactionMode.ToString(),MigrationHash=Convert.ToHexString(migration.Sha256),ScriptHash=Convert.ToHexString(TargetMigrationJournal.ScriptHash(migration,direction)),
            DatabaseServer=identity.Server,DatabaseName=identity.Database};
        await work.WriteAsync(db=>{
            db.DeploymentSteps.Add(step);
            db.DeploymentScripts.Add(new DeploymentScript {DeploymentId=deploymentId,StepId=step.Id,TargetId=target.Id,TargetName=target.Name,Version=migration.Version,FileName=migration.FileName,
                Direction=direction,Sql=direction=="Down"?migration.DownSql:migration.UpSql});
            return Task.CompletedTask;
        },attemptId);
        return step.Id;
    },(id,state,message)=>work.WriteAsync(async db=>{
        var step=await db.DeploymentSteps.SingleAsync(s=>s.Id==id);step.State=state;step.Message=message;step.FinishedAtUtc=DateTime.UtcNow;
    },attemptId));
}
