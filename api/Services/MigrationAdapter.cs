using System.Text.RegularExpressions;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

// Changes lists what was rewritten; Warnings what a person still has to decide.
// Deployable is true when MigrationTransactionPolicy accepts the adapted Up and Down.
public sealed record MigrationAdaptation(string Sql, MigrationTransactionMode Mode, bool Deployable, IReadOnlyList<string> Changes, IReadOnlyList<string> Warnings)
{
    public bool Changed => Changes.Count > 0;
}

// Rewrites a script written for SSMS or sqlcmd (its own BEGIN TRAN/COMMIT, USE,
// ALTER DATABASE) into one the deployer accepts, changing as little as possible:
//  - one outer BEGIN TRAN ... COMMIT pair is commented out, so Atomic mode can
//    commit the script and its history row together;
//  - anything else that controls transactions, or cannot run inside one, keeps
//    its text and gets "-- +migrate Transaction External" instead;
//  - a leading USE is commented out, because the target already names the database.
// Removed statements become same-place /* adapted: ... */ comments, so error line
// numbers stay put. Like MigrationLinter this is a text heuristic, not a T-SQL
// parser; it prefers External, which preserves the script's behaviour, over a
// rewrite it cannot prove safe. Adapting an applied script changes its hash.
public static class MigrationAdapter
{
    private const RegexOptions Ci = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    // A name that is really the next statement ("BEGIN TRAN\nINSERT ...") or a modifier.
    private const string NotAName = @"(?!(?:SELECT|INSERT|UPDATE|DELETE|MERGE|CREATE|ALTER|DROP|TRUNCATE|EXEC|EXECUTE|DECLARE|SET|IF|BEGIN|PRINT|WHILE|RETURN|WITH|USE|GO|COMMIT|ROLLBACK|RAISERROR|THROW)\b)";

    private static readonly Regex UseStatement = new(@"(?<![\w@#$.])USE[ \t]+(?!(?:HINT|PLAN)\b)(?:\[x*\]|""x*""|[\w#@$]+)[ \t]*;?", Ci);
    // The whole statement, which must end at ';' or the end of the line. WITH MARK, WITH (DELAYED_DURABILITY = ...)
    // and a statement sharing the line all fail to match instead of leaving a fragment behind.
    private const string StatementEnd = @"[ \t]*(?:;|(?=[\r\n]|\z))";
    private static readonly Regex BeginStatement = new(@"\GBEGIN\s+TRAN(?:SACTION)?\b(?:[ \t]+" + NotAName + @"(?:\[x*\]|[\w#@$]+))?" + StatementEnd, Ci);
    private static readonly Regex CommitStatement = new(@"\GCOMMIT\b(?:[ \t]+(?:TRAN(?:SACTION)?|WORK)\b)?(?:[ \t]+" + NotAName + @"(?:\[x*\]|[\w#@$]+))?" + StatementEnd, Ci);
    // Session state the outer transaction would not notice; anything else means the script reasons about transactions itself.
    private static readonly Regex ReadsTransactionState = new(@"@@TRANCOUNT|\bXACT_STATE\b", Ci);
    // Statements SQL Server refuses inside a multi-statement transaction.
    private static readonly Regex NotInTransaction = new(@"\b(?:CREATE|DROP)\s+DATABASE\b|\bALTER\s+DATABASE\b(?!\s+SCOPED\b)|\b(?:BACKUP|RESTORE)\s+(?:DATABASE|LOG)\b|\bDBCC\s+SHRINK(?:DATABASE|FILE)\b", Ci);
    // Only batch separators, empty statements and plain SET options may surround the pair.
    private static readonly Regex LeadingNoise = new(@"\A(?:[\s;]|GO\b|SET\s+\w+\s+(?:ON|OFF)\b)*\z", Ci);
    private static readonly Regex TrailingNoise = new(@"\A[\s;]*(?:GO\b[\s;]*)*\z", Ci);

