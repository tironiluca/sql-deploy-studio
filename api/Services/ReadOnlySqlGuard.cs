using System.Text;
using System.Text.RegularExpressions;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SqlDeploy.Api.Services {
  // Conservative keyword validation for rollback-only reads in Explorer/MCP.
  // Interactive queries additionally parse the statement shape before choosing
  // read access; other SQL requires write access and uses the script executor.
  public static class ReadOnlySqlGuard {
    // Interactive queries route everything else through the full script executor
    // with write access. Semicolons are optional in T-SQL, so the keyword guard
    // alone cannot distinguish a single SELECT from multiple statements or GO.
    public static bool IsSingleQuery(string sql) {
      if (!TryValidate(sql, out _)) return false;
      var parsed = new TSql160Parser(true).Parse(new StringReader(sql), out var errors);
      return errors.Count == 0 && parsed is TSqlScript { Batches.Count: 1 } script
        && script.Batches[0].Statements is { Count: 1 } statements && statements[0] is SelectStatement
        && !script.ScriptTokenStream.Any(token => token.TokenType == TSqlTokenType.Go);
    }

    private static readonly string[] ForbiddenKeywords = {
      "INSERT", "UPDATE", "DELETE", "MERGE", "DROP", "ALTER", "CREATE", "TRUNCATE",
      "EXEC", "EXECUTE", "GRANT", "REVOKE", "DENY", "BACKUP", "RESTORE", "SHUTDOWN",
      "DBCC", "BULK", "OPENROWSET", "OPENDATASOURCE", "OPENQUERY", "INTO", "SP_", "XP_"
    };

    public static bool TryValidate(string? sql, out string error) {
      error = "";
      if (string.IsNullOrWhiteSpace(sql)) { error = "SQL is required."; return false; }
      if (sql.Length > 20000) { error = "Query is too long (max 20,000 characters)."; return false; }

      var trimmed = sql.Trim();
      if (trimmed.EndsWith(";")) trimmed = trimmed[..^1].TrimEnd();

      // Blank out string literals, quoted identifiers and comments before
      // scanning, so e.g. a literal like 'SELECT ; DROP' or a column named
      // [into] can't trip (or dodge) the checks below - only real SQL tokens
      // are inspected.
      var stripped = StripLiteralsAndComments(trimmed);

      if (stripped.Contains(';')) {
        error = "Only a single SELECT statement is allowed (no semicolons / multiple statements).";
        return false;
      }
      if (!Regex.IsMatch(stripped, @"^\s*(SELECT|WITH)\b", RegexOptions.IgnoreCase)) {
        error = "Only SELECT statements (optionally starting with a WITH … CTE) are allowed.";
        return false;
      }
      foreach (var kw in ForbiddenKeywords) {
        if (Regex.IsMatch(stripped, $@"\b{Regex.Escape(kw)}\b", RegexOptions.IgnoreCase)) {
          error = $"'{kw}' is not allowed in a read-only query.";
          return false;
        }
      }
      return true;
    }

    private static string StripLiteralsAndComments(string sql) {
      var sb = new StringBuilder(sql.Length);
      var i = 0;
      while (i < sql.Length) {
        var c = sql[i];
        // A string, "name" or [name] runs to its closing character; a doubled
        // closer is an escape. Whatever is inside - --, /*, ', ; - is not SQL.
        if (c == '\'' || c == '"' || c == '[') {
          var closer = c == '[' ? ']' : c;
          sb.Append(' '); i++;
          while (i < sql.Length) {
            if (sql[i] == closer && i + 1 < sql.Length && sql[i + 1] == closer) { i += 2; continue; }
            if (sql[i] == closer) { i++; break; }
            i++;
          }
          continue;
        }
        // A keyword in a parameter name (for example @update) is not a command.
        if (c == '@') {
          sb.Append(' '); i++;
          if (i < sql.Length && sql[i] == '@') i++;
          while (i < sql.Length && (char.IsAsciiLetterOrDigit(sql[i]) || sql[i] == '_')) i++;
          continue;
        }
        if (c == '-' && i + 1 < sql.Length && sql[i + 1] == '-') {
          // SQL Server ends a -- comment at a lone CR as well as at LF.
          while (i < sql.Length && sql[i] != '\n' && sql[i] != '\r') { sb.Append(' '); i++; }
          continue;
        }
        if (c == '/' && i + 1 < sql.Length && sql[i + 1] == '*') {
          sb.Append(' '); i += 2;
          while (i + 1 < sql.Length && !(sql[i] == '*' && sql[i + 1] == '/')) { sb.Append(' '); i++; }
          if (i + 1 < sql.Length) { sb.Append(' '); i += 2; }
          continue;
        }
        sb.Append(c); i++;
      }
      return sb.ToString();
    }
  }
}
