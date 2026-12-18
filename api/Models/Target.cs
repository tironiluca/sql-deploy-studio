namespace SqlDeploy.Api.Models {
  public class Target : IWorkspaceResource {
    public string Engine { get; init; } = DatabaseEngines.SqlServer;
    public string? Server { get; set; }
    public string? Database { get; set; }
    public string? HeaderColor { get; set; }
    public string? ServerAlias { get; set; }
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public Services.ConnectionContext? ConnectionContext { get; set; }
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public Services.ConnectionContext? EditableConnectionContext { get; set; }
    public string? WorkspaceId { get; set; }
    public string Revision { get; set; } = Guid.NewGuid().ToString("N");
    public string Folder { get; set; } = "";
    public string Environment { get; set; } = "";
    public string Description { get; set; } = "";
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public string EncryptedConnectionString { get; set; } = string.Empty; // encrypted at rest
    public string[] Tags { get; set; } = Array.Empty<string>();
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
  }
}
