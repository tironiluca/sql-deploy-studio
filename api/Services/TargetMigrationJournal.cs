using System.Security.Cryptography;
using System.Text;
using Dapper;
using Microsoft.Data.SqlClient;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

public sealed record DatabaseIdentity(string Server,string Database);
public sealed record MigrationRunObserver(Guid OperationId,
    Func<Migration,string,DatabaseIdentity,Task<Guid>> Start,
    Func<Guid,string,string?,Task> Finish, Func<Task>? BeforeStep=null, PlanTarget? Plan=null, BoundSqlParameter[]? Parameters=null,
    Func<SqlConnection,SqlTransaction?,CancellationToken,Task>? BeforeExecution=null, Func<SqlConnection,SqlTransaction?,CancellationToken,Task>? AfterExecution=null);
public sealed class MigrationReceipt
{
    public Guid StepId { get; set; }
    public Guid OperationId { get; set; }
    public string Version { get; set; }="";
    public string Direction { get; set; }="";
    public byte[] MigrationHash { get; set; }=[];
    public byte[] ScriptHash { get; set; }=[];
    public string State { get; set; }="";
    public DateTime? FinishedAtUtc { get; set; }
}

internal static class TargetMigrationJournal
{
    internal const string Table="dbo.__schema_migration_steps";
    internal const string Ensure=@"IF OBJECT_ID('dbo.__schema_migration_steps','U') IS NULL
BEGIN
CREATE TABLE dbo.__schema_migration_steps(
step_id uniqueidentifier NOT NULL PRIMARY KEY, operation_id uniqueidentifier NOT NULL,
version nvarchar(64) NOT NULL, direction varchar(4) NOT NULL,
migration_hash binary(32) NOT NULL, script_hash binary(32) NOT NULL,
state varchar(32) NOT NULL, started_at datetime2 NOT NULL DEFAULT SYSUTCDATETIME(), finished_at datetime2 NULL);
CREATE INDEX IX_sql_deploy_steps_running ON dbo.__schema_migration_steps(state) WHERE state='Running';
END";

    internal static byte[] ScriptHash(Migration migration,string direction)=>SHA256.HashData(Encoding.UTF8.GetBytes(direction=="Up"?migration.UpSql:migration.DownSql));
    internal static async Task<DatabaseIdentity> IdentityAsync(SqlConnection connection,CancellationToken ct)=>(new(
        await connection.ExecuteScalarAsync<string>(new CommandDefinition("SELECT CONVERT(nvarchar(128),SERVERPROPERTY('ServerName'))",commandTimeout:30,cancellationToken:ct))??connection.DataSource,connection.Database));
    internal static async Task<bool> ExistsAsync(SqlConnection connection,CancellationToken ct)=>await connection.ExecuteScalarAsync<int>(new CommandDefinition("SELECT CASE WHEN OBJECT_ID('dbo.__schema_migration_steps','U') IS NULL THEN 0 ELSE 1 END",commandTimeout:30,cancellationToken:ct))==1;
    internal static async Task CheckOutstandingAsync(SqlConnection connection,CancellationToken ct)
    {
        if(await ExistsAsync(connection,ct) && await connection.ExecuteScalarAsync<int>(new CommandDefinition("SELECT COUNT(*) FROM dbo.__schema_migration_steps WHERE state='Running'",commandTimeout:30,cancellationToken:ct))>0)
            throw new InvalidOperationException("This database has an unresolved migration step. Reconcile the interrupted run before starting another write.");
    }
    internal static Task StartAsync(SqlConnection connection,Guid stepId,Guid operationId,Migration migration,string direction,int timeout,CancellationToken ct)=>connection.ExecuteAsync(new CommandDefinition(
        "INSERT INTO dbo.__schema_migration_steps(step_id,operation_id,version,direction,migration_hash,script_hash,state) VALUES(@stepId,@operationId,@version,@direction,@migrationHash,@scriptHash,'Running')",
        new {stepId,operationId,version=migration.Version,direction,migrationHash=migration.Sha256,scriptHash=ScriptHash(migration,direction)},commandTimeout:timeout,cancellationToken:ct));
    internal static async Task CommitAsync(SqlConnection connection,SqlTransaction transaction,Guid stepId,int timeout,CancellationToken ct)
    {
        if(await connection.ExecuteAsync(new CommandDefinition("UPDATE dbo.__schema_migration_steps SET state='Committed',finished_at=SYSUTCDATETIME() WHERE step_id=@stepId AND state='Running'",new {stepId},transaction,timeout,cancellationToken:ct))!=1)
            throw new InvalidOperationException("The migration receipt changed. Stop and reconcile the operation.");
    }
    internal static Task FailedAsync(SqlConnection connection,Guid stepId,int timeout)=>connection.ExecuteAsync(new CommandDefinition("UPDATE dbo.__schema_migration_steps SET state='Failed',finished_at=SYSUTCDATETIME() WHERE step_id=@stepId AND state='Running'",new {stepId},commandTimeout:timeout));
    internal static async Task<MigrationReceipt?> ReadAsync(SqlConnection connection,Guid stepId,CancellationToken ct)=>!await ExistsAsync(connection,ct)?null:
        await connection.QuerySingleOrDefaultAsync<MigrationReceipt>(new CommandDefinition("SELECT step_id AS StepId,operation_id AS OperationId,version AS Version,direction AS Direction,migration_hash AS MigrationHash,script_hash AS ScriptHash,state AS State,finished_at AS FinishedAtUtc FROM dbo.__schema_migration_steps WHERE step_id=@stepId",new {stepId},commandTimeout:30,cancellationToken:ct));
    internal static bool Matches(MigrationReceipt receipt,DeploymentStep step)=>receipt.OperationId==step.DeploymentId && receipt.Version==step.Version && receipt.Direction==step.Direction
        && Convert.ToHexString(receipt.MigrationHash)==step.MigrationHash && Convert.ToHexString(receipt.ScriptHash)==step.ScriptHash;
    internal static async Task<bool> CurrentHistoryMatchesAsync(SqlConnection connection,DeploymentStep step,CancellationToken ct)
    {
        if(await connection.ExecuteScalarAsync<int>(new CommandDefinition("SELECT CASE WHEN OBJECT_ID('dbo.__schema_migrations','U') IS NULL THEN 0 ELSE 1 END",commandTimeout:30,cancellationToken:ct))==0)return false;
        var hash=await connection.QuerySingleOrDefaultAsync<byte[]>(new CommandDefinition("SELECT hash FROM dbo.__schema_migrations WHERE version=@version",new {version=step.Version},commandTimeout:30,cancellationToken:ct));
        return step.Direction=="Down"?hash is null:hash is not null && Convert.ToHexString(hash)==step.MigrationHash;
    }
}
