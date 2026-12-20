using System.Data;
using System.Data.Common;
using Dapper;
using Npgsql;
using MySqlConnector;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

internal static partial class NativeMigrations
{
    internal static async Task RunLockedAsync(DbConnection connection, IReadOnlyList<Migration> migrations,
        string[] versions, string direction, string user, CancellationToken ct, MigrationRunObserver? observer = null,
        DryRunMode dryRun = DryRunMode.None, int timeout = 120, Func<string,Task>? publish = null,
        Func<string,DbConnection,DbTransaction?,CancellationToken,Task>? validate = null)
    {
        if (observer?.BeforeStep is not null) await observer.BeforeStep();
        var engine = connection is NpgsqlConnection ? DatabaseEngines.PostgreSql : DatabaseEngines.MySql;
        if (direction is not ("Up" or "Down") || migrations.Any(m => m.Version.Length is < 1 or > 64)
            || migrations.Select(m => m.Version).Distinct().Count() != migrations.Count ||
            versions.Except(migrations.Select(m => m.Version)).Any())
            throw new InvalidOperationException("The selected migration versions are invalid or missing.");
        if (connection is NpgsqlConnection)
            await connection.ExecuteAsync(Cmd("SET standard_conforming_strings TO on",ct));
        var plan = observer?.Plan;
        var state = await InspectAsync(connection, new PreflightRequest(plan?.Mode ?? DeployMode.Apply,
            plan?.Prerequisites ?? [], plan?.SchemaPreconditions?.Select(s => s.Key).ToArray() ?? []), ct);
        if (plan is not null)
        {
            DeploymentPlanner.ValidateState(plan,state.Identity,state.History);
            DeploymentPreflight.ValidateScope(plan.SchemaPreconditions ?? [],state.Schema ?? []);
        }
        var applied = state.History.ToDictionary(h=>h.Version,h=>Convert.FromHexString(h.Hash));
        MigrationRunner.ValidateIntegrity(migrations,applied,allowMissing:direction=="Up");
        var selected = versions.ToHashSet(StringComparer.Ordinal);
        var todo = direction == "Down"
            ? MigrationRunner.PlanRollback(migrations, state.History.Where(h=>selected.Contains(h.Version)).Select(h=>h.Version).ToArray())
            : MigrationOrder.Sort(migrations.Where(m=>(selected.Count == 0 || selected.Contains(m.Version)) && !applied.ContainsKey(m.Version))).ToList();
        string Script(Migration m) => direction == "Down" ? m.DownSql : m.UpSql;
        if (plan is not null && !plan.Steps.Select(s => (s.Version,s.Direction,s.SqlSha256))
            .SequenceEqual(todo.Select(m => (m.Version,direction,ReleaseService.Hash(Script(m))))))
            throw new InvalidOperationException("The native migration steps differ from the approved plan.");
        foreach (var m in todo) ValidateScript(engine,m,direction,dryRun);
        if (validate is not null) await validate("Pre",connection,null,ct);
        if (dryRun == DryRunMode.TransactionSimulated)
        {
            await SimulateAsync();
            return;
        }
        if (dryRun == DryRunMode.None && todo.Count > 0) await EnsureAsync(connection,ct);
        foreach (var migration in todo)
        {
            if (observer?.BeforeStep is not null) await observer.BeforeStep();
            ct.ThrowIfCancellationRequested();
            if (publish is not null) await publish($"{direction} migration {migration.Version}.");
            var step = observer is null ? Guid.NewGuid() : await observer.Start(migration,direction,state.Identity);
            try
            {
                if (dryRun == DryRunMode.CompileOnly)
                {
                    await ExecuteAsync(migration,null,true);
                    if (observer is not null) await observer.Finish(step,StepStates.CompileChecked,null);
                    continue;
                }
                await StartReceiptAsync(connection,step,observer?.OperationId ?? step,migration,direction,ct);
                await CommitStepAsync(migration, step);
                if (observer is not null) await observer.Finish(step,StepStates.Committed,null);
            }
            catch (Exception ex)
            {
                // Commit acknowledgement can be lost separately from the app
                // journal. Only report failure after a confirmed rollback.
                var uncertain = dryRun != DryRunMode.CompileOnly && ex is not RolledBackException;
                var message = uncertain ? "Uncertain native migration outcome. Reconcile the database receipt."
                    : dryRun == DryRunMode.CompileOnly ? "The database could not prepare the native SQL."
                    : "The native migration failed and was rolled back.";
                if (observer is not null)
                    await observer.Finish(step,uncertain ? StepStates.NeedsReconciliation : StepStates.Failed,message);
                if (uncertain) throw new MigrationOutcomeUnknownException(message,new InvalidOperationException(message));
                ct.ThrowIfCancellationRequested();
                throw new InvalidOperationException(message);
            }
        }
        if (validate is not null) await validate("Post",connection,null,ct);

        async Task ExecuteAsync(Migration migration, DbTransaction? tx, bool compile = false)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = tx;
            command.CommandTimeout = timeout;
            command.CommandText = Script(migration);
            NativeSql.AddParameters(command, observer?.Parameters ?? []);
            if (compile)
            {
                // Prepare sends a parse/prepare request, never a migration execution.
                await command.PrepareAsync(ct);
                return;
            }
            if (tx is not null) await connection.ExecuteAsync(Cmd("SAVEPOINT sqldeploy_step",ct,tx:tx));
            await command.ExecuteNonQueryAsync(ct);
            if (tx is not null)
            {
                try { await connection.ExecuteAsync(Cmd("RELEASE SAVEPOINT sqldeploy_step",ct,tx:tx)); }
                catch { throw new MigrationOutcomeUnknownException("Migration transaction boundary changed.",new InvalidOperationException()); }
            }
        }

