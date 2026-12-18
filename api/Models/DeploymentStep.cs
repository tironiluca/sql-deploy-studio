namespace SqlDeploy.Api.Models;

public static class StepStates
{
    public const string Running="Running", Committed="Committed", Failed="Failed", NeedsReconciliation="NeedsReconciliation",
        Simulated="Simulated", CompileChecked="CompileChecked", Reviewed="Reviewed";
}

public sealed class DeploymentStep
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid DeploymentId { get; set; }
    public Guid? AttemptId { get; set; }
    public Guid TargetId { get; set; }
    public string TargetName { get; set; }="";
    public string Version { get; set; }="";
    public string Direction { get; set; }="";
    public string TransactionMode { get; set; }="Atomic";
    public string MigrationHash { get; set; }="";
    public string ScriptHash { get; set; }="";
    public string DatabaseServer { get; set; }="";
    public string DatabaseName { get; set; }="";
    public string State { get; set; }=StepStates.Running;
    public string? Message { get; set; }
    public DateTime StartedAtUtc { get; set; }=DateTime.UtcNow;
    public DateTime? FinishedAtUtc { get; set; }
    public string? ReviewedBy { get; set; }
    public string? ReviewNotes { get; set; }
}