    // Native scripts can contain procedural bodies and dialect-specific quoting.
    // Check exactly what the native runner checks without rewriting any SQL.
    private static MigrationAdaptation CheckNativeScript(string script, string engine, MigrationTransactionMode mode)
    {
        if (engine is not (DatabaseEngines.PostgreSql or DatabaseEngines.MySql))
            throw new InvalidOperationException("Choose a supported database engine.");
        var (up, down) = MigrationParser.Sections(script);
        var migration = new Migration("preview", script[up].Trim(), down is { } range ? script[range].Trim() : "", [], "", mode);
        var issues = new List<string>();
        foreach (var direction in string.IsNullOrWhiteSpace(migration.DownSql) ? new[] { "Up" } : ["Up", "Down"])
        {
            try { NativeMigrations.ValidateScript(engine, migration, direction, DryRunMode.None); }
            catch (InvalidOperationException ex) { issues.Add($"{direction} — {ex.Message}"); }
        }
        var deployable = issues.Count == 0;
        issues.Add("The transaction check leaves SQL unchanged. Review syntax and permissions on a disposable database before deploying.");
        if (mode == MigrationTransactionMode.External)
            issues.Add("External scripts commit their own changes. Review recovery steps before running.");
        return new(script, mode, deployable, [], issues);
    }

    private readonly record struct Edit(int Start, int Length, string Text);

    public static MigrationAdaptation Adapt(string script, string? fileName = null, string engine = DatabaseEngines.SqlServer)
    {
        var declarations = MigrationParser.TransactionDeclarationRe.Matches(script);
        var declared = declarations.Count == 1 ? declarations[0].Groups[1].Value.Trim() : "Atomic";
        var external = declared.Equals("External", StringComparison.OrdinalIgnoreCase);
        if (declarations.Count > 1 || !external && !declared.Equals("Atomic", StringComparison.OrdinalIgnoreCase))
            return new(script, MigrationTransactionMode.Atomic, false, [], ["Keep at most one -- +migrate Transaction Atomic or Transaction External line, then adapt the script again."]);

        if (engine != DatabaseEngines.SqlServer)
            return CheckNativeScript(script, engine, external ? MigrationTransactionMode.External : MigrationTransactionMode.Atomic);

        var code = MigrationLinter.Blank(script);
        var (up, down) = MigrationParser.Sections(script);
        var sections = new List<(string Name, Range Range)> { ("Up", up) };
        if (down is { } downRange) sections.Add(("Down", downRange));

        var changes = new List<string>();
        var warnings = new List<string>();
        var edits = new List<Edit>();
        var unwrapEdits = new List<Edit>();
        var unwrapChanges = new List<string>();
        var reasons = new List<string>();

        foreach (var (name, range) in sections)
        {
            var (offset, length) = range.GetOffsetAndLength(script.Length);
            var section = code.Substring(offset, length);

            // A USE ahead of everything else only repeats the connection's database. A later
            // one changes it halfway through; that stays for the policy check to report.
            var uses = UseStatement.Matches(section);
            if (uses.Count == 1 && LeadingNoise.IsMatch(section[..uses[0].Index]))
            {
                var use = uses[0];
                var original = script.Substring(offset + use.Index, use.Length);
                edits.Add(new(offset + use.Index, use.Length, Marker(original)));
                changes.Add($"{name}: removed {Normalize(original)}; the script runs in the database of each selected target.");
                section = section.Remove(use.Index, use.Length).Insert(use.Index, new string(' ', use.Length));
            }

            if (external) continue;

            if (MigrationTransactionPolicy.TransactionCommands.IsMatch(section))
            {
                if (TryUnwrap(section) is { } pair)
                {
                    foreach (var (index, size) in new[] { pair.Begin, pair.Commit })
                        unwrapEdits.Add(new(offset + index, size, Marker(script.Substring(offset + index, size))));
                    unwrapChanges.Add($"{name}: removed the outer BEGIN TRANSACTION and COMMIT; the runner commits the script and its history row together.");
                }
                else
                    reasons.Add($"the {name} script controls its own transactions beyond one outer BEGIN/COMMIT pair");
            }

            var unsafeStatement = NotInTransaction.Match(section);
            if (unsafeStatement.Success)
                reasons.Add($"the {name} script runs {Normalize(unsafeStatement.Value).ToUpperInvariant()}, which cannot run inside a transaction");
        }

        var mode = external || reasons.Count > 0 ? MigrationTransactionMode.External : MigrationTransactionMode.Atomic;
        if (!external && reasons.Count > 0)
        {
            if (declarations.Count == 1)
            {
                var value = declarations[0].Groups[1];
                edits.Add(new(value.Index, value.Length, " External"));
            }
            else
                edits.Add(new(0, 0, "-- +migrate Transaction External" + (script.Contains("\r\n") ? "\r\n" : "\n")));
            changes.Add($"Declared -- +migrate Transaction External because {string.Join("; ", reasons)}.");
            warnings.Add("External mode cannot commit the SQL and its history row together, cannot be simulated in a rolled-back transaction, and a failed run needs reconciliation. Check the script's own error handling.");
        }
        else if (!external)
        {
            edits.AddRange(unwrapEdits);
            changes.AddRange(unwrapChanges);
        }

        // Highest offset first so earlier edits keep their positions; the sort is stable, so a
        // header inserted at 0 lands after a USE comment that replaced text at 0.
        var sql = script;
        foreach (var edit in edits.OrderByDescending(e => e.Start))
            sql = sql.Remove(edit.Start, edit.Length).Insert(edit.Start, edit.Text);

        var deployable = Validate(sql, mode, fileName, warnings);
        return new(sql, mode, deployable, changes, warnings);
    }

