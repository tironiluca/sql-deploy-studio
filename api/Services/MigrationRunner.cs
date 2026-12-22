using Dapper;
using Microsoft.Data.SqlClient;

namespace SqlDeploy.Api.Services;

public class MigrationRunner
{
    private readonly SqlExecutor executor;
    private readonly int timeout;
    private readonly int lockTimeout;
    private readonly ServerExecutionLimiter servers;
    private readonly AsyncLocal<(string Key,SqlConnection Connection,CancellationToken Lost)?> scopedSession=new();
    private const string EnsureTable = @"IF OBJECT_ID('dbo.__schema_migrations','U') IS NULL
BEGIN
  CREATE TABLE dbo.__schema_migrations(
    version NVARCHAR(64) NOT NULL PRIMARY KEY,
    hash VARBINARY(32) NOT NULL,
    applied_at DATETIME2 NOT NULL DEFAULT SYSUTCDATETIME(),
    applied_by NVARCHAR(255) NULL);
END";

    public MigrationRunner(SqlExecutor executor,IConfiguration? configuration=null,WorkClaims? claims=null)
    {
        this.executor=executor;
        servers=new ServerExecutionLimiter(configuration?.GetValue("Deployment:MaxConcurrentTargetsPerServer",2)??2,claims);
        timeout=Math.Clamp(configuration?.GetValue("Deployment:SqlCommandTimeoutSeconds",120)??120,1,3600);
        lockTimeout=Math.Clamp(configuration?.GetValue("Deployment:DatabaseLockTimeoutSeconds",30)??30,1,600);
    }

    internal async Task RunNativeAsync(string engine, string value, IReadOnlyList<Migration> all, Models.DeployMode mode,
        string[] versions, string user, MigrationRunObserver observer, Func<string,Task> publish,
        Func<string,System.Data.Common.DbConnection,System.Data.Common.DbTransaction?,CancellationToken,Task> validate, CancellationToken ct)
    {
        var plan = observer.Plan ?? throw new InvalidOperationException("Native migrations require a plan.");
        var direction = mode == Models.DeployMode.Rollback ? "Down" : "Up";
        var dryRun = mode switch
        {
            Models.DeployMode.DryRunCompile => DryRunMode.CompileOnly,
            Models.DeployMode.DryRunTransaction => DryRunMode.TransactionSimulated,
            _ => DryRunMode.None
        };
        try
        {
            await using var db = TargetConnections.Create(engine,value);
            await db.OpenAsync(ct);
            var identity = await NativeMigrations.IdentityAsync(db,ct);
            await using var slot = await servers.AcquireAsync(identity.Server,ct);
            using var held = CancellationTokenSource.CreateLinkedTokenSource(ct,slot.Lost);
            ct = held.Token;
            await using var lease = await NativeMigrations.LockAsync(db,lockTimeout,ct);
            var selected = direction == "Down" ? plan.Steps.Select(step => step.Version).ToArray() : versions;
            await NativeMigrations.RunLockedAsync(db,all,selected,direction,user,ct,observer,dryRun,timeout,publish,validate);
        }
        catch (System.Data.Common.DbException)
        {
            ct.ThrowIfCancellationRequested();
            throw new InvalidOperationException("Native migration failed. Check database access, history and the reviewed SQL.");
        }
    }

    public async Task EnsureHistoryTableAsync(string connectionString)
    {
        await using var session=await OpenLockedAsync(connectionString,default);
        await session.Connection.ExecuteAsync(new CommandDefinition(EnsureTable,commandTimeout:timeout));
    }

    public async Task<IReadOnlyCollection<string>> GetAppliedVersionsAsync(string connectionString)
    {
        await using var connection=new SqlConnection(connectionString);await connection.OpenAsync();
        return (await ReadAppliedAsync(connection,null,default)).Keys.ToArray();
    }

