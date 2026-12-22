using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using SqlDeploy.Api.Models;

namespace SqlDeploy.Api.Services;

public sealed record ValidationOutcome(string Status, string Evidence, bool Truncated = false);
public sealed class ValidationGateException(string assertionId,string phase,string status) : InvalidOperationException($"{phase}-deployment validation {assertionId}: {status}. Review validation evidence before requesting recovery.");

public sealed class ValidationGateService
{
    private readonly DeploymentWorkStore work;
    private readonly Func<SqlConnection,SqlTransaction?,ReleaseAssertion,BoundSqlParameter[],CancellationToken,Task<ValidationOutcome>> evaluate;
    public ValidationGateService(DeploymentWorkStore work) : this(work,EvaluateSqlAsync) {}
    internal ValidationGateService(DeploymentWorkStore work,Func<SqlConnection,SqlTransaction?,ReleaseAssertion,BoundSqlParameter[],CancellationToken,Task<ValidationOutcome>> evaluate) {this.work=work;this.evaluate=evaluate;}
    public Task RunAsync(Deployment deployment,Guid? attemptId,Target target,PlanDocument plan,string phase,SqlConnection connection,SqlTransaction? transaction,CancellationToken ct)
        => RunChecksAsync(deployment,attemptId,target,plan,phase,assertion=>evaluate(connection,transaction,assertion,plan.Parameters,ct),ct);

    internal Task RunNativeAsync(Deployment deployment,Guid? attemptId,Target target,PlanDocument plan,string phase,DbConnection connection,DbTransaction? transaction,CancellationToken ct)
        => RunChecksAsync(deployment,attemptId,target,plan,phase,assertion=>EvaluateNativeAsync(connection,transaction,assertion,plan.Parameters,ct),ct);

    private async Task RunChecksAsync(Deployment deployment,Guid? attemptId,Target target,PlanDocument plan,string phase,Func<ReleaseAssertion,Task<ValidationOutcome>> check,CancellationToken ct)
    {
        foreach(var assertion in (plan.Assertions ?? []).Where(a=>a.Phase==phase)) {
            ct.ThrowIfCancellationRequested();
            var skipped=phase=="Post" && plan.Mode==DeployMode.DryRunCompile;
            var started=System.Diagnostics.Stopwatch.GetTimestamp();
            var outcome=skipped?new ValidationOutcome("Skipped","Compile-only mode does not execute migrations; post-deployment checks require Apply or transaction simulation.")
                :await check(assertion);
            var duration=System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            await work.WriteAsync(db=>{
                db.ValidationEvidence.Add(new ValidationEvidence {DeploymentId=deployment.Id,ReleaseId=plan.ReleaseId,PlanId=deployment.PlanId!.Value,AttemptId=attemptId,TargetId=target.Id,
                    AssertionId=assertion.Id,Phase=phase,Status=outcome.Status,Evidence=outcome.Evidence,Truncated=outcome.Truncated,DurationMilliseconds=duration});
                return Task.CompletedTask;
            },attemptId);
            OperationsTelemetry.RecordValidation(duration,phase,outcome.Status);
            if(outcome.Status=="Cancelled")throw new OperationCanceledException(ct);
            if(outcome.Status!="Passed" && !skipped)throw new ValidationGateException(assertion.Id,phase,outcome.Status);
        }
    }

