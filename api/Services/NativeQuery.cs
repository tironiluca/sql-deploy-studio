using System.Diagnostics;
using System.Globalization;
using MySqlConnector;
using Npgsql;

namespace SqlDeploy.Api.Services;

// Native scripts run on one unpooled session. Only an explicit COMMIT in the
// script commits an open transaction. Normal server autocommit still applies.
internal static class NativeQuery
{
    internal const string Failure = "Query failed. Check the connection, permissions and SQL syntax.";

    internal static async Task<SqlQueryScriptResult> ExecuteAsync(string engine, string value, string sql,
        CancellationToken ct, Func<SqlBatchOutcome, Task>? batchCompleted = null, BoundSqlParameter[]? parameters = null, bool readOnly = false)
    {
        var started = Stopwatch.GetTimestamp();
        var sets = new List<SqlQueryResult>();
        var messages = new List<string>();
        var affected = -1;
        string? error = null;
        try
        {
            await using var connection = TargetConnections.Create(engine, value);
            await connection.OpenAsync(ct);
            if (readOnly && !NativeSql.IsSelect(sql)) throw new InvalidOperationException("Use a single SELECT.");
            await using var transaction = readOnly ? await NativeSql.BeginReadAsync(connection, ct) : null;
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            NativeSql.AddParameters(command, parameters ?? []);
            command.CommandText = sql;
            command.CommandTimeout = 30;
            await using var reader = await command.ExecuteReaderAsync(ct);
            do
            {
                if (reader.FieldCount == 0) continue;
                if (sets.Count >= 100)
                {
                    if (messages.Count == 0) messages.Add("Only the first 100 result sets are shown.");
                    continue;
                }
                var columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
                var rows = new List<object?[]>();
                var truncated = false;
                while (await reader.ReadAsync(ct))
                {
                    if (readOnly && rows.Count >= 1000) { truncated = true; continue; }
                    var row = new object?[columns.Length];
                    for (int i = 0; i < row.Length; i++) row[i] = Cell(reader.GetValue(i));
                    rows.Add(row);
                }
                sets.Add(new(columns, rows, truncated));
            } while (await reader.NextResultAsync(ct));
            affected = reader.RecordsAffected;
        }
        catch (Exception ex)
        {
            ct.ThrowIfCancellationRequested();
            // Provider errors can contain credentials, submitted SQL or data.
            error = ex switch
            {
                PostgresException pg => $"PostgreSQL error {pg.SqlState}. {Failure}",
                MySqlException mysql => $"MySQL error {mysql.Number}. {Failure}",
                _ => Failure
            };
        }
        ct.ThrowIfCancellationRequested();
        var batch = new SqlBatchOutcome(1, 1, 1 + sql.Count(c => c == '\n'), error is null,
            (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds, affected < 0 ? null : affected, error);
        if (batchCompleted is not null) await batchCompleted(batch);
        return new(sets, messages, affected, error, [batch]);
    }

    internal static async Task<SqlDeploy.Api.Models.QueryResultView> ReadAsync(string engine, string connection, string sql, CancellationToken ct)
    {
        if (!NativeSql.IsSelect(sql)) throw new ArgumentException("Use one simple SELECT without comments, locking clauses or custom functions.");
        var result = await ExecuteAsync(engine, connection, sql, ct, readOnly:true);
        if (result.Error is not null) throw new InvalidOperationException(result.Error);
        var set = result.ResultSets.Single();
        return new(set.Columns, set.Rows.ToArray(), set.Rows.Count, set.Truncated);
    }

    // Some native types (e.g. network addresses and nonfinite numbers) cannot
    // be serialized directly by System.Text.Json.
    private static object? Cell(object value) => value switch
    {
        null or DBNull => null,
        float f when float.IsFinite(f) => f,
        double d when double.IsFinite(d) => d,
        // Preserve precision across JSON and JavaScript for native BIGINT/numeric.
        long n when n < -9007199254740991L || n > 9007199254740991L => n.ToString(CultureInfo.InvariantCulture),
        ulong n when n > 9007199254740991UL => n.ToString(CultureInfo.InvariantCulture),
        decimal n => n.ToString(CultureInfo.InvariantCulture),
        string or bool or byte or sbyte or short or ushort or int or uint or long or ulong
            or DateTime or DateTimeOffset or DateOnly or TimeOnly or TimeSpan or Guid or byte[] => value,
        Array array => array.Cast<object>().Select(Cell).ToArray(),
        _ => Convert.ToString(value, CultureInfo.InvariantCulture)
    };
}
