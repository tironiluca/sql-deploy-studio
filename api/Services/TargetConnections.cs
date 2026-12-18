using System.Data.Common;
using Microsoft.Data.SqlClient;
using MySqlConnector;
using Npgsql;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

internal static class TargetConnections
{
    internal const string InvalidSettings = "Use a single TCP host, valid port, username, password and supported TLS mode for this engine.";

    // Rebuild native settings from an allowlist. In particular, never accept local
    // file paths, passfiles, client keys, socket endpoints or LOCAL INFILE.
    internal static DbConnection Create(string engine, string value, int? timeoutLimit = null)
    {
        if (engine == DatabaseEngines.SqlServer)
            return new SqlConnection(timeoutLimit is int seconds
                ? new SqlConnectionStringBuilder(value) { ConnectTimeout = seconds }.ConnectionString : value);

        if (!DatabaseEngines.IsSupported(engine) || value.Length > 8192) throw new ArgumentException(InvalidSettings);
        var pg = engine == DatabaseEngines.PostgreSql;
        var options = new DbConnectionStringBuilder { ConnectionString = value };
        string Take(string key, string fallback = "")
        {
            if (!options.TryGetValue(key, out var item)) return fallback;
            options.Remove(key);
            return item.ToString() ?? "";
        }
        var host = Take(pg ? "Host" : "Server").Trim();
        var user = Take(pg ? "Username" : "User ID");
        var password = Take("Password");
        var database = Take("Database");
        var tls = Take("SSL Mode", "VerifyFull").ToLowerInvariant();
        if (!int.TryParse(Take("Port", pg ? "5432" : "3306"), out var port) || port is < 1 or > 65535
            || !int.TryParse(Take(pg ? "Timeout" : "Connection Timeout", "15"), out var timeout) || timeout is < 1 or > 120
            || Uri.CheckHostName(host) == UriHostNameType.Unknown || string.IsNullOrWhiteSpace(user)
            || password.Length == 0 || options.Count > 0 || tls is not ("verifyfull" or "require" or "required" or "disable" or "disabled"))
            throw new ArgumentException(InvalidSettings);
        timeout = Math.Min(timeout, timeoutLimit ?? 120);
        if (pg)
        {
            var builder = new NpgsqlConnectionStringBuilder
            {
                Host = host, Port = port, Username = user, Password = password,
                Database = database.Length == 0 ? "postgres" : database, Timeout = timeout, Pooling = false,
                GssEncryptionMode = GssEncryptionMode.Disable,
                RequireAuth = "ScramSHA256,MD5,Password",
                SslMode = tls switch { "verifyfull" => SslMode.VerifyFull, "require" or "required" => SslMode.Require, _ => SslMode.Disable }
            };
            return new NpgsqlConnection(builder.ConnectionString);
        }
        var mysql = new MySqlConnectionStringBuilder
        {
            Server = host, Port = (uint)port, UserID = user, Password = password, Database = database,
            ConnectionTimeout = (uint)timeout, Pooling = false, AllowLoadLocalInfile = false, AllowUserVariables = true,
            SslMode = tls switch { "verifyfull" => MySqlSslMode.VerifyFull, "require" or "required" => MySqlSslMode.Required, _ => MySqlSslMode.Disabled }
        };
        return new MySqlConnection(mysql.ConnectionString);
    }

    internal static bool Valid(string engine, string? replacement)
    {
        if (!DatabaseEngines.IsSupported(engine)) return false;
        if (engine == DatabaseEngines.SqlServer || string.IsNullOrWhiteSpace(replacement)) return true;
        try { using var connection = Create(engine, replacement); return true; }
        catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException) { return false; }
    }

    internal static (string? Server, string? Database) Endpoint(string engine, string value)
    {
        if (engine == DatabaseEngines.SqlServer) return ConnectionMetadata.Parse(value);
        using var connection = Create(engine, value);
        if (connection is NpgsqlConnection)
        {
            var pg = new NpgsqlConnectionStringBuilder(connection.ConnectionString);
            return ($"{pg.Host}:{pg.Port}", pg.Database);
        }
        var mysql = new MySqlConnectionStringBuilder(connection.ConnectionString);
        return ($"{mysql.Server}:{mysql.Port}", mysql.Database.Length == 0 ? null : mysql.Database);
    }
}
