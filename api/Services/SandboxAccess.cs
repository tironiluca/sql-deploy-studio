using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using SqlDeploy.Api.Persistence;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

public static class SandboxAccess
{
    public static string Key(string server,string database)=>ReleaseService.Hash(server.ToUpperInvariant()+"\0"+database.ToUpperInvariant());
    public static async Task<DatabaseIdentity> IdentityAsync(string connectionString,CancellationToken ct=default,string engine=DatabaseEngines.SqlServer) {
        if (engine != DatabaseEngines.SqlServer)
        {
            await using var native = TargetConnections.Create(engine, connectionString);
            await native.OpenAsync(ct);
            return await NativeMigrations.IdentityAsync(native, ct);
        }
        await using var connection=new SqlConnection(connectionString);await connection.OpenAsync(ct);
        return await TargetMigrationJournal.IdentityAsync(connection,ct);
    }
    public static async Task RequireAsync(AppDbContext db,string connectionString,Guid? permittedJob=null,CancellationToken ct=default,string engine=DatabaseEngines.SqlServer) {
        var now=DateTime.UtcNow;
        var jobs=await db.CloneJobs.IgnoreQueryFilters().AsNoTracking().Where(j=>j.ActiveDestinationKey!=null && (j.Status!="Ready" || j.ExpiresAtUtc<=now)).Select(j=>new{j.Id,j.ActiveDestinationKey}).ToArrayAsync(ct);
        if(jobs.Length==0)return;
        var identity=await IdentityAsync(connectionString,ct,engine);var key=Key(identity.Server,identity.Database);
        if(jobs.Any(j=>j.ActiveDestinationKey==key && j.Id!=permittedJob))throw new UnauthorizedAccessException("This database is quarantined or expired. Inspect its sandbox job and cleanup status.");
    }
    internal const string Marker="dbo.__sql_deploy_sandbox";
    internal static string Quote(string identifier)=>"["+identifier.Replace("]","]]",StringComparison.Ordinal)+"]";
    internal static async Task CleanupAsync(string connectionString,Guid jobId,DatabaseIdentity expected,CancellationToken ct) {
        var actual=await IdentityAsync(connectionString,ct);
        if(Key(actual.Server,actual.Database)!=Key(expected.Server,expected.Database))throw new InvalidOperationException("Sandbox identity changed.");
        var builder=new SqlConnectionStringBuilder(connectionString){InitialCatalog="master"};
        await using var connection=new SqlConnection(builder.ConnectionString);await connection.OpenAsync(ct);
        var database=Quote(actual.Database);
        var sql=$"""
IF DB_ID(@name) IS NULL RETURN;
IF DB_ID(@name)<=4 THROW 51000, 'System databases cannot be cleaned up.', 1;
IF OBJECT_ID(@marker,N'U') IS NULL THROW 51000, 'Sandbox ownership marker is unavailable. Cleanup blocked.', 1;
IF NOT EXISTS(SELECT 1 FROM {database}.dbo.__sql_deploy_sandbox WHERE job_id=@id)
    THROW 51000, 'Sandbox ownership changed. Cleanup blocked.', 1;
ALTER DATABASE {database} SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
DROP DATABASE {database};
""";
        await connection.ExecuteAsync(new CommandDefinition(sql,new{name=actual.Database,marker=database+".dbo.__sql_deploy_sandbox",id=jobId},commandTimeout:60,cancellationToken:ct));
    }
}
