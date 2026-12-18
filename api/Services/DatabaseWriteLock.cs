using Dapper;
using Microsoft.Data.SqlClient;

namespace SqlDeploy.Api.Services;

internal static class DatabaseWriteLock
{
    internal const string Resource = "SqlDeploy.SchemaMigrations.v1";
    internal static async Task<IAsyncDisposable> AcquireAsync(SqlConnection connection,int timeoutSeconds,CancellationToken ct)
    {
        var result=await connection.ExecuteScalarAsync<int>(new CommandDefinition("DECLARE @result int; EXEC @result=sys.sp_getapplock @Resource=@resource,@LockMode='Exclusive',@LockOwner='Session',@LockTimeout=@wait,@DbPrincipal='public'; SELECT @result;",
            new {resource=Resource,wait=timeoutSeconds*1000},commandTimeout:timeoutSeconds+5,cancellationToken:ct));
        if(result<0)throw new InvalidOperationException("The database migration lock is unavailable. Another write operation may be running; retry after it finishes.");
        return new Lease(connection,connection.Database);
    }
    private sealed class Lease(SqlConnection connection,string database) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync(){
            try {
                if(connection.State==System.Data.ConnectionState.Open){
                    if(connection.Database!=database)connection.ChangeDatabase(database);
                    await connection.ExecuteAsync(new CommandDefinition("EXEC sys.sp_releaseapplock @Resource=@resource,@LockOwner='Session',@DbPrincipal='public'",new {resource=Resource},commandTimeout:5));
                }
            }catch { /* A closed or lost session releases its session-owned locks. */ }
        }
    }
}