    public async Task<IReadOnlyList<string>> RunUpAsync(string conn,IEnumerable<Migration> all,IEnumerable<string>? onlyVersions,DryRunMode dryRun,string user,
        Func<string,Task>? publishSqlOutput=null,Func<Migration,string,Task>? captureScript=null,CancellationToken ct=default,MigrationRunObserver? observer=null)
    {
        var migrations=ValidateLibrary(all);var requested=onlyVersions?.Distinct().ToArray()??[];
        var missing=requested.Except(migrations.Select(m=>m.Version)).ToArray();
        if(missing.Length>0)throw new InvalidOperationException($"Selected migrations are missing: {string.Join(", ",missing)}.");
        if(observer?.BeforeStep is not null)await observer.BeforeStep();
        await using var session=await OpenLockedAsync(conn,ct);var connection=session.Connection;ct=session.Token;
        var applied=await ReadAppliedAsync(connection,null,ct);ValidateIntegrity(migrations,applied,allowMissing:true);
        await DeploymentPlanner.ValidateStateAsync(connection,applied,observer?.Plan,ct);
        var todo=MigrationOrder.Sort(migrations.Where(m=>(requested.Length==0 || requested.Contains(m.Version)) && !applied.ContainsKey(m.Version))).ToList();
        foreach(var migration in todo)MigrationTransactionPolicy.Validate(migration,"Up",dryRun);
        if(observer?.BeforeExecution is not null)await observer.BeforeExecution(connection,null,ct);
        if(dryRun==DryRunMode.TransactionSimulated){await SimulateAsync(connection,todo,"Up",user,publishSqlOutput,captureScript,ct,observer);return [];}
        if(dryRun==DryRunMode.None) {
            await connection.ExecuteAsync(new CommandDefinition(EnsureTable,commandTimeout:timeout,cancellationToken:ct));
            if(observer is not null)await connection.ExecuteAsync(new CommandDefinition(TargetMigrationJournal.Ensure,commandTimeout:timeout,cancellationToken:ct));
        }
        var completed=new List<string>();
        foreach(var migration in todo)
        {
            ct.ThrowIfCancellationRequested();
            await PublishAsync(publishSqlOutput,$"Applying migration {migration.Version}.");
            await ExecuteOneAsync(connection,migration,"Up",dryRun,user,publishSqlOutput,captureScript,ct,observer);
            if(dryRun==DryRunMode.None)completed.Add(migration.Version);
        }
        if(observer?.AfterExecution is not null)await observer.AfterExecution(connection,null,ct);
        return completed;
    }

    public async Task RunDownToAsync(string conn,IReadOnlyList<Migration> all,string toVersion,DryRunMode dryRun,string user,
        Func<string,Task>? publishSqlOutput=null,Func<Migration,string,Task>? captureScript=null,CancellationToken ct=default,MigrationRunObserver? observer=null)
    {
        var migrations=ValidateLibrary(all);
        if(observer?.BeforeStep is not null)await observer.BeforeStep();
        await using var session=await OpenLockedAsync(conn,ct);var connection=session.Connection;ct=session.Token;
        var applied=await ReadAppliedAsync(connection,null,ct);ValidateIntegrity(migrations,applied);
        await DeploymentPlanner.ValidateStateAsync(connection,applied,observer?.Plan,ct);
        var versions=applied.Keys.Where(version=>string.CompareOrdinal(version,toVersion)>0).ToArray();
        var plan=PlanRollback(migrations,versions);
        foreach(var migration in plan)MigrationTransactionPolicy.Validate(migration,"Down",dryRun);
        if(observer?.BeforeExecution is not null)await observer.BeforeExecution(connection,null,ct);
        if(observer is not null && dryRun==DryRunMode.None)await connection.ExecuteAsync(new CommandDefinition(TargetMigrationJournal.Ensure,commandTimeout:timeout,cancellationToken:ct));
        if(dryRun==DryRunMode.TransactionSimulated){await SimulateAsync(connection,plan,"Down",user,publishSqlOutput,captureScript,ct,observer);return;}
        foreach(var migration in plan)await ExecuteOneAsync(connection,migration,"Down",dryRun,user,publishSqlOutput,captureScript,ct,observer);
        if(observer?.AfterExecution is not null)await observer.AfterExecution(connection,null,ct);
    }

