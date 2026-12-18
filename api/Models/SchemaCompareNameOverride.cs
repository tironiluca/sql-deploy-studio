namespace SqlDeploy.Api.Models {
  // One constraint name on one table that Schema Compare should treat as
  // insignificant. SQL Server generates names such as PK__Orders__3213E83F1A2B3C4D
  // from a hash, so the same constraint carries a different name in every
  // database it was created in. Rows are shared by everyone using the app
  // (the names are a fact about the databases, not a personal preference), and
  // are keyed by name rather than by environment pair so a single override
  // keeps working whichever two databases or snapshots are compared.
  public class SchemaCompareNameOverride : IWorkspaceResource {
    public string? WorkspaceId { get; set; }
    public Guid Id { get; set; } = Guid.NewGuid();
    public string ObjectKey { get; set; } = string.Empty; // e.g. "Table|dbo|Orders"
    public string ConstraintName { get; set; } = string.Empty;
    public string CreatedBy { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
  }
}
