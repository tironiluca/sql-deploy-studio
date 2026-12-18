using System.Text;
using System.Text.RegularExpressions;

namespace SqlDeploy.Api.Services;

public enum MigrationTransactionMode { Atomic, External }

public static class MigrationTransactionPolicy
{
    // This checks the declared script contract. Stored procedures or dynamic
    // SQL can still end a transaction; the runner also checks the live session
    // and treats a lost transaction or connection as an uncertain outcome.
    public static void Validate(Migration migration, string direction, DryRunMode dryRun)
    {
        var sql = CodeOnly(direction == "Down" ? migration.DownSql : migration.UpSql);
        if (Regex.IsMatch(sql,@"\bUSE\b",RegexOptions.IgnoreCase))
            throw new InvalidOperationException($"Migration {migration.Version} changes database context. Use a separate target and migration instead.");
        if (migration.TransactionMode == MigrationTransactionMode.External)
        {
            if (dryRun == DryRunMode.TransactionSimulated)
                throw new InvalidOperationException($"Migration {migration.Version} uses External transaction mode and cannot be simulated with a rollback transaction.");
            return;
        }
        if (TransactionCommands.IsMatch(sql))
            throw new InvalidOperationException($"Migration {migration.Version} manages transactions. Remove its transaction commands or explicitly declare -- +migrate Transaction External.");
    }

    // Shared with MigrationAdapter, which rewrites exactly what this rejects.
    internal static readonly Regex TransactionCommands = new(@"\b(BEGIN\s+(DISTRIBUTED\s+)?TRAN(SACTION)?|COMMIT|ROLLBACK|SAVE\s+TRAN(SACTION)?|SET\s+IMPLICIT_TRANSACTIONS|SET\s+XACT_ABORT\s+OFF)\b",RegexOptions.IgnoreCase);

    private static string CodeOnly(string sql)
    {
        var code=new StringBuilder(sql.Length);var i=0;
        while(i<sql.Length)
        {
            if(i+1<sql.Length && sql[i]=='-' && sql[i+1]=='-')
            {while(i<sql.Length && sql[i]!='\n')i++;code.Append(' ');continue;}
            if(i+1<sql.Length && sql[i]=='/' && sql[i+1]=='*')
            {
                var depth=1;i+=2;
                while(i<sql.Length && depth>0){
                    if(i+1<sql.Length && sql[i]=='/' && sql[i+1]=='*'){depth++;i+=2;}
                    else if(i+1<sql.Length && sql[i]=='*' && sql[i+1]=='/'){depth--;i+=2;}
                    else i++;
                }
                code.Append(' ');continue;
            }
            if(sql[i] is '\'' or '"' or '[')
            {
                var closer=sql[i]=='['?']':sql[i];i++;
                while(i<sql.Length){if(sql[i]==closer){i++;if(i<sql.Length && sql[i]==closer){i++;continue;}break;}i++;}
                code.Append(' ');continue;
            }
            code.Append(sql[i++]);
        }
        return code.ToString();
    }
}

public sealed class MigrationOutcomeUnknownException(string message,Exception inner) : InvalidOperationException(message,inner);
