using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

// Both interactive endpoints must classify access and choose the driver in the
// same way. Native scripts keep write access outside guarded comparison mode.
internal sealed class InteractiveQuery(string engine, string sql, BoundSqlParameter[] parameters, bool compare = false)
{
    internal bool ReadOnly { get; } = engine == DatabaseEngines.SqlServer ? ReadOnlySqlGuard.IsSingleQuery(sql) : compare && NativeSql.IsSelect(sql);
    internal string Purpose => ReadOnly ? "Read" : "Write";

    internal Task<SqlQueryScriptResult> ExecuteAsync(SqlExecutor executor, string connection,
        CancellationToken ct, Func<SqlBatchOutcome, Task>? batchCompleted = null) => engine switch
    {
        DatabaseEngines.SqlServer when ReadOnly =>
            executor.ExecuteReadOnlyQueryWithOutcomeAsync(connection, sql, parameters, ct, batchCompleted),
        DatabaseEngines.SqlServer =>
            executor.ExecuteQueryScriptAsync(connection, sql, parameters, ct, batchCompleted),
        DatabaseEngines.PostgreSql or DatabaseEngines.MySql =>
            NativeQuery.ExecuteAsync(engine, connection, sql, ct, batchCompleted, parameters, ReadOnly),
        _ => throw new UnsupportedEngineException()
    };
}