    // The one shape that is safe to unwrap: BEGIN TRAN as the first real statement and COMMIT
    // as the last, with nothing else in between that touches transactions.
    private static ((int Index, int Length) Begin, (int Index, int Length) Commit)? TryUnwrap(string section)
    {
        var commands = MigrationTransactionPolicy.TransactionCommands.Matches(section);
        if (commands.Count != 2 || ReadsTransactionState.IsMatch(section)) return null;
        var first = commands[0];
        var last = commands[1];
        if (!first.Value.StartsWith("BEGIN", StringComparison.OrdinalIgnoreCase) || !last.Value.Equals("COMMIT", StringComparison.OrdinalIgnoreCase)) return null;
        if (!LeadingNoise.IsMatch(section[..first.Index])) return null;
        var begin = BeginStatement.Match(section, first.Index);
        var commit = CommitStatement.Match(section, last.Index);
        if (!begin.Success || !commit.Success || begin.Index + begin.Length > commit.Index) return null;
        if (!TrailingNoise.IsMatch(section[(commit.Index + commit.Length)..])) return null;
        return ((begin.Index, begin.Length), (commit.Index, commit.Length));
    }

    // Does the policy accept the result? Down is only checked when there is one.
    private static bool Validate(string sql, MigrationTransactionMode mode, string? fileName, List<string> warnings)
    {
        var (up, down) = MigrationParser.Sections(sql);
        var migration = new Migration(fileName is null ? "script" : MigrationParser.VersionOf(fileName), sql[up], down is { } d ? sql[d] : "", [], fileName ?? "script.sql", mode);
        var deployable = true;
        foreach (var direction in new[] { "Up", "Down" })
        {
            try { MigrationTransactionPolicy.Validate(migration, direction, DryRunMode.None); }
            catch (InvalidOperationException ex) { deployable = false; warnings.Add($"{direction} script: {ex.Message}"); }
        }
        return deployable;
    }

    // Keeps the original statement readable in the file, unless it could end the comment early.
    private static string Marker(string original)
    {
        var text = Normalize(original);
        return text.Contains("*/") || text.Contains("/*") ? "/* adapted: removed statement */" : $"/* adapted: removed {text} */";
    }

    private static string Normalize(string statement) => Regex.Replace(statement, @"\s+", " ").Trim().TrimEnd(';').TrimEnd();
}
