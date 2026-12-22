using System.Data;
using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.SqlClient;
using Serilog;
namespace SqlDeploy.Api.Services {
  public enum DryRunMode { None, CompileOnly, TransactionSimulated }
  public record SqlQueryResult(string[] Columns, List<object?[]> Rows, bool Truncated);
  public record SqlQueryScriptResult(List<SqlQueryResult> ResultSets, List<string> Messages, int RecordsAffected, string? Error, List<SqlBatchOutcome> Batches);
  public record SqlExecutionResult(bool Ok, List<string> Output, string? Error);
  // Error is the last error of a failed script, set only when the script's
  // transaction was still open when that error arrived.
  internal sealed class ScriptAbort { public int? Error { get; set; } }
  public class SqlExecutor(IConfiguration? configuration=null) {
    private const int QueryTimeoutSeconds = 30;
    // Scripts run through ExecuteAsync use the same command timeout as deployments.
    private readonly int scriptTimeoutSeconds = Math.Clamp(configuration?.GetValue("Deployment:SqlCommandTimeoutSeconds",120)??120,1,3600);

    // Ad-hoc read-only query panel: runs the (already ReadOnlySqlGuard-checked)
    // SQL inside a transaction that is always rolled back - never committed,
    // same belt-and-suspenders pattern as DryRunMode.TransactionSimulated.
    // Return every row produced by the query.
    public async Task<SqlQueryResult> ExecuteQueryAsync(string connectionString, string sql, IReadOnlyList<BoundSqlParameter>? parameters = null, CancellationToken ct = default) {
      ct.ThrowIfCancellationRequested();
      await using var conn = new SqlConnection(connectionString);
      await conn.OpenAsync(ct);
      await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);
      await using var cmd = conn.CreateCommand();
      cmd.Transaction = tx;
      cmd.CommandType = CommandType.Text;
      cmd.CommandTimeout = QueryTimeoutSeconds;
      cmd.CommandText = sql;
      if (parameters is not null) foreach (var parameter in parameters) cmd.Parameters.Add(TypedSqlParameters.Create(parameter));

      string[] columns;
      var rows = new List<object?[]>();
      try {
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
        while (await reader.ReadAsync(ct)) {
          var values = new object?[reader.FieldCount];
          reader.GetValues(values);
          for (var i = 0; i < values.Length; i++) if (values[i] is DBNull) values[i] = null;
          rows.Add(values);
        }
      } finally {
        try { await tx.RollbackAsync(); } catch { /* connection is being torn down either way */ }
      }
      return new SqlQueryResult(columns, rows, false);
    }