    public async Task<IReadOnlyList<string>> RollbackAppliedAsync(string conn,IReadOnlyList<Migration> all,IReadOnlyList<string> appliedVersions,
        Func<string,Task>? publishSqlOutput=null,Func<Migration,string,Task>? captureScript=null,CancellationToken ct=default,MigrationRunObserver? observer=null)
    {
        var migrations=ValidateLibrary(all);
        var requested=PlanRollback(migrations,appliedVersions);
        if(observer?.BeforeStep is not null)await observer.BeforeStep();
        await using var session=await OpenLockedAsync(conn,ct);var connection=session.Connection;ct=session.Token;
        var applied=await ReadAppliedAsync(connection,null,ct);ValidateIntegrity(migrations,applied);
        var plan=requested.Where(migration=>applied.ContainsKey(migration.Version)).ToList();
        var recorded=applied.Keys.ToList();var undo=plan.Select(migration=>migration.Version).ToHashSet(StringComparer.Ordinal);
        var first=recorded.FindIndex(undo.Contains);
        if(first>=0 && recorded.Skip(first).Any(version=>!undo.Contains(version)))
            throw new InvalidOperationException("Other migrations were applied after this operation. Reconcile dependencies before compensating rollback.");
        foreach(var migration in plan)MigrationTransactionPolicy.Validate(migration,"Down",DryRunMode.None);
        if(observer is not null)await connection.ExecuteAsync(new CommandDefinition(TargetMigrationJournal.Ensure,commandTimeout:timeout,cancellationToken:ct));
        var completed=new List<string>();
        try
        {
            foreach(var migration in plan){await ExecuteOneAsync(connection,migration,"Down",DryRunMode.None,"compensation",publishSqlOutput,captureScript,ct,observer);completed.Add(migration.Version);}
        }
        catch(MigrationOutcomeUnknownException){throw;}
        catch(ExecutionLeaseLostException){throw;}
        catch(Exception exception){throw new InvalidOperationException($"{exception.Message} Still applied: {string.Join(", ",plan.Select(m=>m.Version).Except(completed))}.",exception);}
        return completed;
    }

    public static IReadOnlyList<Migration> PlanRollback(IReadOnlyList<Migration> all,IReadOnlyList<string> appliedVersions)
    {
        var plan=new List<Migration>();var problems=new List<string>();
        foreach(var version in appliedVersions.Reverse())
        {
            var migration=all.FirstOrDefault(m=>m.Version==version);
            if(migration is null)problems.Add($"{version} (its script no longer exists)");
            else if(string.IsNullOrWhiteSpace(migration.DownSql))problems.Add($"{version} (it has no Down script)");
            else plan.Add(migration);
        }
        if(problems.Count>0)throw new InvalidOperationException($"Cannot roll back {string.Join("; ",problems)}. Nothing was rolled back; still applied: {string.Join(", ",appliedVersions)}.");
        return plan;
    }

