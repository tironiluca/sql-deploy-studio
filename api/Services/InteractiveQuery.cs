using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

// Both interactive endpoints must classify access and choose the driver in the
// same way. Only T-SQL can be checked by the rollback-only SELECT guard.
internal sealed class InteractiveQuery(string engine, string sql, BoundSqlParameter[] parameters)
{
    internal bool ReadOnly { get; } = engine == DatabaseEngines.SqlServer && ReadOnlySqlGuard.IsSingleQuery(sql);
    internal string Purpose => ReadOnly ? "Read" : "Write";

    internal Task<SqlQueryScriptResult> ExecuteAsync(SqlExecutor executor, string connection,
        CancellationToken ct, Func<SqlBatchOutcome, Task>? batchCompleted = null) => engine switch
    {
        DatabaseEngines.SqlServer when ReadOnly =>
            executor.ExecuteReadOnlyQueryWithOutcomeAsync(connection, sql, parameters, ct, batchCompleted),
        DatabaseEngines.SqlServer =>
            executor.ExecuteQueryScriptAsync(connection, sql, parameters, ct, batchCompleted),
        DatabaseEngines.PostgreSql or DatabaseEngines.MySql =>
            NativeQuery.ExecuteAsync(engine, connection, sql, ct, batchCompleted),
        _ => throw new UnsupportedEngineException()
    };
}
