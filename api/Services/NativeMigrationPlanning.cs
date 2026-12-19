using System.Data.Common;
using System.Text;
using System.Text.RegularExpressions;
using Dapper;
using Npgsql;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

internal static partial class NativeMigrations
{
    internal static async Task<PlanDatabaseState> InspectAsync(string engine, string connectionString, CancellationToken ct,
        PreflightRequest? request = null)
    {
        await using var db = TargetConnections.Create(engine,connectionString);
        await db.OpenAsync(ct);
        return await InspectAsync(db, request, ct);
    }

    private static async Task<PlanDatabaseState> InspectAsync(DbConnection db, PreflightRequest? request, CancellationToken ct)
    {
        var pg = db is NpgsqlConnection;
        var engine = pg ? DatabaseEngines.PostgreSql : DatabaseEngines.MySql;
        var identity = await IdentityAsync(db, ct);
        var findings = new List<PreflightFinding> { new("Connectivity", true, $"Connected to {engine} database {identity.Database}.") };
        if (request is not null)
        {
            await CheckOutstandingAsync(db, ct);
            if (!pg && request.Mode != DeployMode.DryRunCompile)
            {
                var engines = await db.ExecuteScalarAsync<int>(Cmd("""
                    SELECT COUNT(*) FROM information_schema.tables
                    WHERE BINARY table_schema=BINARY DATABASE() AND table_type='BASE TABLE' AND engine <> 'InnoDB'
                    """, ct));
                if (engines > 0) throw new InvalidOperationException("MySQL migrations require an InnoDB database.");
            }
            foreach (var requirement in request.Prerequisites)
            {
                var name = requirement.Name;
                var passed = requirement.Kind switch
                {
                    "DatabaseName" => identity.Database == name,
                    "ObjectExists" when pg => await db.ExecuteScalarAsync<bool>(Cmd("SELECT pg_catalog.to_regclass(@name) IS NOT NULL",ct,new {name})),
                    "ObjectExists" => await db.ExecuteScalarAsync<bool>(Cmd("""
                        SELECT EXISTS(SELECT 1 FROM information_schema.tables WHERE BINARY table_schema=BINARY DATABASE()
                        AND (BINARY table_name=BINARY @name OR BINARY CONCAT(table_schema,'.',table_name)=BINARY @name))
                        """,ct,new {name})),
                    "Permission" when pg => await db.ExecuteScalarAsync<bool>(Cmd(requirement.Scope switch
                    {
                        "DATABASE" => "SELECT pg_catalog.has_database_privilege(@name,@permission)",
                        "SCHEMA" => "SELECT pg_catalog.has_schema_privilege(@name,@permission)",
                        "OBJECT" => "SELECT pg_catalog.has_table_privilege(@name,@permission)",
                        _ => throw new InvalidOperationException("Unknown prerequisite scope.")
                    },ct,new {name=name.Length == 0 ? identity.Database : name,permission=requirement.Permission})),
                    "Permission" => await MySqlGrantAsync(db, requirement, ct),
                    _ => throw new InvalidOperationException("Unsupported native prerequisite.")
                };
                if (!passed) throw new InvalidOperationException($"Preflight prerequisite {requirement.Id} failed.");
                findings.Add(new(requirement.Id,true,requirement.Kind+" "+name));
            }
        }
        var keys = request?.SchemaKeys ?? [];
        var scope = keys.Length == 0 ? [] : DeploymentPreflight.CompareScope(keys,
            await NativeSchema.CaptureAsync(engine,db,keys.Select(k => k.Split('|')[0]).Distinct(),ct));
        return new(identity, await HistoryAsync(db,ct), findings.ToArray(), scope);
    }

    private static async Task<bool> MySqlGrantAsync(DbConnection db, ReleasePrerequisite r, CancellationToken ct)
    {
        // Only direct grants attributed to the actual database account count.
        if (r.Scope != "OBJECT" && r.Name.Length > 0 && !r.Name.Equals(db.Database,StringComparison.Ordinal)) return false;
        return await db.ExecuteScalarAsync<bool>(Cmd("""
            SELECT EXISTS(
                SELECT 1 FROM (
                    SELECT grantee,privilege_type FROM information_schema.user_privileges
                    UNION ALL SELECT grantee,privilege_type FROM information_schema.schema_privileges WHERE BINARY table_schema=BINARY DATABASE()
                    UNION ALL SELECT grantee,privilege_type FROM information_schema.table_privileges
                        WHERE @isObject AND table_schema=DATABASE() AND (BINARY table_name=BINARY @name OR BINARY CONCAT(table_schema,'.',table_name)=BINARY @name)
                ) grants_for_account
                WHERE grantee = CONCAT(QUOTE(SUBSTRING_INDEX(CURRENT_USER(),'@',1)),'@',QUOTE(SUBSTRING_INDEX(CURRENT_USER(),'@',-1)))
                AND privilege_type=UPPER(@permission)
            )
            """,ct,new { isObject=r.Scope=="OBJECT",name=r.Name,permission=r.Permission }));
    }