    private async Task ExecuteOneAsync(SqlConnection connection,Migration migration,string direction,DryRunMode dryRun,string user,
        Func<string,Task>? publish,Func<Migration,string,Task>? capture,CancellationToken ct,MigrationRunObserver? observer)
    {
        if(observer?.BeforeStep is not null)await observer.BeforeStep();
        ct.ThrowIfCancellationRequested();
        if(direction=="Down")await PublishAsync(publish,$"Rolling back migration {migration.Version}.");
        Guid? stepId=observer is null?null:await StartObservedStepAsync(observer,migration,direction,await TargetMigrationJournal.IdentityAsync(connection,ct));
        var sql=direction=="Up"?migration.UpSql:migration.DownSql;
        var sqlStarted=false;var confirmedRollback=false;
        try
        {
            if(capture is not null)await capture(migration,direction);
            if(dryRun==DryRunMode.CompileOnly){
                await ExecuteSqlAsync(connection,null,sql,true,publish,ct,observer?.Parameters);
                if(stepId.HasValue)await observer!.Finish(stepId.Value,SqlDeploy.Api.Models.StepStates.CompileChecked,null);
                return;
            }
            if(stepId.HasValue)await TargetMigrationJournal.StartAsync(connection,stepId.Value,observer!.OperationId,migration,direction,timeout,ct);
            if(migration.TransactionMode==MigrationTransactionMode.External)
            {
                var database=connection.Database;
                try {
                    sqlStarted=true;
                    await ExecuteSqlAsync(connection,null,sql,false,publish,ct,observer?.Parameters);
                    if(connection.Database!=database || await connection.ExecuteScalarAsync<int>(new CommandDefinition("SELECT @@TRANCOUNT",commandTimeout:timeout,cancellationToken:ct))!=0)
                        throw new InvalidOperationException("External script left a transaction open or changed database context.");
                    await using var history=(SqlTransaction)await connection.BeginTransactionAsync(ct);
                    await RecordAsync(connection,history,migration,direction,user,ct);
                    if(stepId.HasValue)await TargetMigrationJournal.CommitAsync(connection,history,stepId.Value,timeout,ct);
                    await history.CommitAsync(ct);
                } catch(Exception exception){throw new MigrationOutcomeUnknownException($"External migration {migration.Version} may have committed changes. Reconcile its SQL and history before retrying.",exception);}
            }
            else
            {
                await using var transaction=(SqlTransaction)await connection.BeginTransactionAsync(ct);
                var committing=false;var abort=new ScriptAbort();
                try {
                    sqlStarted=true;
                    await ExecuteSqlAsync(connection,transaction,sql,false,publish,ct,observer?.Parameters,abort);
                    if(transaction.Connection is null || await connection.ExecuteScalarAsync<int>(new CommandDefinition("SELECT @@TRANCOUNT",transaction:transaction,commandTimeout:timeout,cancellationToken:ct))!=1)
                        throw new MigrationOutcomeUnknownException($"Migration {migration.Version} changed its transaction boundary. Reconcile the database.",new InvalidOperationException("Unexpected transaction state."));
                    await RecordAsync(connection,transaction,migration,direction,user,ct);
                    if(stepId.HasValue)await TargetMigrationJournal.CommitAsync(connection,transaction,stepId.Value,timeout,ct);
                    committing=true;await transaction.CommitAsync(ct);
                }
                catch(Exception exception) {
                    if(transaction.Connection is null && await RolledBackByErrorAsync(connection,abort)){confirmedRollback=true;throw;}
                    if(committing || transaction.Connection is null || exception is MigrationOutcomeUnknownException)
                        throw new MigrationOutcomeUnknownException($"Migration {migration.Version} has an uncertain commit outcome. Reconcile migration history before retrying.",exception);
                    try {await transaction.RollbackAsync(CancellationToken.None);confirmedRollback=true;}
                    catch(Exception rollback){throw new MigrationOutcomeUnknownException($"Migration {migration.Version} lost its transaction. Reconcile the database before retrying.",rollback);}
                    throw;
                }
            }
            if(stepId.HasValue) {
                try {await observer!.Finish(stepId.Value,SqlDeploy.Api.Models.StepStates.Committed,null);}
                catch(Exception exception){throw new MigrationOutcomeUnknownException($"Migration {migration.Version} committed but its app journal could not be updated. Reconcile the SQL receipt.",exception);}
            }
        }
        catch(Exception exception)
        {
            if(stepId.HasValue) {
                var uncertain=exception is MigrationOutcomeUnknownException or ExecutionLeaseLostException
                    || exception is OperationCanceledException && sqlStarted && !confirmedRollback && dryRun!=DryRunMode.CompileOnly;
                if(!uncertain && dryRun==DryRunMode.None) {
                    try {await TargetMigrationJournal.FailedAsync(connection,stepId.Value,timeout);}
                    catch(Exception failure){throw new MigrationOutcomeUnknownException("Could not confirm the failed migration step. Reconcile its receipt.",failure);}
                }
                try {await observer!.Finish(stepId.Value,uncertain?SqlDeploy.Api.Models.StepStates.NeedsReconciliation:SqlDeploy.Api.Models.StepStates.Failed,exception.Message);}
                catch(Exception journalFailure){throw new MigrationOutcomeUnknownException("The app journal could not record the step outcome. Reconcile the database receipt.",new AggregateException(exception,journalFailure));}
            }
            if(ct.IsCancellationRequested && exception is not MigrationOutcomeUnknownException and not ExecutionLeaseLostException)
                throw new OperationCanceledException("SQL stopped after a cancellation request.",exception,ct);
            throw;
        }
    }

