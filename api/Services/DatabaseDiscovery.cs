using Dapper;
using SqlDeploy.Api.Models;
using Microsoft.Data.SqlClient;

namespace SqlDeploy.Api.Services;

public sealed record DiscoveredDatabase(string Name, string? Edition, string? ServiceObjective, string? ElasticPoolName);
public sealed record DatabaseDiscoveryResult(string Engine, string CurrentDatabase, bool CurrentDatabaseOnly,
    bool Truncated, IReadOnlyList<DiscoveredDatabase> Databases);

internal static class DatabaseDiscovery
{
    private const int DatabaseLimit = 250;
    private const int CommandTimeout = 8;

    internal static async Task<DatabaseDiscoveryResult> DiscoverNativeAsync(string engine, string value, CancellationToken ct)
    {
        var (label, sql) = engine switch
        {
            DatabaseEngines.PostgreSql => ("PostgreSQL", """
                SELECT datname FROM pg_catalog.pg_database
                WHERE datallowconn AND NOT datistemplate AND has_database_privilege(oid, 'CONNECT')
                ORDER BY datname LIMIT @limit
                """),
            DatabaseEngines.MySql => ("MySQL", """
                SELECT SCHEMA_NAME FROM information_schema.SCHEMATA
                WHERE SCHEMA_NAME NOT IN ('information_schema', 'performance_schema', 'mysql', 'sys')
                ORDER BY SCHEMA_NAME LIMIT @limit
                """),
            _ => throw new ArgumentException("Unsupported database engine.")
        };
        await using var connection = TargetConnections.Create(engine, value, CommandTimeout);
        await connection.OpenAsync(ct);
        var names = (await connection.QueryAsync<string>(new CommandDefinition(sql, new { limit = DatabaseLimit + 1 },
            commandTimeout: CommandTimeout, cancellationToken: ct))).AsList();
        return new(label, connection.Database, false, names.Count > DatabaseLimit,
            names.Take(DatabaseLimit).Select(name => new DiscoveredDatabase(name, null, null, null)).ToArray());
    }

    internal static SqlConnectionStringBuilder ConnectionSettings(string connectionString)
    {
        var source = new SqlConnectionStringBuilder(connectionString);
        if (string.IsNullOrWhiteSpace(source.DataSource))
            throw new ArgumentException("Enter a server.");
        if (source.Authentication is not (SqlAuthenticationMethod.NotSpecified
            or SqlAuthenticationMethod.SqlPassword or SqlAuthenticationMethod.ActiveDirectoryServicePrincipal))
            throw new ArgumentException("Use SQL login, Windows service authentication, or an Entra service principal for discovery.");

        var entra = source.Authentication == SqlAuthenticationMethod.ActiveDirectoryServicePrincipal;
        if (!source.IntegratedSecurity && string.IsNullOrWhiteSpace(source.UserID))
            throw new ArgumentException(entra ? "Enter the Entra application client ID." : "Enter the SQL login name.");

        return new SqlConnectionStringBuilder
        {
            DataSource = source.DataSource,
            InitialCatalog = source.InitialCatalog,
            IntegratedSecurity = source.IntegratedSecurity,
            Authentication = source.Authentication,
            UserID = source.IntegratedSecurity ? "" : source.UserID,
            Password = source.IntegratedSecurity ? "" : source.Password,
            Encrypt = entra ? SqlConnectionEncryptOption.Mandatory : source.Encrypt,
            TrustServerCertificate = !entra && source.TrustServerCertificate,
            ConnectTimeout = Math.Clamp(source.ConnectTimeout, 1, CommandTimeout),
            ConnectRetryCount = 0,
            Pooling = false,
        };
    }

    internal static string EngineName(int edition) => edition switch
    {
        5 => "Azure SQL Database",
        8 => "Azure SQL Managed Instance",
        1 or 2 or 3 or 4 or 9 => "SQL Server",
        _ => "SQL Database Engine",
    };

    internal static async Task<DatabaseDiscoveryResult> DiscoverAsync(SqlConnectionStringBuilder settings, CancellationToken ct)
    {
        await using var connection = new SqlConnection(settings.ConnectionString);
        await connection.OpenAsync(ct);
        var engine = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT CONVERT(int, SERVERPROPERTY('EngineEdition'))", commandTimeout: CommandTimeout, cancellationToken: ct));
        var current = connection.Database;
        if (engine != 5 || current.Equals("master", StringComparison.OrdinalIgnoreCase))
            return await ReadCatalogAsync(connection, engine, current, currentDatabaseOnly: false, ct);

        var masterSettings = new SqlConnectionStringBuilder(settings.ConnectionString) { InitialCatalog = "master" };
        await using var master = new SqlConnection(masterSettings.ConnectionString);
        try { await master.OpenAsync(ct); }
        catch (SqlException) when (!ct.IsCancellationRequested)
        {
            return await ReadCatalogAsync(connection, engine, current, currentDatabaseOnly: true, ct);
        }
        var catalog = await ReadCatalogAsync(master, engine, current, currentDatabaseOnly: false, ct);
        return catalog.Databases.Count == 0
            ? await ReadCatalogAsync(connection, engine, current, currentDatabaseOnly: true, ct)
            : catalog;
    }

    private static async Task<DatabaseDiscoveryResult> ReadCatalogAsync(SqlConnection connection, int engine,
        string currentDatabase, bool currentDatabaseOnly, CancellationToken ct)
    {
        const string catalogSql = """
            SELECT TOP (@limit) name FROM sys.databases
            WHERE state = 0 AND name NOT IN (N'master', N'model', N'msdb', N'tempdb')
                AND (@currentOnly = 0 OR database_id = DB_ID())
            ORDER BY name
            """;
        var names = (await connection.QueryAsync<string>(new CommandDefinition(catalogSql,
            new { limit = DatabaseLimit + 1, currentOnly = currentDatabaseOnly },
            commandTimeout: CommandTimeout, cancellationToken: ct))).AsList();
        var objectives = engine == 5 && names.Count > 0
            ? await ReadAzureObjectivesAsync(connection, names.Take(DatabaseLimit).ToArray(), ct)
            : new Dictionary<string, DiscoveredDatabase>(StringComparer.Ordinal);
        return new(EngineName(engine), currentDatabase, currentDatabaseOnly, names.Count > DatabaseLimit,
            names.Take(DatabaseLimit).Select(name => objectives.GetValueOrDefault(name) ?? new(name, null, null, null)).ToArray());
    }

    private static async Task<Dictionary<string, DiscoveredDatabase>> ReadAzureObjectivesAsync(
        SqlConnection connection, string[] names, CancellationToken ct)
    {
        const string sql = """
            SELECT d.name AS Name, o.edition AS Edition, o.service_objective AS ServiceObjective,
                o.elastic_pool_name AS ElasticPoolName
            FROM sys.database_service_objectives o JOIN sys.databases d ON d.database_id = o.database_id
            WHERE d.name IN @names
            """;
        try
        {
            var results = await connection.QueryAsync<DiscoveredDatabase>(new CommandDefinition(sql, new { names },
                commandTimeout: CommandTimeout, cancellationToken: ct));
            return results.ToDictionary(item => item.Name, StringComparer.Ordinal);
        }
        catch (SqlException) when (!ct.IsCancellationRequested)
        {
            return new(StringComparer.Ordinal);
        }
    }
}