    // Blank comments, quoted identifiers, strings and dollar-quoted routine
    // bodies. The scanner follows standard_conforming_strings=on; reject
    // scripts that change this setting (including external scripts).
    private static string PostgresOuterCode(string sql)
    {
        var code = new StringBuilder(sql.Length);
        var i = 0;
        var dollarQuote = new Regex(@"\G\$(?:[a-zA-Z_][a-zA-Z_0-9]*)?\$", RegexOptions.CultureInvariant);
        bool Word(char c) => char.IsLetterOrDigit(c) || c is '_' or '$';
        while (i < sql.Length)
        {
            if (i + 1 < sql.Length && sql[i] == '-' && sql[i + 1] == '-')
            {
                while (i < sql.Length && sql[i] != '\r' && sql[i] != '\n') i++;
                code.Append(' ');
                continue;
            }
            if (i + 1 < sql.Length && sql[i] == '/' && sql[i + 1] == '*')
            {
                var depth = 1;
                i += 2;
                while (i < sql.Length && depth > 0)
                {
                    if (i + 1 < sql.Length && sql[i] == '/' && sql[i + 1] == '*') { depth++; i += 2; }
                    else if (i + 1 < sql.Length && sql[i] == '*' && sql[i + 1] == '/') { depth--; i += 2; }
                    else i++;
                }
                if (depth != 0) throw new InvalidOperationException("Unclosed PostgreSQL block comment.");
                code.Append(' ');
                continue;
            }
            if (sql[i] is '\'' or '"')
            {
                var closer = sql[i];
                var escaped = closer == '\'' && i > 0 && sql[i - 1] is 'e' or 'E' && (i < 2 || !Word(sql[i - 2]));
                var closed = false;
                i++;
                while (i < sql.Length)
                {
                    if (escaped && sql[i] == '\\') { i += 2; continue; }
                    if (sql[i++] != closer) continue;
                    if (i < sql.Length && sql[i] == closer) { i++; continue; }
                    closed = true; break;
                }
                if (!closed) throw new InvalidOperationException("Unclosed PostgreSQL quoted value.");
                code.Append('_');
                continue;
            }
            if (sql[i] == '$' && (i == 0 || !Word(sql[i - 1])) && dollarQuote.Match(sql,i) is { Success:true } tag)
            {
                var end = sql.IndexOf(tag.Value, i + tag.Length, StringComparison.Ordinal);
                if (end < 0) throw new InvalidOperationException("Unclosed PostgreSQL dollar-quoted value.");
                i = end + tag.Length;
                code.Append('_');
                continue;
            }
            code.Append(sql[i++]);
        }
        return code.ToString();
    }

    internal static void ValidateScript(string engine, Migration migration, string direction, DryRunMode dryRun)
    {
        var sql = direction == "Down" ? migration.DownSql : migration.UpSql;
        if (string.IsNullOrWhiteSpace(sql)) throw new InvalidOperationException($"Migration {migration.Version} has no {direction} SQL.");
        const RegexOptions ci = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        if (Regex.IsMatch(sql,@"^\s*(?:GO\s*$|DELIMITER\s+)",ci|RegexOptions.Multiline) ||
            Regex.IsMatch(sql,@"\b(USE|RELEASE_LOCK|RELEASE_ALL_LOCKS|pg_advisory_unlock|pg_advisory_unlock_all|standard_conforming_strings|__schema_migration_steps|__schema_migrations)\b",ci))
            throw new InvalidOperationException($"Migration {migration.Version} cannot change database, release locks, edit history or contain GO/DELIMITER client commands.");
        if (migration.TransactionMode == MigrationTransactionMode.External)
        {
            if (dryRun == DryRunMode.TransactionSimulated)
                throw new InvalidOperationException($"External migration {migration.Version} cannot run in transaction simulation.");
            return;
        }
        // In PostgreSQL procedure definitions, CASE expressions and SQL
        // literals, BEGIN/END/COMMIT words are not outer transaction commands.
        // Control inside a CALL or DO body cannot commit an explicit PG tx.
        // A failed savepoint check is still an uncertain outcome at runtime.
        var changesTransaction = engine == DatabaseEngines.PostgreSql
            ? Regex.IsMatch(PostgresOuterCode(sql), @"(?:^|;)\s*(COMMIT|ROLLBACK|ABORT|SAVEPOINT|END|BEGIN|RELEASE\s+SAVEPOINT|START\s+TRANSACTION|PREPARE\s+TRANSACTION)\b", ci)
            : Regex.IsMatch(sql,@"\b(COMMIT|ROLLBACK|ABORT|SAVEPOINT|AUTOCOMMIT|END|BEGIN|START\s+TRANSACTION|PREPARE\s+TRANSACTION)\b",ci);
        if (changesTransaction)
            throw new InvalidOperationException($"Migration {migration.Version} contains transaction control. Use External mode for self-managed scripts.");
        if (engine == DatabaseEngines.MySql)
        {
            // MySQL DDL, LOCK TABLES and administrative statements commit implicitly.
            var statements = Regex.Replace(sql,@"(?m)^\s*--[ \t][^\r\n]*","").Split(';',StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (statements.Length == 0 || sql.Contains("/*!") || statements.Any(statement =>
                !Regex.IsMatch(statement,@"^(INSERT|DELETE|UPDATE|SELECT|REPLACE)\b",ci)))
                throw new InvalidOperationException($"MySQL migration {migration.Version} requires -- +migrate Transaction External for DDL and non-DML statements.");
            if (dryRun == DryRunMode.TransactionSimulated)
                throw new InvalidOperationException("Use compile-only checks or a disposable scratch database for MySQL. Rollback cannot be guaranteed for all MySQL scripts.");
        }
    }
}