    private async Task SimulateAsync(SqlConnection connection,IReadOnlyList<Migration> plan,string direction,string user,Func<string,Task>? publish,Func<Migration,string,Task>? capture,CancellationToken ct,MigrationRunObserver? observer)
    {
        var identity=await TargetMigrationJournal.IdentityAsync(connection,ct);
        var records=new List<Guid>();Exception? failure=null;var abort=new ScriptAbort();
        await using var transaction=(SqlTransaction)await connection.BeginTransactionAsync(ct);
        try {
            await connection.ExecuteAsync(new CommandDefinition(EnsureTable,transaction:transaction,commandTimeout:timeout,cancellationToken:ct));
            foreach(var migration in plan){
                if(observer?.BeforeStep is not null)await observer.BeforeStep();
                if(observer is not null)records.Add(await StartObservedStepAsync(observer,migration,direction,identity));
                if(capture is not null)await capture(migration,direction);
                await ExecuteSqlAsync(connection,transaction,direction=="Up"?migration.UpSql:migration.DownSql,false,publish,ct,observer?.Parameters,abort);
                if(transaction.Connection is null)throw new MigrationOutcomeUnknownException("Simulation lost its transaction boundary.",new InvalidOperationException("The script ended its transaction."));
                await RecordAsync(connection,transaction,migration,direction,user,ct);
            }
            if(observer?.AfterExecution is not null)await observer.AfterExecution(connection,transaction,ct);
        }
        catch(Exception exception){failure=exception;throw;}
        finally {
            try {
                if(transaction.Connection is not null)await transaction.RollbackAsync(CancellationToken.None);
                else if(!await RolledBackByErrorAsync(connection,abort))throw new InvalidOperationException("The simulation transaction ended before rollback.");
            }
            catch(Exception exception){
                foreach(var id in records)await observer!.Finish(id,SqlDeploy.Api.Models.StepStates.NeedsReconciliation,exception.Message);
                throw new MigrationOutcomeUnknownException("Transaction simulation could not confirm rollback. Reconcile the database before retrying.",exception);
            }
            foreach(var id in records)await observer!.Finish(id,failure is null?SqlDeploy.Api.Models.StepStates.Simulated:SqlDeploy.Api.Models.StepStates.Failed,failure?.Message);
        }
    }

    // XACT_ABORT makes the server end the transaction on most errors. That is a
    // proven rollback only if the script did not end the transaction itself and
    // write something afterwards, as error handlers and triggers often do. So the
    // transaction must have been open at the last error (ScriptAbort), and no
    // statement may have run after it (@@ERROR still holds that error). A lost or
    // reopened connection fails this check. Send nothing before this query: every
    // statement resets @@ERROR.
    private static async Task<bool> RolledBackByErrorAsync(SqlConnection connection,ScriptAbort abort)
    {
        if(abort.Error is not {} error)return false;
        try {
            return await connection.ExecuteScalarAsync<int>(new CommandDefinition($"SELECT CASE WHEN @@ERROR={error} AND @@TRANCOUNT=0 THEN 1 ELSE 0 END",commandTimeout:30))==1;
        } catch(Exception exception) when(exception is SqlException or InvalidOperationException) {return false;}
    }

    private async Task ExecuteSqlAsync(SqlConnection connection,SqlTransaction? transaction,string sql,bool compile,Func<string,Task>? publish,CancellationToken ct,IReadOnlyList<BoundSqlParameter>? parameters=null,ScriptAbort? abort=null)
    {
        var result=await executor.ExecuteOnConnectionAsync(connection,transaction,sql,compile,timeout,ct,parameters,abort);
        foreach(var line in result.Output)await PublishAsync(publish,line);
        if(!result.Ok)throw new InvalidOperationException(result.Error??"SQL execution failed.");
    }

    private static async Task<Guid> StartObservedStepAsync(MigrationRunObserver observer,Migration migration,string direction,DatabaseIdentity identity)
    {
        try{return await observer.Start(migration,direction,identity);}
        catch(Exception exception){throw new MigrationOutcomeUnknownException("The app journal could not confirm the step start. SQL was not started for this step; review the interrupted record.",exception);}
    }

    private Task RecordAsync(SqlConnection connection,SqlTransaction? transaction,Migration migration,string direction,string user,CancellationToken ct) =>
        connection.ExecuteAsync(new CommandDefinition(direction=="Up"
            ? "INSERT INTO dbo.__schema_migrations(version,hash,applied_by) VALUES(@version,@hash,@user)"
            : "DELETE FROM dbo.__schema_migrations WHERE version=@version",new {version=migration.Version,hash=migration.Sha256,user},transaction,timeout,cancellationToken:ct));

