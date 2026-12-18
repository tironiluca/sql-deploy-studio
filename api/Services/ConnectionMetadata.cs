using Microsoft.Data.SqlClient;
using System.Text.RegularExpressions;

namespace SqlDeploy.Api.Services;

public sealed record ConnectionContext(Guid EntryId, string? ProfileName, string? Server, string? Database, string? HeaderColor, string? ServerAlias = null);

public static partial class ConnectionMetadata
{
    [GeneratedRegex("^#[0-9a-fA-F]{6}$")]
    private static partial Regex ColorPattern();
    public static bool ValidColor(string? color) => color is null or "" || ColorPattern().IsMatch(color);
    public static string? Color(string? color) => !string.IsNullOrEmpty(color) && ValidColor(color) ? color.ToUpperInvariant() : null;

    // A friendly label that groups connections instead of the raw server name. It is display text only.
    public const int ServerAliasMaxLength = 100;
    public static bool ValidServerAlias(string? alias) => alias is null || alias.Trim().Length <= ServerAliasMaxLength && !alias.Any(char.IsControl);
    public static string? ServerAlias(string? alias) => !string.IsNullOrWhiteSpace(alias) && ValidServerAlias(alias) ? alias.Trim() : null;

    // Only endpoint fields leave the encrypted credential store. Never expose a
    // connection string, login, password, or arbitrary builder key/value pairs.
    public static (string? Server, string? Database) Parse(string connectionString)
    {
        try {
            var builder = new SqlConnectionStringBuilder(connectionString);
            var server = builder.DataSource.Trim().ToLowerInvariant();
            server = Regex.Replace(server, @"\s*([\\,])\s*", "$1");
            return (server.Length == 0 ? null : server, string.IsNullOrWhiteSpace(builder.InitialCatalog) ? null : builder.InitialCatalog.Trim());
        } catch (ArgumentException) { return (null, null); }
    }
}
