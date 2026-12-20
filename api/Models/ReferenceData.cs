namespace SqlDeploy.Api.Models;

public sealed class ReferenceDataPreview : IWorkspaceResource
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string? WorkspaceId { get; set; }
    public Guid ActorUserId { get; set; }
    public Guid SourceTargetId { get; set; }
    public Guid DestinationTargetId { get; set; }
    public string ProfileBindingsJson { get; set; } = "[]";
    public string SpecificationJson { get; set; } = "{}";
    public string EncryptedCapture { get; set; } = "";
    public string Fingerprint { get; set; } = "";
    public DateTime ExpiresAtUtc { get; set; } = DateTime.UtcNow.AddMinutes(30);
}
public sealed record ReferenceTableSpec(string Schema, string Table, string[] Keys, string[]? IgnoredColumns=null,
    string StringComparison="Ordinal", string IdentityMode="Reject", int MaxRows=1000);
public sealed record ReferenceCompareRequest(Guid SourceTargetId, Guid DestinationTargetId, ReferenceTableSpec Table);
public sealed record ReferenceColumn(string Name,string Type,bool Identity=false,int Size=0,byte Precision=0,byte Scale=0,bool Nullable=true,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? NativeType = null);
public sealed record ReferenceRows(ReferenceColumn[] Columns,string?[][] Rows);
public sealed record ReferenceChange(string Id,string Kind,string Key,string?[]? Before,string?[]? After);
public sealed record ReferenceCapture(ReferenceRows Source,ReferenceRows Destination);
public sealed record ReferenceCompareView(Guid Id,string Fingerprint,DateTime ExpiresAtUtc,ReferenceColumn[] Columns,
    int Inserts,int Updates,int Deletes,ReferenceChange[] Changes);
public sealed record ReferenceTableName(string Schema,string Table);
public sealed record ReferenceDependency(string Name,string Schema,string Table,string Column,string ReferencedColumn);
public sealed record ReferenceTableMetadata(string Schema,string Table,string[] Keys,ReferenceDependency[] References);
public sealed record ReferenceBatchRequest(Guid SourceTargetId,Guid DestinationTargetId,ReferenceTableName[] Tables,
    string StringComparison="Ordinal",int MaxRows=1000);
public sealed record ReferenceTableCapture(ReferenceTableSpec Specification,ReferenceCapture Capture,
    ReferenceTableMetadata SourceMetadata,ReferenceTableMetadata DestinationMetadata);
public sealed record ReferenceTableComparison(ReferenceTableSpec Specification,ReferenceColumn[] Columns,
    int Inserts,int Updates,ReferenceChange[] Changes);
public sealed record ReferenceBatchView(Guid Id,string Fingerprint,DateTime ExpiresAtUtc,
    int Inserts,int Updates,ReferenceTableComparison[] Tables);
