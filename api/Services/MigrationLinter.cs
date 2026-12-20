using System.Text;
using System.Text.RegularExpressions;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

public static class LintSeverities
{
    // High: can lose data or change something outside the target database.
    // Warning: risky or likely to surprise (locks, renames, security changes).
    // Info: worth knowing, routine in many scripts.
    public const string High = "High";
    public const string Warning = "Warning";
    public const string Info = "Info";

    public static int Rank(string severity) => severity switch { High => 3, Warning => 2, Info => 1, _ => 0 };
}

// Line is 1-based within the Up or Down script the finding belongs to, not the file.
public sealed record MigrationFinding(string Severity, string Code, string Message, int? Line = null);

// Advisory static checks over a migration script. This is a text heuristic, not
// a T-SQL parser: it blanks comments, string literals and identifier contents
// first so keywords inside them are ignored, then looks for risky statements.
// It exists to point a reviewer at the lines worth reading; it never blocks.
public static class MigrationLinter
{
    private const RegexOptions Ci = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    public static IReadOnlyList<MigrationFinding> Analyze(Migration migration, string engine = DatabaseEngines.SqlServer)
    {
        if (engine != DatabaseEngines.SqlServer)
        {
            var native = AnalyzeNativeDirection(migration, engine, "Up").ToList();
            if (!string.IsNullOrWhiteSpace(migration.DownSql))
                native.AddRange(AnalyzeNativeDirection(migration, engine, "Down")
                    .Where(f => f.Code is not ("NATIVE_CHECK_SCOPE" or "EXTERNAL_TRANSACTION_MODE"))
                    .Select(f => f with { Message = "(Down script) " + f.Message }));
            return native;
        }
        var findings = new List<MigrationFinding>();
        if (migration.TransactionMode == MigrationTransactionMode.External)
            findings.Add(new(LintSeverities.High, "EXTERNAL_TRANSACTION_MODE", "This script controls its transactions. SQL and migration history cannot share one atomic commit; transaction simulation is unavailable."));
        if (string.IsNullOrWhiteSpace(migration.UpSql))
            findings.Add(new(LintSeverities.Warning, "EMPTY_UP", "The Up script is empty, so applying this migration changes nothing but still records it as applied."));
        else
            findings.AddRange(AnalyzeScript(migration.UpSql));
        if (string.IsNullOrWhiteSpace(migration.DownSql))
            findings.Add(new(LintSeverities.Warning, "NO_DOWN", "There is no Down script: this migration cannot be rolled back, and a partial failure on other connections cannot be compensated here."));
        else
            findings.AddRange(AnalyzeScript(migration.DownSql).Select(f => f with { Message = "(Down script) " + f.Message }));
        return findings;
    }

    // Native syntax is not T-SQL. Reuse the runner's dialect/transaction checks
    // without claiming to have parsed arbitrary routines or detected data loss.
    public static IReadOnlyList<MigrationFinding> AnalyzeNativeDirection(Migration migration, string engine, string direction)
    {
        if (engine is not (DatabaseEngines.PostgreSql or DatabaseEngines.MySql))
            throw new InvalidOperationException("Choose a supported native database engine.");
        var findings = new List<MigrationFinding>();
        if (migration.TransactionMode == MigrationTransactionMode.External)
            findings.Add(new(LintSeverities.High, "EXTERNAL_TRANSACTION_MODE", "External scripts may commit independently of migration history; transaction simulation is unavailable. Review recovery before deployment."));
        if (direction == "Up" && string.IsNullOrWhiteSpace(migration.DownSql))
            findings.Add(new(LintSeverities.Warning, "NO_DOWN", "There is no Down script: this migration cannot be automatically rolled back."));
        try { NativeMigrations.ValidateScript(engine, migration, direction, DryRunMode.None); }
        catch (InvalidOperationException ex) { findings.Add(new(LintSeverities.High, "NATIVE_TRANSACTION_POLICY", ex.Message)); }
        findings.Add(new(LintSeverities.Info, "NATIVE_CHECK_SCOPE", "Native checks cover transaction policy, not full SQL syntax, permissions or data-loss risks. Review and test on a disposable database."));
        return findings;
    }