    internal static async Task<ValidationOutcome> EvaluateNativeAsync(DbConnection connection,DbTransaction? transaction,
        ReleaseAssertion assertion,BoundSqlParameter[] parameters,CancellationToken ct)
    {
        if (!NativeSql.IsSelect(assertion.Sql)) return new("SqlError","Only a supported read-only SELECT is allowed.");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(assertion.TimeoutSeconds));
        try
        {
            await using var owned = transaction is null ? await NativeSql.BeginReadAsync(connection,timeout.Token) : null;
            await using var command = connection.CreateCommand();
            command.Transaction = transaction ?? owned;
            command.CommandTimeout = assertion.TimeoutSeconds;
            command.CommandText = assertion.Sql;
            NativeSql.AddParameters(command,parameters);
            await using var reader = await command.ExecuteReaderAsync(System.Data.CommandBehavior.SequentialAccess,timeout.Token);
            var outcome = await EvaluateReaderAsync(reader,assertion,timeout.Token);
            timeout.Token.ThrowIfCancellationRequested();
            return outcome;
        }
        catch (Exception ex) when (ex is OperationCanceledException or DbException or InvalidOperationException or FormatException or OverflowException)
        {
            if (ct.IsCancellationRequested) return new("Cancelled","Validation was cancelled.");
            if (timeout.IsCancellationRequested) return new("Timeout","Validation exceeded its timeout.");
            return new("SqlError","Native SQL assertion failed. Check its SQL and database permissions.");
        }
    }

    internal static async Task<ValidationOutcome> EvaluateSqlAsync(SqlConnection connection,SqlTransaction? transaction,ReleaseAssertion assertion,BoundSqlParameter[] parameters,CancellationToken ct)
    {
        SqlTransaction? owned=null;
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);timeout.CancelAfter(TimeSpan.FromSeconds(assertion.TimeoutSeconds));
        try {
            if(transaction is null)owned=(SqlTransaction)await connection.BeginTransactionAsync(timeout.Token);
            await using var command=connection.CreateCommand();command.Transaction=transaction ?? owned;command.CommandText=assertion.Sql;command.CommandTimeout=assertion.TimeoutSeconds;
            foreach(var parameter in parameters)command.Parameters.Add(TypedSqlParameters.Create(parameter));
            await using var reader=await command.ExecuteReaderAsync(System.Data.CommandBehavior.SequentialAccess,timeout.Token);
            var outcome = await EvaluateReaderAsync(reader, assertion, timeout.Token);
            timeout.Token.ThrowIfCancellationRequested();
            return outcome;
        }
        catch(OperationCanceledException){return new(ct.IsCancellationRequested?"Cancelled":"Timeout",ct.IsCancellationRequested?"Validation was cancelled.":"Validation exceeded its timeout.");}
        catch(SqlException) when(ct.IsCancellationRequested){return new("Cancelled","Validation was cancelled.");}
        catch(SqlException ex) when(ex.Number==-2 || timeout.IsCancellationRequested){return new("Timeout","Validation exceeded its SQL timeout.");}
        catch(SqlException){return new("SqlError","SQL assertion failed. Check its SQL and authorized database permissions.");}
        catch(Exception ex) when(ex is FormatException or OverflowException or InvalidOperationException){return new("UnexpectedType","The assertion result did not match its declared type.");}
        finally {if(owned is not null){try{await owned.RollbackAsync(CancellationToken.None);}catch(Exception ex){throw new MigrationOutcomeUnknownException("Validation transaction rollback could not be confirmed. Reconcile the connection before retrying.",ex);}finally{await owned.DisposeAsync();}}}
    }

    internal static async Task<ValidationOutcome> EvaluateReaderAsync(DbDataReader reader,ReleaseAssertion assertion,CancellationToken ct=default)
    {
        if(reader.FieldCount<1)return new("UnexpectedShape","The assertion returned no result columns.");
        var row=await reader.ReadAsync(ct);
        if(assertion.Kind=="ZeroRows") {
            if(row)return new("Failed","Expected no rows; at least one row was returned.");
            if(await reader.NextResultAsync(ct))return new("UnexpectedShape","Expected one result set.");
            return new("Passed","No rows returned.");
        }
        if(assertion.Kind!="Scalar" || !row || reader.FieldCount!=1)return new("UnexpectedShape","Expected exactly one row and one column.");
        object? actual=null;var truncated=false;
        if(!await reader.IsDBNullAsync(0,ct)) {
            if(reader.GetFieldType(0)==typeof(string)) {
                using var text=reader.GetTextReader(0);var buffer=new char[4097];var length=await text.ReadBlockAsync(buffer.AsMemory(),ct);
                if(length>4096)return new("TruncatedEvidence","Scalar result exceeded the 4096-character comparison limit.",true);
                actual=new string(buffer,0,length);truncated=length>256;
            }else {
                var type=reader.GetFieldType(0);
                if(type!=typeof(int) && type!=typeof(long) && type!=typeof(decimal) && type!=typeof(bool) && type!=typeof(Guid) && type!=typeof(DateTime))
                    return new("UnexpectedType","The scalar SQL type is unsupported. Use an explicit SQL cast.");
                actual=reader.GetValue(0);
            }
        }
        if(await reader.ReadAsync(ct) || await reader.NextResultAsync(ct))return new("UnexpectedShape","Expected exactly one row, one column and one result set.");
        return CompareScalar(actual,assertion,truncated);
    }

    // When a release is frozen or planned. The check itself also reads expectations of older plans.
    internal static void ValidateExpected(ReleaseAssertion assertion) {
        if(assertion.Expected is not null)TypedSqlParameters.Validate(new("Expected",assertion.Type,JsonSerializer.SerializeToElement(assertion.Expected)));
    }

    internal static object? ExpectedValue(ReleaseAssertion assertion)=>assertion.Expected is null?null:TypedSqlParameters.Create(new("Expected",assertion.Type,JsonSerializer.SerializeToElement(assertion.Expected))).Value;

    internal static ValidationOutcome CompareScalar(object? actual,ReleaseAssertion assertion,bool truncated=false)
    {
        object? expected=ExpectedValue(assertion);
        if(actual is not null) {
            var valid=assertion.Type switch {"Int"=>actual is int,"BigInt"=>actual is long or int,"Decimal"=>actual is decimal or long or int,"Bit"=>actual is bool,"NVarChar"=>actual is string,"UniqueIdentifier"=>actual is Guid,"DateTime2"=>actual is DateTime,_=>false};
            if(!valid)return new("UnexpectedType","The scalar SQL type differs from the declared expectation.");
            if(assertion.Type=="BigInt")actual=Convert.ToInt64(actual,CultureInfo.InvariantCulture);
            if(assertion.Type=="Decimal")actual=Convert.ToDecimal(actual,CultureInfo.InvariantCulture);
        }
        var comparison=actual is null || expected is null ? (int?)null : actual is string text ? StringComparer.Ordinal.Compare(text,(string)expected) : ((IComparable)actual).CompareTo(expected);
        var equal=actual is null && expected is null || comparison==0;
        var passed=assertion.Operator switch {"Equal"=>equal,"NotEqual"=>!equal,"Greater"=>comparison>0,"Less"=>comparison<0,_=>false};
        var evidence=actual is null?"NULL":Convert.ToString(actual,CultureInfo.InvariantCulture) ?? "";
        if(evidence.Length>256){evidence=evidence[..256]+" [truncated]";truncated=true;}
        return new(passed?"Passed":"Failed","Scalar: "+evidence,truncated);
    }
}