    // Interactive scripts own their transactions. One session preserves temporary
    // tables, USE, SET and BEGIN/COMMIT/ROLLBACK across GO-separated batches.
    public async Task<SqlQueryScriptResult> ExecuteQueryScriptAsync(string connectionString, string sql, IReadOnlyList<BoundSqlParameter>? parameters = null, CancellationToken ct = default,
      Func<SqlBatchOutcome, Task>? batchCompleted = null) {
      ct.ThrowIfCancellationRequested();
      var sets = new List<SqlQueryResult>();
      var batches = new List<SqlBatchOutcome>();
      var messages = new SqlOutputBuffer(configuration);
      var affected = -1;
      string? error = null;
      await using var conn = new SqlConnection(connectionString);
      conn.InfoMessage += (_, args) => { foreach (SqlError item in args.Errors) messages.Add(item.Message); };
      await conn.OpenAsync(ct);
      try {
        // Parameterized commands use sp_executesql, whose scope would hide USE
        // and temporary objects from later GO batches and reject CREATE PROC.
        // Stage typed inputs once, then declare only referenced inputs inside
        // each ordinary batch. No values are interpolated into script text.
        var inputs = parameters?.Select(parameter => (Parameter: TypedSqlParameters.Create(parameter), Type: QueryParameterType(parameter))).ToArray() ?? [];
        var inputTable = "[#SqlDeployInputs_" + Guid.NewGuid().ToString("N") + "]";
        if (inputs.Length > 0) {
          await using var create = conn.CreateCommand();
          create.CommandText = $"CREATE TABLE {inputTable} ({string.Join(", ", inputs.Select((input, index) => $"[Value{index}] {input.Type}"))});";
          create.CommandTimeout = scriptTimeoutSeconds;
          await create.ExecuteNonQueryAsync(ct);
          await using var insert = conn.CreateCommand();
          insert.CommandText = $"INSERT {inputTable} VALUES ({string.Join(", ", inputs.Select(input => input.Parameter.ParameterName))});";
          insert.CommandTimeout = scriptTimeoutSeconds;
          foreach (var input in inputs) insert.Parameters.Add(input.Parameter);
          await insert.ExecuteNonQueryAsync(ct);
        }
        foreach (var batch in SqlBatchSplitter.SplitWithLines(sql)) {
          ct.ThrowIfCancellationRequested();
          var messageStart = messages.Count;
          await using var cmd = conn.CreateCommand();
          cmd.CommandText = batch.Text;
          cmd.CommandTimeout = scriptTimeoutSeconds;
          var injectedLines = 0;
          if (inputs.Length > 0) {
            var variables = QuerySqlParameters.Variables(batch.Text);
            var declarations = string.Concat(inputs.Select((input, index) => variables.Contains(input.Parameter.ParameterName)
              ? $"DECLARE {input.Parameter.ParameterName} {input.Type} = (SELECT [Value{index}] FROM {inputTable});\n" : ""));
            injectedLines = declarations.Count(c => c == '\n');
            cmd.CommandText = declarations + batch.Text;
          }
          var started = Stopwatch.GetTimestamp();
          SqlBatchOutcome outcome;
          try {
            int recordsAffected = await InterruptibleAsync(cmd, () => {
              using var reader = cmd.ExecuteReader();
              do {
                if (reader.FieldCount == 0) continue;
                // Keep executing after capture limits: later statements can commit,
                // roll back, return messages, or fail, even after a large SELECT.
                if (sets.Count >= 100) { messages.Omitted(); continue; }
                var columns = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToArray();
                var rows = new List<object?[]>();
                sets.Add(new(columns, rows, false));
                while (reader.Read()) {
                  var values = new object?[reader.FieldCount];
                  reader.GetValues(values);
                  for (var i = 0; i < values.Length; i++) if (values[i] is DBNull) values[i] = null;
                  rows.Add(values);
                }
              } while (reader.NextResult());
              return reader.RecordsAffected;
            }, ct);
            if (recordsAffected >= 0) affected = Math.Max(affected, 0) + recordsAffected;
            outcome = new(batches.Count + 1, batch.StartLine, batch.EndLine, true,
              (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds, recordsAffected >= 0 ? recordsAffected : null);
          } catch (OperationCanceledException) { throw; }
          catch (Exception exception) {
            ct.ThrowIfCancellationRequested();
            error = exception.Message;
            outcome = FailedBatch(batch, batches.Count + 1, started, exception, injectedLines);
          }
          outcome = outcome with { Messages = messages.Snapshot(messageStart).ToArray() };
          batches.Add(outcome);
          if (batchCompleted is not null) await batchCompleted(outcome);
          if (!outcome.Succeeded) break;
        }
      } catch (OperationCanceledException) { throw; }
      catch (Exception exception) { ct.ThrowIfCancellationRequested(); error = exception.Message; }
      finally {
        // A request cannot leave a transaction open for another request. Never
        // commit unfinished work on the user's behalf, including after errors.
        if (conn.State == ConnectionState.Open) {
          try {
            await using var cleanup = conn.CreateCommand();
            cleanup.CommandText = "IF @@TRANCOUNT > 0 BEGIN ROLLBACK TRANSACTION; SELECT 1; END";
            cleanup.CommandTimeout = 5;
            if (await cleanup.ExecuteScalarAsync(CancellationToken.None) is not null)
              messages.Add("An open transaction was rolled back when the script ended. Include COMMIT in the same run to persist it.");
          } catch { SqlConnection.ClearPool(conn); }
        }
      }
      ct.ThrowIfCancellationRequested();
      return new(sets, messages.Finish("SQL messages or result sets were truncated. Capture limits do not stop SQL execution."), affected, error, batches);
    }

    // Preserve the guarded SELECT's rollback-only execution while reporting the
    // same batch metadata as scripts. Explorer callers keep ExecuteQueryAsync.
    public async Task<SqlQueryScriptResult> ExecuteReadOnlyQueryWithOutcomeAsync(string connectionString, string sql,
      IReadOnlyList<BoundSqlParameter>? parameters = null, CancellationToken ct = default, Func<SqlBatchOutcome, Task>? batchCompleted = null) {
      ct.ThrowIfCancellationRequested();
      var batch = SqlBatchSplitter.SplitWithLines(sql).Single();
      var started = Stopwatch.GetTimestamp();
      var sets = new List<SqlQueryResult>();
      SqlBatchOutcome outcome;
      try {
        sets.Add(await ExecuteQueryAsync(connectionString, sql, parameters, ct));
        outcome = new(1, batch.StartLine, batch.EndLine, true, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
      } catch (OperationCanceledException) { throw; }
      catch (Exception exception) { ct.ThrowIfCancellationRequested(); outcome = FailedBatch(batch, 1, started, exception); }
      ct.ThrowIfCancellationRequested();
      if (batchCompleted is not null) await batchCompleted(outcome);
      return new(sets, [], -1, outcome.Error, [outcome]);
    }

    private static SqlBatchOutcome FailedBatch(SqlScriptBatch batch, int number, long started, Exception exception, int injectedLines = 0) {
      var sqlError = (exception as SqlException)?.Errors.Cast<SqlError>().FirstOrDefault(item => item.Class > 10 && item.LineNumber > 0);
      return SqlBatchOutcome.Failure(batch, number, (long)Stopwatch.GetElapsedTime(started).TotalMilliseconds,
        exception.Message, sqlError?.LineNumber ?? 0, sqlError?.Procedure, injectedLines);
    }

    private static string QueryParameterType(BoundSqlParameter parameter) {
      var typed = TypedSqlParameters.Create(parameter);
      return typed.SqlDbType switch {
        SqlDbType.NVarChar => "nvarchar(4000)",
        SqlDbType.Decimal => $"decimal(38,{(typed.Value is decimal value ? (decimal.GetBits(value)[3] >> 16) & 0xff : 18)})",
        _ => typed.SqlDbType.ToString()
      };
    }

    // Migration scripts may include PRINT statements and one or more SELECTs.
    // ExecuteNonQuery discards both, so use a reader and turn every result set
    // into durable deployment-log output instead.
    //
    // The script is cut on GO separators (see SqlBatchSplitter) and each batch
    // is sent as its own command on the one connection, so session state - the
    // dry-run settings, an open simulated transaction - carries across batches.
    public async Task<SqlExecutionResult> ExecuteAsync(string connectionString, string sql, DryRunMode dryRun) {
      var output = new SqlOutputBuffer(configuration);
      await using var conn = new SqlConnection(connectionString);
      conn.InfoMessage += (_, e) => {
        foreach (SqlError error in e.Errors) output.Add($"SQL message: {error.Message}");
      };
      await conn.OpenAsync();
      var preamble = "SET XACT_ABORT ON;";
      if (dryRun == DryRunMode.CompileOnly) preamble += " SET NOEXEC ON;";
      if (dryRun == DryRunMode.TransactionSimulated) preamble += " BEGIN TRAN;";
      var postamble = dryRun switch {
        DryRunMode.CompileOnly => "SET NOEXEC OFF;",
        DryRunMode.TransactionSimulated => "ROLLBACK;",
        _ => string.Empty };
      var progress = new BatchProgress();
      try {
        // Own batches, so a script that opens with CREATE FUNCTION/PROCEDURE/VIEW
        // (which must be the first statement in its batch) isn't preceded by SETs.
        await RunBatchAsync(conn, preamble, output, progress, timeoutSeconds:scriptTimeoutSeconds);
        foreach (var batch in SqlBatchSplitter.Split(sql)) await RunBatchAsync(conn, batch, output, progress, timeoutSeconds:scriptTimeoutSeconds);
        if (postamble.Length > 0) await RunBatchAsync(conn, postamble, output, progress, timeoutSeconds:scriptTimeoutSeconds);

        if (progress.RowsAffected >= 0) output.Add($"Affected rows: {progress.RowsAffected}");
        output.Add("SQL completed successfully.");
        Log.Information("Executed SQL block length={Length} dryRun={DryRun}", sql.Length, dryRun);
        return new SqlExecutionResult(true, output.Finish(), null);
      } catch (Exception ex) {
        Log.Error(ex, "SQL execution failed"); output.Add($"ERROR: {ex.Message}");
        return new SqlExecutionResult(false, output.Finish(), ex.Message);
      }
    }

    internal async Task<SqlExecutionResult> ExecuteOnConnectionAsync(SqlConnection conn, SqlTransaction? transaction, string sql, bool compileOnly, int timeoutSeconds, CancellationToken ct = default, IReadOnlyList<BoundSqlParameter>? parameters = null, ScriptAbort? abort = null) {
      var output = new SqlOutputBuffer(configuration); var progress = new BatchProgress();
      var errors = new List<string>(); (int Number, bool TransactionOpen) last = default;
      SqlInfoMessageEventHandler messages = (_,args) => {
        foreach(SqlError error in args.Errors) {
          if(error.Class <= 10) { output.Add($"SQL message: {error.Message}"); continue; }
          errors.Add(error.Message); last = (error.Number, transaction?.Connection is not null);
        }
      };
      conn.InfoMessage += messages;
      // Reports each error as it arrives, in order with the end of the transaction.
      // An exception would only come after both.
      conn.FireInfoMessageEventOnUserErrors = abort is not null;
      try {
        await RunBatchAsync(conn, "SET XACT_ABORT ON;" + (compileOnly ? " SET NOEXEC ON;" : ""), output, progress, transaction, timeoutSeconds, ct);
        foreach(var batch in SqlBatchSplitter.Split(sql)) {
          await RunBatchAsync(conn,batch,output,progress,transaction,timeoutSeconds,ct,parameters);
          if(errors.Count == 0) continue;
          if(last.TransactionOpen) abort!.Error = last.Number;
          throw new InvalidOperationException(string.Join(Environment.NewLine, errors));
        }
        if(compileOnly) await RunBatchAsync(conn,"SET NOEXEC OFF;",output,progress,transaction,timeoutSeconds,ct);
        if(progress.RowsAffected>=0)output.Add($"Affected rows: {progress.RowsAffected}");
        output.Add("SQL completed successfully.");return new SqlExecutionResult(true,output.Finish(),null);
      } catch(OperationCanceledException){throw;}
      catch(Exception exception){
        var message=exception is SqlException && errors.Count>0?string.Join(Environment.NewLine,errors.Append(exception.Message)):exception.Message;
        output.Add($"ERROR: {message}");return new SqlExecutionResult(false,output.Finish(),message);
      }
      finally {
        conn.FireInfoMessageEventOnUserErrors = false;
        conn.InfoMessage -= messages;
        if(compileOnly && conn.State==ConnectionState.Open) {
          try {await using var reset=conn.CreateCommand();reset.CommandText="SET NOEXEC OFF;";reset.CommandTimeout=5;await reset.ExecuteNonQueryAsync(CancellationToken.None);}catch{ }
        }
      }
    }

    private sealed class BatchProgress {
      public int ResultSets;
      public int RowsAffected = -1;
    }

    private static async Task RunBatchAsync(SqlConnection conn, string batch, SqlOutputBuffer output, BatchProgress progress, SqlTransaction? transaction = null, int timeoutSeconds = 0, CancellationToken ct = default, IReadOnlyList<BoundSqlParameter>? parameters = null) {
      await using var cmd = conn.CreateCommand();
      if(parameters is not null)foreach(var parameter in parameters)cmd.Parameters.Add(TypedSqlParameters.Create(parameter));
      cmd.CommandText = batch;
      cmd.CommandType = CommandType.Text;
      cmd.Transaction = transaction;
      cmd.CommandTimeout = timeoutSeconds;
      var recordsAffected = await InterruptibleAsync(cmd, () => {
        using var reader = cmd.ExecuteReader(CommandBehavior.SequentialAccess);
        do {
          if (reader.FieldCount == 0) continue;

          progress.ResultSets++;
          var columns = Enumerable.Range(0, Math.Min(reader.FieldCount,32)).Select(i=>Limit(reader.GetName(i))).ToArray();
          output.Add($"Result set {progress.ResultSets}: {string.Join(" | ", columns)}");
          while (reader.Read()) {
            if(!output.CanCaptureRow){output.Omitted();break;}
            var values = new string[Math.Min(reader.FieldCount,32)];
            for (var i = 0; i < values.Length; i++) values[i] = ReadBoundedValue(reader,i,output);
            if(reader.FieldCount>values.Length)output.Omitted();
            output.Row(string.Join(" | ", values));
          }
        } while (reader.NextResult());
        return reader.RecordsAffected;
      }, ct);

      if (recordsAffected >= 0) progress.RowsAffected = Math.Max(progress.RowsAffected, 0) + recordsAffected;
    }

    // SqlClient keeps an async command locked while it waits for more of a batch
    // that already sent a message (RAISERROR ... WITH NOWAIT), so a token only
    // takes effect after the batch has finished writing. A synchronous reader
    // leaves the command free, and Cancel then stops the statement on the server.
    private static async Task<int> InterruptibleAsync(SqlCommand command, Func<int> read, CancellationToken ct) {
      ct.ThrowIfCancellationRequested();
      var work = Task.Factory.StartNew(read, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
      try { await work.WaitAsync(ct); }
      catch (OperationCanceledException) when (ct.IsCancellationRequested) { /* the outcome of the batch is read below */ }
      // Repeated because a Cancel sent before the batch reached the server does nothing.
      while (!work.IsCompleted) {
        try { command.Cancel(); } catch (Exception exception) { Log.Warning(exception, "SQL cancellation could not be sent"); }
        await Task.WhenAny(work, Task.Delay(250, CancellationToken.None));
      }
      return await work;
    }

    private static string Limit(string value)=>value.Length>2048?value[..2048]+" [truncated]":value;
    private static string ReadBoundedValue(SqlDataReader reader,int ordinal,SqlOutputBuffer output)
    {
      if(reader.IsDBNull(ordinal))return "NULL";
      if(reader.GetFieldType(ordinal)==typeof(string)){
        var chars=new char[2049];var count=(int)reader.GetChars(ordinal,0,chars,0,chars.Length);
        if(count>2048){output.Omitted();return new string(chars,0,2048)+" [truncated]";}
        return new string(chars,0,count);
      }
      if(reader.GetFieldType(ordinal)==typeof(byte[])){
        var bytes=new byte[1025];var count=(int)reader.GetBytes(ordinal,0,bytes,0,bytes.Length);
        if(count>1024)output.Omitted();
        return "0x"+Convert.ToHexString(bytes,0,Math.Min(count,1024))+(count>1024?" [truncated]":"");
      }
      return Limit(FormatValue(reader.GetValue(ordinal)));
    }

    private static string FormatValue(object value) => value switch {
      DBNull => "NULL",
      byte[] bytes => "0x" + Convert.ToHexString(bytes),
      DateTime dateTime => dateTime.ToString("O", CultureInfo.InvariantCulture),
      DateTimeOffset dateTimeOffset => dateTimeOffset.ToString("O", CultureInfo.InvariantCulture),
      IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
      _ => value.ToString() ?? string.Empty
    };
  }
}
