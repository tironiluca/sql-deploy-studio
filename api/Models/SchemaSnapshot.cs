namespace SqlDeploy.Api.Models {
  public class SchemaSnapshot : IWorkspaceResource {
    public string? WorkspaceId { get; set; }
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Engine { get; set; } = DatabaseEngines.SqlServer;
    public Guid? SourceTargetId { get; set; }
    public string? SourceEnvironment {get;set;}
    public string SourceTargetName { get; set; } = string.Empty; // denormalized, survives target deletion
    public string Environment { get; set; } = string.Empty; // free text, e.g. "Prod", "QA"
    public string? Description { get; set; }
    public string[] ObjectTypes { get; set; } = Array.Empty<string>(); // which types were captured
    public string Content { get; set; } = string.Empty; // JSON array of SchemaSnapshotObject
    public int ObjectCount { get; set; }
    public string CapturedBy { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
  }
}