        Task<int> RecordAsync(Migration m,DbTransaction tx) =>
            connection.ExecuteAsync(Cmd(direction == "Up"
                ? $"INSERT INTO {HistoryTable(connection)} (version,hash,applied_at,applied_by) VALUES (@version,@hash,{Utc(connection)},@actor)"
                : $"DELETE FROM {HistoryTable(connection)} WHERE version=@version AND hash=@hash",
                ct,new {version=m.Version,hash=m.Sha256,actor=user},tx,timeout));

        async Task CommitStepAsync(Migration migration, Guid step)
        {
            var external = migration.TransactionMode == MigrationTransactionMode.External;
            if (external)
            {
                await ExecuteAsync(migration,null);
                // MySQL's START TRANSACTION implicitly commits a previous
                // transaction. Never let the runner's history transaction
                // silently commit a self-managed script's unfinished work.
                if (connection is MySqlConnection)
                    await RequireMySqlExternalBoundaryAsync(connection,ct);
                if (await IdentityAsync(connection,ct) != state.Identity)
                    throw new InvalidOperationException("Database identity changed.");
            }
            await using var tx = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead,ct);
            try
            {
                if (!external) await ExecuteAsync(migration,tx);
                if (await RecordAsync(migration,tx) != 1) throw new InvalidOperationException("Unexpected migration history.");
                await CompleteReceiptAsync(connection,step,StepStates.Committed,ct,tx);
            }
            catch (Exception ex) when (!external && ex is not MigrationOutcomeUnknownException)
            {
                await tx.RollbackAsync(CancellationToken.None);
                await CompleteReceiptAsync(connection,step,StepStates.Failed,CancellationToken.None);
                throw new RolledBackException();
            }
            await tx.CommitAsync(ct);
        }

        async Task SimulateAsync()
        {
            var ids = new List<Guid>();
            await using var tx = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead,ct);
            var outcome = StepStates.Failed;
            try
            {
                if (todo.Count > 0 && !await connection.ExecuteScalarAsync<bool>(Cmd("SELECT pg_catalog.to_regclass('public.__schema_migrations') IS NOT NULL",ct,tx:tx)))
                    await EnsureAsync(connection,ct,tx);
                foreach (var migration in todo)
                {
                    if (observer?.BeforeStep is not null) await observer.BeforeStep();
                    if (observer is not null) ids.Add(await observer.Start(migration,direction,state.Identity));
                    await ExecuteAsync(migration,tx);
                    await RecordAsync(migration,tx);
                }
                if (validate is not null) await validate("Post",connection,tx,ct);
                outcome = StepStates.Simulated;
            }
            catch (MigrationOutcomeUnknownException) { outcome=StepStates.NeedsReconciliation; throw; }
            finally
            {
                try { await tx.RollbackAsync(CancellationToken.None); }
                catch
                {
                    outcome=StepStates.NeedsReconciliation;
                    throw new MigrationOutcomeUnknownException("Simulation rollback could not be confirmed.",new InvalidOperationException());
                }
                finally
                {
                    foreach (var id in ids) await observer!.Finish(id,outcome,null);
                }
            }
        }
    }

    internal static async Task RequireMySqlExternalBoundaryAsync(DbConnection connection, CancellationToken ct)
    {
        if (await connection.ExecuteScalarAsync<int>(Cmd("SELECT @@session.autocommit",ct)) != 1)
            throw new InvalidOperationException("The external script changed session autocommit.");
        // With autocommit on and no transaction, SAVEPOINT has no effect and
        // RELEASE reports error 1305. If the savepoint survives, a transaction
        // is active and the receipt must remain uncertain.
        var marker = "sqldeploy_boundary_" + Guid.NewGuid().ToString("N");
        await connection.ExecuteAsync(Cmd("SAVEPOINT " + marker,ct));
        try { await connection.ExecuteAsync(Cmd("RELEASE SAVEPOINT " + marker,ct)); }
        catch (MySqlException ex) when (ex.Number == 1305) { return; }
        throw new InvalidOperationException("The external script left a transaction open.");
    }

    private sealed class RolledBackException : Exception;
}
