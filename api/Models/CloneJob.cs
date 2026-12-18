using System.Text.Json;
using System.Text.Json.Serialization;

namespace SqlDeploy.Api.Models;

public sealed class CloneJob : IWorkspaceResource
{
    public Guid Id {get;init;}=Guid.NewGuid();
    public string? WorkspaceId {get;set;}
    public Guid ActorUserId {get;init;}
    public Guid SourceTargetId {get;init;}
    public Guid DestinationTargetId {get;init;}
    public string EncryptedRequest {get;init;}="";
    public string RequestSha256 {get;init;}="";
    public string ProfileBindingsJson {get;init;}="[]";
    public string? ActiveDestinationKey {get;set;}
    public string ServerName {get;init;}="";
    public string DatabaseName {get;init;}="";
    public string Status {get;set;}="Queued";
    public string Phase {get;set;}="Waiting";
    public int TablesCopied {get;set;}
    public long RowsCopied {get;set;}
    public DateTime CreatedAtUtc {get;init;}=DateTime.UtcNow;
    public DateTime ExpiresAtUtc {get;init;}
    public DateTime? FinishedAtUtc {get;set;}
    public DateTime? CancellationRequestedAtUtc {get;set;}
    public DateTime? CleanupRequestedAtUtc {get;set;}
    public Guid? CleanupActorUserId {get;set;}
    public string? CleanupBindingJson {get;set;}
    public string? ClaimNonce {get;set;}
    public DateTime? LeaseExpiresAtUtc {get;set;}
}
public sealed record CloneRowFilter(string Schema,string Table,string Column,string Operator,string Type,JsonElement? Value=null);
public sealed record CloneMask(string Schema,string Table,string Column,string Kind);
public sealed record CreateCloneJobRequest(Guid SourceTargetId,Guid DestinationTargetId,CloneTableKey[] DataTables,CloneRowFilter[] Filters,CloneMask[] Masks,DateTime ExpiresAtUtc,bool IsolatedDisposableDestination,Dictionary<Guid,Guid>? ProfileSelections=null,CloneTableKey[]? ExcludedTables=null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool UseReadCommitted = false);
