using Xunit;

namespace SqlDeploy.Api.Tests;

// A green unit-test run without a SQL Server is not live-engine evidence.
// These attributes mark the tests skipped at discovery, rather than returning
// successfully from their bodies. Qualification mode supplies a disposable
// SQL Server (never a production server) and selects the SqlServer trait.
public sealed class SqlServerFactAttribute : FactAttribute
{
    public SqlServerFactAttribute() => Skip = SqlServerQualification.SkipReason;
}

public sealed class SqlServerTheoryAttribute : TheoryAttribute
{
    public SqlServerTheoryAttribute() => Skip = SqlServerQualification.SkipReason;
}

// Also needs SQL logins, which LocalDB and other Windows-only servers do not accept.
public sealed class SqlServerLoginFactAttribute : FactAttribute
{
    public SqlServerLoginFactAttribute() => Skip = SqlServerQualification.SkipReason
        ?? (new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(SqlServerQualification.Connection).IntegratedSecurity ? "Requires a server that accepts SQL logins." : null);
}

internal static class SqlServerQualification
{
    internal const string Variable = "SQLDEPLOY_TEST_SQL_CONNECTION";
    internal static string? SkipReason => string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(Variable))
        ? "Requires SQLDEPLOY_TEST_SQL_CONNECTION on a disposable SQL Server." : null;

    // Fail if discovery found a connection but execution lost the variable.
    internal static string Connection => Environment.GetEnvironmentVariable(Variable) is { } value && !string.IsNullOrWhiteSpace(value)
        ? value : throw new InvalidOperationException("The disposable SQL Server qualification connection is not configured at execution.");
}
