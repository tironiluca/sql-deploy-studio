namespace SqlDeploy.Api.Models;

public static class DatabaseEngines
{
    public const string SqlServer = "sqlserver";
    public const string PostgreSql = "postgresql";
    public const string MySql = "mysql";

    public static bool IsSupported(string engine) => engine is SqlServer or PostgreSql or MySql;

    public static void RequireSupported(string engine, bool allowNative)
    {
        if (!IsSupported(engine) || !allowNative && engine != SqlServer) throw new UnsupportedEngineException();
    }

    public static void RequireSqlServer(string engine)
    {
        if (engine != SqlServer) throw new UnsupportedEngineException();
    }
}

public sealed class UnsupportedEngineException() : InvalidOperationException("This operation requires a SQL Server connection.");