    private async Task<Dictionary<string,byte[]>> ReadAppliedAsync(SqlConnection connection,SqlTransaction? transaction,CancellationToken ct)
    {
        if(await connection.ExecuteScalarAsync<int>(new CommandDefinition("SELECT CASE WHEN OBJECT_ID('dbo.__schema_migrations','U') IS NULL THEN 0 ELSE 1 END",transaction:transaction,commandTimeout:timeout,cancellationToken:ct))==0)return [];
        var rows=await connection.QueryAsync<(string Version,byte[] Hash)>(new CommandDefinition("SELECT version,hash FROM dbo.__schema_migrations ORDER BY applied_at,version",transaction:transaction,commandTimeout:timeout,cancellationToken:ct));
        return rows.ToDictionary(row=>row.Version,row=>row.Hash);
    }

    private static IReadOnlyList<Migration> ValidateLibrary(IEnumerable<Migration> source)
    {
        var all=source.ToList();
        if(all.Any(m=>string.IsNullOrWhiteSpace(m.Version)||m.Version.Length>64)||all.GroupBy(m=>m.Version).Any(group=>group.Count()>1))
            throw new InvalidOperationException("Migration versions must be unique and contain 1 to 64 characters.");
        return all;
    }

    internal static void ValidateIntegrity(IReadOnlyList<Migration> migrations,Dictionary<string,byte[]> applied,bool allowMissing=false)
    {
        foreach(var entry in applied){
            var migration=migrations.SingleOrDefault(m=>m.Version==entry.Key);
            // Old scripts may have been removed from the workspace. Keep their
            // history, but require their SQL only for rollback, not a new Up.
            if(migration is null) {
                if(allowMissing)continue;
                throw new InvalidOperationException($"Applied migration {entry.Key} has no script in this workspace. Restore it before rolling back this database.");
            }
            if(!entry.Value.SequenceEqual(migration.Sha256))throw new InvalidOperationException($"Drift detected for applied migration {entry.Key}. Restore the reviewed script before changing this database.");
        }
    }

    internal async Task<T> WithDatabaseLockAsync<T>(string connectionString,Func<Task<T>> action)
    {
        await using var session=await OpenLockedAsync(connectionString,default);
        var previous=scopedSession.Value;scopedSession.Value=(connectionString,session.Connection,session.Lost);
        try{return await action();}finally{scopedSession.Value=previous;}
    }

    private async Task<LockedSession> OpenLockedAsync(string connectionString,CancellationToken ct)
    {
        if(scopedSession.Value is {} scoped && scoped.Key==connectionString)return new LockedSession(scoped.Connection,null,null,scoped.Lost,ct);
        var connection=new SqlConnection(connectionString);
        try {
            await connection.OpenAsync(ct);
            var server=await TargetMigrationJournal.IdentityAsync(connection,ct);
            var slot=await servers.AcquireAsync(server.Server,ct);
            IAsyncDisposable lease;
            try {lease=await DatabaseWriteLock.AcquireAsync(connection,lockTimeout,ct);}
            catch {await slot.DisposeAsync();throw;}
            try {await TargetMigrationJournal.CheckOutstandingAsync(connection,ct);}
            catch {await lease.DisposeAsync();await slot.DisposeAsync();throw;}
            return new LockedSession(connection,lease,slot,slot.Lost,ct);
        } catch {await connection.DisposeAsync();throw;}
    }

    private sealed class LockedSession(SqlConnection connection,IAsyncDisposable? lease,IAsyncDisposable? slot,CancellationToken lost,CancellationToken ct) : IAsyncDisposable
    {
        private readonly CancellationTokenSource held=CancellationTokenSource.CreateLinkedTokenSource(ct,lost);
        public SqlConnection Connection=>connection;
        public CancellationToken Lost=>lost;
        // Stops SQL on cancellation and when this session's server slot is lost.
        public CancellationToken Token=>held.Token;
        public async ValueTask DisposeAsync(){
            held.Dispose();
            if(lease is null)return;
            try{await lease.DisposeAsync();}finally{try{await connection.DisposeAsync();}finally{if(slot is not null)await slot.DisposeAsync();}}
        }
    }

    private static Task PublishAsync(Func<string,Task>? publish,string message)=>publish?.Invoke(message)??Task.CompletedTask;
}
