using System.Globalization;
using System.Text;
using Microsoft.Data.SqlClient;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

public sealed partial class DatabaseCloneService
{
    public async Task WriteScriptAsync(string connectionString, CloneScriptRequest request, Stream output, CancellationToken ct)
    {
        CloneCopyRules.ValidateSelection(request);
        await using var source = new SqlConnection(connectionString);
        await source.OpenAsync(ct);
        var sourceIsolation = await ResolveSourceIsolationAsync(source, request.DataTables.Length > 0, request.UseReadCommitted, ct);
        var identity = await TargetMigrationJournal.IdentityAsync(source, ct);
        await using var writer = new StreamWriter(output, new UTF8Encoding(true), 65536, leaveOpen: true);
        // A client such as SSMS can continue at the next GO after an error. Each batch
        // must prove the previous one finished in the same still-open transaction.
        var marker = "#clone_" + Guid.NewGuid().ToString("N");
        await writer.WriteLineAsync($"""
            -- Run the entire file in one session connected to an empty destination database.
            IF @@TRANCOUNT <> 0
            BEGIN
                RAISERROR('Start the clone outside an existing transaction.', 16, 1);
                RETURN;
            END;
            SET XACT_ABORT ON;
            SET NOCOUNT ON;
            SET ANSI_NULLS ON;
            SET QUOTED_IDENTIFIER ON;
            SET ANSI_WARNINGS ON;
            SET ANSI_PADDING ON;
            SET ARITHABORT ON;
            SET CONCAT_NULL_YIELDS_NULL ON;
            SET NUMERIC_ROUNDABORT OFF;
            IF DB_ID() <= 4 OR (SERVERPROPERTY('ServerName') = {Literal(identity.Server)} AND DB_NAME() = {Literal(identity.Database)})
                THROW 51000, 'Choose a user database distinct from the source.', 1;
            BEGIN TRANSACTION;
            BEGIN TRY
                DECLARE @lock int;
                EXEC @lock=sys.sp_getapplock @Resource=N'{DatabaseWriteLock.Resource}', @LockMode='Exclusive', @LockOwner='Transaction', @LockTimeout=0;
                IF @lock<0 THROW 51000, 'Another database change is running.', 1;
                IF {ContainsObjects} THROW 51000, 'The clone destination must be empty.', 1;
                CREATE TABLE {marker} (step int NOT NULL);
                INSERT {marker} VALUES (0);
            END TRY
            BEGIN CATCH
                IF XACT_STATE()<>0 ROLLBACK;
                THROW;
            END CATCH;
            GO
            """);
        var batch = new StringBuilder();
        var step = 0;
        async Task FlushBatch(bool final)
        {
            ct.ThrowIfCancellationRequested();
            await writer.WriteLineAsync($"""
                IF OBJECT_ID('tempdb..{marker}') IS NULL
                BEGIN
                    RAISERROR('Clone transaction is unavailable.', 16, 1);
                    RETURN;
                END;
                BEGIN TRY
                    IF XACT_STATE()<>1 OR NOT EXISTS (SELECT 1 FROM {marker} WHERE step={step})
                        THROW 51000, 'A preceding clone batch failed or was skipped.', 1;
                {batch}
                {(final ? $"DROP TABLE {marker}; COMMIT;" : $"UPDATE {marker} SET step={step+1};")}
                END TRY
                BEGIN CATCH
                    IF XACT_STATE()<>0 ROLLBACK;
                    THROW;
                END CATCH;
                GO
                """);
            batch.Clear();
            step++;
        }
        async Task Append(string sql)
        {
            batch.AppendLine(sql);
            if (batch.Length >= 128 * 1024) await FlushBatch(false);
        }
        // CREATE VIEW/FUNCTION/PROCEDURE must start their own SQL Server batch.
        Task Definition(string sql) => Append("EXEC sys.sp_executesql " + Literal(sql) + ";");
        async Task<long> Rows(CloneTable table, SqlDataReader reader)
        {
            long rows = 0;
            if (table.Identity) await Append($"SET IDENTITY_INSERT {table.Name} ON;");
            var prefix = $"INSERT INTO {table.Name} ({table.ColumnList}) VALUES ";
            var types = Enumerable.Range(0, reader.FieldCount).Select(reader.GetDataTypeName).ToArray();
            if (types.Contains("sql_variant", StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Script export of sql_variant data in {table.Name} is unsupported.");
            while (await reader.ReadAsync(ct))
            {
                if (table.Columns.Count == 0) await Append($"INSERT {table.Name} DEFAULT VALUES;");
                else
                {
                    var values = table.Columns.Select((_, i) => RowLiteral(reader, i, types[i]));
                    await Append(prefix + "(" + string.Join(", ", values) + ");");
                }
                rows++;
            }
            if (table.Identity) await Append($"SET IDENTITY_INSERT {table.Name} OFF;");
            return rows;
        }
        await TransferAsync(source, sourceIsolation, request.DataTables.ToHashSet(), request.ExcludedTables ?? [],
            request.Filters, request.Masks, CloneCopyRules.CreateSalt(), Definition, Rows, null, true, null, ct, includeLocalSynonyms: true);
        // Compile the final commit separately, so a compile failure in the last
        // data batch is also detected and rolled back by the completion guard.
        await FlushBatch(false);
        await FlushBatch(true);
        await writer.FlushAsync(ct);
    }

    private static string RowLiteral(SqlDataReader reader, int i, string type)
    {
        if (reader.IsDBNull(i)) return "NULL";
        if (type is "decimal" or "numeric") return reader.GetSqlDecimal(i).ToString();
        var invariant = CultureInfo.InvariantCulture;
        var value = reader.GetValue(i);
        return value switch
        {
            // Encode multiline/control text to keep client-side GO and sqlcmd
            // directives in stored data from being interpreted as commands.
            string s when type == "xml" => $"CONVERT(xml,{TextLiteral(s)},1)",
            string s => TextLiteral(s),
            byte[] bytes => "0x" + Convert.ToHexString(bytes),
            bool b => b ? "1" : "0",
            DateTime d when type is "datetime" or "smalldatetime" => Literal(d.ToString("yyyy-MM-ddTHH:mm:ss.fff", invariant)),
            DateTime d => Literal(d.ToString("yyyy-MM-ddTHH:mm:ss.fffffff", invariant)),
            DateTimeOffset d => Literal(d.ToString("o", invariant)),
            TimeSpan t => Literal(t.ToString("c", invariant)),
            Guid g => Literal(g.ToString("D")),
            double d => d.ToString("R", invariant),
            float f => f.ToString("R", invariant),
            byte or short or int or long or decimal => Convert.ToString(value, invariant)!,
            _ => throw new InvalidOperationException($"Script export does not support SQL type {type}.")
        };
    }

    private static string TextLiteral(string value) =>
        value.Any(char.IsControl) || value.Contains("$(")
            ? $"CONVERT(nvarchar(max),0x{Convert.ToHexString(Encoding.Unicode.GetBytes(value))})"
            : Literal(value);
}
