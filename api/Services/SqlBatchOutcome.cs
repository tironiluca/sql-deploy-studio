namespace SqlDeploy.Api.Services;

public record SqlBatchOutcome(int BatchNumber, int StartLine, int EndLine, bool Succeeded,
    long ElapsedMilliseconds, int? RecordsAffected = null, string? Error = null,
    int? ErrorLine = null, string? Procedure = null, int? ProcedureLine = null, string[]? Messages = null)
{
    internal static SqlBatchOutcome Failure(SqlScriptBatch batch, int number, long elapsed, string error,
        int reportedLine = 0, string? procedure = null, int injectedLines = 0)
    {
        var inProcedure = !string.IsNullOrEmpty(procedure);
        var line = batch.StartLine + reportedLine - injectedLines - 1;
        return new(number, batch.StartLine, batch.EndLine, false, elapsed, Error:error,
            ErrorLine:!inProcedure && reportedLine > 0 && line >= batch.StartLine && line <= batch.EndLine ? line : null,
            Procedure:inProcedure ? procedure : null, ProcedureLine:inProcedure && reportedLine > 0 ? reportedLine : null);
    }
}
