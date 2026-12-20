using System.Data;
using System.Data.Common;
using System.Text.Json;
using System.Text.RegularExpressions;
using MySqlConnector;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

internal static class NativeSql
{
    internal static string Quote(string engine, string name)
    {
        var delimiter = engine switch
        {
            DatabaseEngines.PostgreSql => "\"",
            DatabaseEngines.MySql => "`",
            _ => throw new UnsupportedEngineException()
        };
        return delimiter + name.Replace(delimiter, delimiter + delimiter, StringComparison.Ordinal) + delimiter;
    }

    // The native read endpoints accept a conservative SELECT subset. Reject
    // ambiguous SQL modes and executable comments. Enforce a second boundary
    // with an engine-managed read-only transaction on an unpooled connection.
    internal static bool IsSelect(string? sql)
    {
        if (string.IsNullOrWhiteSpace(sql) || sql.Length > 20_000) return false;
        var text = sql.Trim().TrimEndOnce();
        if (text.IndexOfAny([';', '\\', '$', '#', '\0']) >= 0 || text.Contains("/*") || text.Contains("--") || text.Contains(":=")) return false;
        if (!Regex.IsMatch(text, @"^SELECT\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return false;
        if (Regex.IsMatch(text, @"\b(INTO|OUTFILE|DUMPFILE|FOR|LOCK|UPDATE|DELETE|INSERT|CREATE|CALL|EXECUTE|ALTER|DROP|SET|PROCEDURE|LOAD|COPY|DO|NEXTVAL|SETVAL)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)) return false;
        // Do not invoke arbitrary user routines or filesystem/session functions.
        foreach (Match call in Regex.Matches(text, @"([\w.]+|\S)\s*\("))
        {
            if (call.Index > 0 && text[..call.Index].TrimEnd().EndsWith('.')) return false;
            if (call.Groups[1].Value.ToUpperInvariant() is not ("COUNT" or "MIN" or "MAX" or "SUM" or "AVG" or "COALESCE"
                or "LOWER" or "UPPER" or "LENGTH" or "ROUND" or "IN" or "WHERE" or "AND" or "OR" or "SELECT" or "FROM"))
                return false;
        }
        return true;
    }

    private static string TrimEndOnce(this string sql) => sql.EndsWith(';') ? sql[..^1] : sql;

    internal static async Task<DbTransaction> BeginReadAsync(DbConnection connection, CancellationToken ct)
    {
        if (connection is MySqlConnection mysql)
            return await mysql.BeginTransactionAsync(IsolationLevel.RepeatableRead, true, ct);
        var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        try
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SET TRANSACTION READ ONLY";
            await command.ExecuteNonQueryAsync(ct);
            return transaction;
        }
        catch { await transaction.DisposeAsync(); throw; }
    }

    internal static (string Sql, BoundSqlParameter[] Values) Bind(string engine, string sql, ReleaseParameter[] definitions,
        Dictionary<string, JsonElement>? supplied)
    {
        if (definitions.Length == 0 && !(supplied?.Count > 0)) return (sql, []);
        QuerySqlParameters.ValidateTemplate("", definitions);
        if (definitions.Any(d => d.Required && supplied?.GetValueOrDefault(d.Name).ValueKind is null or JsonValueKind.Null or JsonValueKind.Undefined))
            throw new InvalidOperationException("Provide all required SQL parameters.");
        var (values, identifiers) = TypedSqlParameters.Bind(definitions, supplied);
        if (identifiers.Count == 0) return (sql, values);
        return (RenderIdentifiers(engine, sql, identifiers), values);
    }

    internal static string RenderIdentifiers(string engine, string sql, IReadOnlyDictionary<string,string> identifiers)
    {
        // Only a single, portable identifier per placeholder. Value parameters
        // are always sent through the provider and never interpolated here.
        if (!sql.Contains("{{") && !sql.Contains("}}")) return sql;
        // Never substitute in a literal, delimited identifier, or comment.
        // SQL modes can disagree about backslash escaping, so reject ambiguous
        // scripts containing identifier placeholders and backward slashes.
        if (sql.Contains('\\')) throw new InvalidOperationException("Identifier placeholders cannot be combined with backslash escapes.");
        var pattern = engine == DatabaseEngines.PostgreSql
            ? @"(?<quoted>--[^\r\n]*|/\*(?:[^*]|\*(?!/))*\*/|'(?:''|[^'])*'|""(?:""""|[^""])*""|(?<tag>\$(?:[a-zA-Z_][a-zA-Z_0-9]*)?\$)[\s\S]*?\k<tag>)|\{\{(?<name>[A-Za-z_][A-Za-z0-9_]*)\}\}"
            : @"(?<quoted>--[^\r\n]*|\#[^\r\n]*|/\*(?:[^*]|\*(?!/))*\*/|'(?:''|[^'])*'|""(?:""""|[^""])*""|`(?:``|[^`])*`)|\{\{(?<name>[A-Za-z_][A-Za-z0-9_]*)\}\}";
        // Nested PG comments can make a regular token boundary ambiguous.
        // Fail closed rather than substitute an apparent code token within one.
        if (engine == DatabaseEngines.PostgreSql && Regex.IsMatch(sql, @"/\*(?:(?!\*/)[\s\S])*?/\*"))
            throw new InvalidOperationException("Identifier placeholders cannot be combined with nested comments.");
        var rendered = Regex.Replace(sql, pattern, match =>
        {
            if (match.Groups["quoted"].Success) return match.Value;
            if (!identifiers.TryGetValue(match.Groups["name"].Value, out var value)
                || !Regex.IsMatch(value, @"^[A-Za-z_][A-Za-z0-9_]{0,62}\z"))
                throw new InvalidOperationException("Use one identifier of up to 63 ASCII letters, digits and underscores.");
            return Quote(engine, value);
        });
        if (rendered.Contains("{{") || rendered.Contains("}}")) throw new InvalidOperationException("Use identifier placeholders only as unquoted SQL identifiers.");
        return rendered;
    }

    internal static void AddParameters(DbCommand command, IEnumerable<BoundSqlParameter> parameters)
    {
        foreach (var bound in parameters)
        {
            var converted = TypedSqlParameters.Create(bound);
            var parameter = command.CreateParameter();
            parameter.ParameterName = converted.ParameterName;
            parameter.DbType = converted.DbType;
            parameter.Value = converted.Value is DateTime time ? DateTime.SpecifyKind(time, DateTimeKind.Unspecified) : converted.Value;
            command.Parameters.Add(parameter);
        }
    }
}