    public static IReadOnlyList<MigrationFinding> AnalyzeScript(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql)) return [];
        var text = Blank(sql);
        var findings = new List<MigrationFinding>();
        void Add(string severity, string code, string message, int index) => findings.Add(new(severity, code, message, LineOf(text, index)));

        // The first character of the name is captured (not asserted) so the optional
        // IF EXISTS cannot be backtracked away; temp tables and variables (#t, @t) are scratch space.
        foreach (Match m in Regex.Matches(text, @"\bDROP\s+TABLE\s+(?:IF\s+EXISTS\s+)?(\S)", Ci))
            if (m.Groups[1].Value is not ("#" or "@"))
                Add(LintSeverities.High, "DROP_TABLE", "Drops a table; its rows are lost.", m.Index);
        foreach (Match m in Regex.Matches(text, @"\bDROP\s+(?:DATABASE|SCHEMA)\b", Ci))
            Add(LintSeverities.High, "DROP_CONTAINER", "Drops a database or schema and everything in it.", m.Index);
        foreach (Match m in Regex.Matches(text, @"\bDROP\s+COLUMN\b", Ci))
            Add(LintSeverities.High, "DROP_COLUMN", "Drops a column; its data is lost.", m.Index);
        foreach (Match m in Regex.Matches(text, @"\bTRUNCATE\s+TABLE\b", Ci))
            Add(LintSeverities.High, "TRUNCATE", "Removes every row from a table.", m.Index);
        foreach (Match m in Regex.Matches(text, @"\b(?:xp_cmdshell|sp_configure|RECONFIGURE|SHUTDOWN|sp_addlinkedserver|sp_addlinkedsrvlogin|OPENROWSET|OPENDATASOURCE)\b", Ci))
            Add(LintSeverities.High, "SERVER_LEVEL", $"Uses {m.Value}, which acts beyond this database (server configuration, the OS, or another server).", m.Index);

        foreach (Match m in Regex.Matches(text, @"\bDROP\s+(?:INDEX|CONSTRAINT|SYNONYM|SEQUENCE|TYPE|STATISTICS)\b", Ci))
            Add(LintSeverities.Warning, "DROP_OBJECT", "Drops a schema object; confirm nothing still depends on it.", m.Index);
        foreach (Match m in Regex.Matches(text, @"\bALTER\s+COLUMN\b", Ci))
            Add(LintSeverities.Warning, "ALTER_COLUMN", "ALTER COLUMN can rewrite the table, hold a long schema lock, or truncate data.", m.Index);
        foreach (Match m in Regex.Matches(text, @"\bsp_rename\b", Ci))
            Add(LintSeverities.Warning, "RENAME", "Renames an object; code and queries that use the old name will break.", m.Index);
        foreach (Match m in Regex.Matches(text, @"\bUSE\s+[\[\w#@$]+", Ci))
            Add(LintSeverities.Warning, "USE_DATABASE", "USE switches database, so later statements may change a database other than the connected one.", m.Index);
        foreach (Match m in Regex.Matches(text, @"\bALTER\s+DATABASE\b", Ci))
            Add(LintSeverities.Warning, "ALTER_DATABASE", "Changes database-level options.", m.Index);
        foreach (Match m in Regex.Matches(text, @"\b(?:NOCHECK\s+CONSTRAINT|DISABLE\s+TRIGGER)\b", Ci))
            Add(LintSeverities.Warning, "DISABLE_CHECKS", "Disables constraint or trigger enforcement; make sure it is switched back on.", m.Index);
        foreach (Match m in Regex.Matches(text, @"\b(?:GRANT|DENY|REVOKE)\s+(?:ALL|SELECT|INSERT|UPDATE|DELETE|EXEC|EXECUTE|CONTROL|ALTER|VIEW|REFERENCES|CREATE|TAKE|IMPERSONATE|CONNECT)\b|\b(?:CREATE|ALTER|DROP)\s+(?:LOGIN|USER|ROLE)\b|\bALTER\s+AUTHORIZATION\b|\bsp_addrolemember\b", Ci))
            Add(LintSeverities.Warning, "SECURITY", "Changes permissions, users or roles.", m.Index);
        foreach (Match m in Regex.Matches(text, @"\b(?:COMMIT|ROLLBACK)\b(?:\s+(?:TRAN|TRANSACTION|WORK)\b)?", Ci))
            Add(LintSeverities.Warning, "EXPLICIT_TRANSACTION", "Explicit COMMIT/ROLLBACK makes the \"Test in a transaction\" dry run behave differently from a real Apply.", m.Index);

        foreach (Match m in Regex.Matches(text, @"\bDROP\s+(?:VIEW|PROCEDURE|PROC|FUNCTION|TRIGGER)\b", Ci))
            Add(LintSeverities.Info, "DROP_PROGRAMMABILITY", "Drops a view, procedure, function or trigger; usually recreated right after.", m.Index);

        foreach (var (code, severity, index) in FindUnfilteredWrites(text))
        {
            if (code == "DELETE_WITHOUT_WHERE")
                Add(severity, code, "DELETE has no WHERE clause and removes every row.", index);
            else
                Add(severity, code, "UPDATE has no WHERE clause and changes every row.", index);
        }

        return findings.OrderBy(f => f.Line ?? int.MaxValue).ThenByDescending(f => LintSeverities.Rank(f.Severity)).ToArray();
    }

    // The highest severity present, or null when there are no findings.
    public static string? Worst(IEnumerable<MigrationFinding> findings)
        => findings.OrderByDescending(f => LintSeverities.Rank(f.Severity)).Select(f => f.Severity).FirstOrDefault();

    private static int LineOf(string text, int index)
    {
        var line = 1;
        for (var i = 0; i < index && i < text.Length; i++) if (text[i] == '\n') line++;
        return line;
    }

    // Same length as the input, newlines kept (so offsets and line numbers still
    // line up). Comments and the insides of string literals become spaces; the
    // insides of [bracketed] and "quoted" identifiers become 'x' so they still
    // read as one name rather than as keywords.
    internal static string Blank(string sql)
    {
        var o = new StringBuilder(sql.Length);
        for (var i = 0; i < sql.Length;)
        {
            var c = sql[i];
            if (c == '-' && i + 1 < sql.Length && sql[i + 1] == '-')
            {
                while (i < sql.Length && sql[i] != '\n') { o.Append(sql[i] == '\r' ? '\r' : ' '); i++; }
            }
            else if (c == '/' && i + 1 < sql.Length && sql[i + 1] == '*')
            {
                var depth = 0;
                while (i < sql.Length)
                {
                    if (sql[i] == '/' && i + 1 < sql.Length && sql[i + 1] == '*') { depth++; o.Append("  "); i += 2; }
                    else if (sql[i] == '*' && i + 1 < sql.Length && sql[i + 1] == '/') { depth--; o.Append("  "); i += 2; if (depth == 0) break; }
                    else { o.Append(sql[i] is '\n' or '\r' ? sql[i] : ' '); i++; }
                }
            }
            else if (c == '\'') i = Skip(sql, i, '\'', ' ', o);
            else if (c == '[') i = Skip(sql, i, ']', 'x', o);
            else if (c == '"') i = Skip(sql, i, '"', 'x', o);
            else { o.Append(c); i++; }
        }
        return o.ToString();
    }

    // Copies the opening and closing delimiter, replaces everything between.
    // A doubled closing delimiter ('' or ]]) is an escaped character, not the end.
    private static int Skip(string sql, int start, char close, char fill, StringBuilder o)
    {
        o.Append(sql[start]);
        var i = start + 1;
        while (i < sql.Length)
        {
            if (sql[i] == close)
            {
                if (i + 1 < sql.Length && sql[i + 1] == close) { o.Append(fill).Append(fill); i += 2; continue; }
                o.Append(close);
                return i + 1;
            }
            o.Append(sql[i] is '\n' or '\r' ? sql[i] : fill);
            i++;
        }
        return i;
    }

    private readonly record struct Token(string Text, int Index);

    private static readonly Regex TokenRe = new(@"[A-Za-z_#@$][\w#@$.\[\]]*|\[[^\]]*\][\w.\[\]]*|[();,]|\S", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // Words that start a new statement. Hitting one at nesting depth 0 means the
    // DELETE/UPDATE being examined has ended without a WHERE clause.
    private static readonly HashSet<string> StatementStarts = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "INSERT", "UPDATE", "DELETE", "MERGE", "CREATE", "ALTER", "DROP", "TRUNCATE", "EXEC", "EXECUTE",
        "DECLARE", "SET", "IF", "BEGIN", "PRINT", "WHILE", "RETURN", "GO", "COMMIT", "ROLLBACK", "RAISERROR", "THROW", "USE",
    };
    // A DELETE/UPDATE keyword that follows one of these is not a statement: it is
    // an event list (AFTER UPDATE), a clause (ON DELETE CASCADE), a MERGE action
    // (THEN DELETE) or a permission (GRANT DELETE).
    private static readonly HashSet<string> NotAStatement = new(StringComparer.OrdinalIgnoreCase)
    {
        "THEN", "ON", ",", "OR", "AFTER", "FOR", "INSTEAD", "OF", "GRANT", "DENY", "REVOKE", "WITH",
    };

    private static IEnumerable<(string Code, string Severity, int Index)> FindUnfilteredWrites(string text)
    {
        var tokens = TokenRe.Matches(text).Select(m => new Token(m.Value, m.Index)).ToList();
        for (var i = 0; i < tokens.Count; i++)
        {
            var word = tokens[i].Text;
            var isDelete = word.Equals("DELETE", StringComparison.OrdinalIgnoreCase);
            var isUpdate = word.Equals("UPDATE", StringComparison.OrdinalIgnoreCase);
            if (!isDelete && !isUpdate) continue;
            if (i > 0 && NotAStatement.Contains(tokens[i - 1].Text)) continue;
            if (i + 1 >= tokens.Count) continue;

            var next = tokens[i + 1].Text;
            int scanFrom;
            if (isDelete)
            {
                // DELETE FROM t / DELETE t / DELETE TOP (n) ... - not DELETE AS, DELETE NO ACTION, etc.
                if (next is "(" or ")" or ";" or "," || next.Equals("AS", StringComparison.OrdinalIgnoreCase)
                    || next.Equals("NO", StringComparison.OrdinalIgnoreCase) || next.Equals("CASCADE", StringComparison.OrdinalIgnoreCase)) continue;
                scanFrom = i + 1;
            }
            else
            {
                if (next.Equals("STATISTICS", StringComparison.OrdinalIgnoreCase)) continue;
                // UPDATE [TOP (n)] target [[AS] alias] SET ...: find that SET at depth 0.
                var depth = 0; var setAt = -1;
                for (var j = i + 1; j < tokens.Count && j <= i + 14; j++)
                {
                    var t = tokens[j].Text;
                    if (t == "(") depth++;
                    else if (t == ")") depth--;
                    else if (depth == 0 && t.Equals("SET", StringComparison.OrdinalIgnoreCase)) { setAt = j; break; }
                    else if (depth == 0 && (t == ";" || StatementStarts.Contains(t))) break;
                }
                if (setAt < 0) continue;
                scanFrom = setAt + 1;
            }

            var level = 0; var caseDepth = 0; var hasWhere = false;
            for (var j = scanFrom; j < tokens.Count; j++)
            {
                var t = tokens[j].Text;
                if (t == "(") { level++; continue; }
                if (t == ")") { level--; if (level < 0) break; continue; }
                if (level > 0) continue;
                if (t.Equals("CASE", StringComparison.OrdinalIgnoreCase)) { caseDepth++; continue; }
                if (t.Equals("END", StringComparison.OrdinalIgnoreCase)) { if (caseDepth > 0) { caseDepth--; continue; } break; }
                if (t.Equals("WHERE", StringComparison.OrdinalIgnoreCase)) { hasWhere = true; break; }
                if (t == ";") break;
                if (caseDepth > 0) continue;
                if (t.Equals("ELSE", StringComparison.OrdinalIgnoreCase) || StatementStarts.Contains(t)) break;
            }
            if (!hasWhere)
                yield return isDelete ? ("DELETE_WITHOUT_WHERE", LintSeverities.High, tokens[i].Index) : ("UPDATE_WITHOUT_WHERE", LintSeverities.Warning, tokens[i].Index);
        }
    }
}
