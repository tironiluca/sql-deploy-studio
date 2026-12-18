using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

// Saved assets contain definitions only. Values exist only in the execution request.
public static class QuerySqlParameters
{
    internal static HashSet<string> Variables(string sql)
        => new TSql160Parser(true).GetTokenStream(new StringReader(sql), out _)
            .Where(token => token.TokenType == TSqlTokenType.Variable)
            .Select(token => token.Text).ToHashSet(StringComparer.OrdinalIgnoreCase);

    public static void ValidateTemplate(string sql, ReleaseParameter[] definitions)
    {
        if (definitions.Length > 100 || definitions.Any(p => p is null || p.Name is null
            || !Regex.IsMatch(p.Name, "^[A-Za-z_][A-Za-z0-9_]{0,127}\\z")
            || !ReleaseService.ParameterTypes.Contains(p.Type) || p.Identifier && p.Type != "NVarChar")
            || definitions.Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != definitions.Length)
            throw new InvalidOperationException("Use up to 100 unique SQL parameter names and supported types. Identifiers use NVarChar.");
        Render(sql, definitions, null);
    }

    public static (string Sql, BoundSqlParameter[] Values) Bind(string sql, ReleaseParameter[] definitions, Dictionary<string, JsonElement>? supplied)
    {
        ValidateTemplate(sql, definitions);
        foreach (var definition in definitions.Where(p => p.Required || p.Identifier))
            if (supplied?.TryGetValue(definition.Name, out var value) != true || value.ValueKind == JsonValueKind.Null)
                throw new InvalidOperationException($"Parameter {definition.Name} is required.");
        var (values, identifiers) = TypedSqlParameters.Bind(definitions, supplied);
        return (Render(sql, definitions, identifiers), values);
    }

    private static string Render(string sql, ReleaseParameter[] definitions, IReadOnlyDictionary<string, string>? identifiers)
    {
        var output = new StringBuilder(sql.Length);
        for (var i = 0; i < sql.Length;) {
            var start = i;
            if (sql[i] is '\'' or '"' or '[') {
                var end = sql[i] == '[' ? ']' : sql[i];
                i++;
                while (i < sql.Length) {
                    if (sql[i++] != end) continue;
                    if (i < sql.Length && sql[i] == end) { i++; continue; }
                    break;
                }
            } else if (sql.AsSpan(i).StartsWith("--", StringComparison.Ordinal)) {
                while (i < sql.Length && sql[i] != '\n') i++;
            } else if (sql.AsSpan(i).StartsWith("/*", StringComparison.Ordinal)) {
                i += 2; var depth = 1;
                while (i < sql.Length && depth > 0) {
                    if (sql.AsSpan(i).StartsWith("/*", StringComparison.Ordinal)) { depth++; i += 2; }
                    else if (sql.AsSpan(i).StartsWith("*/", StringComparison.Ordinal)) { depth--; i += 2; }
                    else i++;
                }
            }
            if (i > start) {
                var token = sql[start..i];
                // Only a defined identifier's {{name}} is a misplaced placeholder: braces are
                // ordinary text in strings and comments, e.g. JSON such as {"a": {"b": 1}}.
                if (definitions.Any(p => p.Identifier && token.Contains("{{" + p.Name + "}}", StringComparison.Ordinal)))
                    throw new InvalidOperationException("Identifier placeholders must be outside quoted names, strings and comments.");
                output.Append(token); continue;
            }
            if (sql.AsSpan(i).StartsWith("{{", StringComparison.Ordinal)) {
                var end = sql.IndexOf("}}", i + 2, StringComparison.Ordinal);
                var name = end < 0 ? "" : sql[(i + 2)..end];
                if (!definitions.Any(p => p.Identifier && p.Name == name))
                    throw new InvalidOperationException("SQL contains an unresolved identifier placeholder.");
                output.Append(identifiers is null ? "[identifier]" : "[" + identifiers[name].Replace("]", "]]", StringComparison.Ordinal) + "]");
                i = end + 2; continue;
            }
            if (sql.AsSpan(i).StartsWith("}}", StringComparison.Ordinal)) throw new InvalidOperationException("SQL contains an unresolved placeholder.");
            if (sql[i] == '@') {
                i++;
                var system = i < sql.Length && sql[i] == '@';
                if (system) i++;
                var nameStart = i;
                while (i < sql.Length && (char.IsAsciiLetterOrDigit(sql[i]) || sql[i] == '_')) i++;
                var name = sql[nameStart..i];
                if (!system && definitions.Any(p => p.Identifier && p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException("Identifier parameters use {{name}}, not @name.");
                // Unbound @names may be local variables, procedure arguments or
                // OUTPUT parameters. SQL Server validates their declarations.
                output.Append(sql[start..i]); continue;
            }
            output.Append(sql[i++]);
        }
        return output.ToString();
    }
}
