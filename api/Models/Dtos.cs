using System.Text.Json.Serialization;

namespace SqlDeploy.Api.Models {
  public record CreateTargetDto(string Name, string ConnectionString, string[]? Tags, string Folder = "", string Environment = "", string Description = "", bool AllowBackgroundUse = false, string? HeaderColor = null, string? ServerAlias = null, string Engine = DatabaseEngines.SqlServer);
  public record UpdateTargetDto(string Name, string? ConnectionString, string[]? Tags, string? Revision = null, string Folder = "", string Environment = "", string Description = "", bool? AllowBackgroundUse = null, string? HeaderColor = null, string? ServerAlias = null);
  public record TargetView(Guid Id, string Name, string[] Tags, string ConnectionStringMasked, string? WorkspaceId = null, string? Revision = null, string Folder = "", string Environment = "", string Description = "", bool? AllowBackgroundUse = null, Services.ConnectionContext? ConnectionContext = null, Services.ConnectionContext? EditableConnectionContext = null, string Engine = DatabaseEngines.SqlServer);
  public record DeploymentRequest(DeployMode Mode, Guid[] TargetIds, string[]? Versions, string? ToVersion, DateTime? ScheduledForUtc = null, Dictionary<Guid, Guid>? ProfileSelections = null, Guid? ReleaseId = null, Guid? PlanId = null, Dictionary<string, System.Text.Json.JsonElement>? Parameters = null);

  public record CurrentUserView(string? Name, bool CanApprove);

  public record RunQueryDto(string Sql, Guid? ProfileId = null);
  public record QueryResultView(string[] Columns, object?[][] Rows, int RowCount, bool Truncated,
    QueryResultView[]? ResultSets = null, string[]? Messages = null, int? RecordsAffected = null, string? Error = null,
    Services.SqlBatchOutcome[]? Batches = null) {
    public static QueryResultView FromScript(Services.SqlQueryScriptResult script) {
      var sets = script.ResultSets.Select(result => new QueryResultView(result.Columns, result.Rows.ToArray(), result.Rows.Count, result.Truncated)).ToArray();
      var first = sets.FirstOrDefault();
      return new(first?.Columns ?? [], first?.Rows ?? [], first?.RowCount ?? 0, first?.Truncated ?? false,
        sets, script.Messages.ToArray(), script.RecordsAffected >= 0 ? script.RecordsAffected : null, script.Error, script.Batches.ToArray());
    }
  }
  public record RunQueriesDto(Guid[] TargetIds, string Sql, bool RecordHistory = false, Dictionary<Guid, Guid>? ProfileSelections = null,
    ReleaseParameter[]? ParameterDefinitions = null, Dictionary<string, System.Text.Json.JsonElement>? Parameters = null, bool Compare = false);
  public record QueryTargetResultView(Guid TargetId, string TargetName, QueryResultView? Result, string? Error, Services.ConnectionContext? ConnectionContext = null);

  // Read-only database explorer. These models are used by the app-facing REST
  // endpoints and are also the result payloads returned through /mcp.
  public record DatabaseTableView(string Schema, string Name, int ColumnCount);
  public record DatabaseNamedObjectView(string Schema, string Name);
  public record DatabaseRoutineView(string Schema, string Name, string Type);
  public record DatabaseTypeView(string Schema, string Name, string Type, string? BaseType, bool IsNullable);
  public record DatabaseSynonymView(string Schema, string Name, string BaseObjectName);
  public record DatabaseCatalogView(DatabaseTableView[] Tables, DatabaseNamedObjectView[] Views, DatabaseRoutineView[] Routines,
    DatabaseTypeView[] UserDefinedTypes, DatabaseSynonymView[] Synonyms, string Engine = DatabaseEngines.SqlServer);
  // IsIdentity / IsComputed / IsGeneratedAlways flag columns the database fills in
  // itself, so a generated INSERT must leave them out.
  public record DatabaseColumnView(int Ordinal, string Name, string Type, bool IsNullable, bool IsIdentity = false, bool IsComputed = false, bool IsGeneratedAlways = false);
  public record DatabaseParameterView(int Ordinal, string? Name, string Type, bool IsOutput, bool IsInputOutput = false);
  public record DatabaseObjectDetailView(string Schema, string Name, string Type, string? Definition, bool DefinitionTruncated, DatabaseColumnView[] Columns, DatabaseParameterView[] Parameters,
    bool UsesAnsiNulls = true, bool UsesQuotedIdentifier = true);
  public record DatabaseObjectScriptView(string Schema, string Name, string Type, string Script);
  public record DatabaseRelationshipView(string ForeignKeyName, string FromSchema, string FromTable, string FromColumn, string ToSchema, string ToTable, string ToColumn, bool IsDisabled);

  // Schema compare intentionally returns the source and destination text rather
  // than an HTML diff.  That keeps the API useful to other clients and lets the
  // UI render a proper line-by-line comparison without trusting any SQL as HTML.
  public record SchemaCompareOptions(
    bool IgnoreCase, bool IgnoreWhitespace, bool IgnoreComments, bool IgnoreIdentifierDelimiters, string? DefaultSchema, bool IgnoreDefaultSchemaQualifiers,
    bool IgnoreColumnCollation = false, bool IgnoreIdentitySeed = false, bool IgnoreIncrement = false,
    bool IgnoreWithNocheckOnCheckConstraints = false, bool IgnoreWithNocheckOnForeignKeys = false,
    bool IgnoreCheckConstraintValueOrder = false,
    // Column order counts as a difference, and the update script rebuilds a table through a temporary copy to match the source order.
    bool MatchSourceColumnOrder = false,
    // The update script stops before changing anything if a table or stored column drop could lose data.
    bool BlockOnPossibleDataLoss = false);
  // Either side of a compare/script request names a live connection or a
  // stored snapshot - exactly one of the two must be set. This is what lets
  // a saved SchemaSnapshot stand in for a live target on either side.
  public record SchemaEndpointRequest(Guid? TargetId, Guid? SnapshotId);
  public record SchemaCompareRequest(SchemaEndpointRequest Source, SchemaEndpointRequest Destination, string[]? ObjectTypes, SchemaCompareOptions? Options);
  public record SchemaObjectView(string Key, string Schema, string Name, string Type, string? SourceDefinition, string? DestinationDefinition, string Status, bool CanGenerateUpdate,
    ConstraintNameMismatchView[]? NameMismatches = null, ConstraintNameMismatchView[]? RenameMismatches = null, ColumnOrderMismatchView? ColumnOrderMismatch = null);
  public record ColumnOrderMismatchView(string[] SourceColumns, string[] DestinationColumns, bool CanReorder, string? Reason);
  public record SchemaConstraintRenameProposal(string ObjectKey, string SourceName, string DestinationName, string NewName);
  public record BuildSchemaAdjustmentScriptRequest(SchemaEndpointRequest Source, SchemaEndpointRequest Destination, string[]? ObjectKeys, string TargetSide,
    SchemaConstraintRenameProposal[]? Renames = null);
  public record SchemaAdjustmentScriptView(string TargetSide, string TargetLabel, string Script, int ObjectCount, int ChangeCount);
  // A source constraint and a destination constraint that are identical apart
  // from their (auto-generated looking) names; the UI offers to ignore these.
  // SuggestedName is a conventional replacement (PK_Orders, FK_Orders_UserId, ...)
  // the UI pre-fills when the user chooses to rename the pair on both databases.
  public record ConstraintNameMismatchView(string Kind, string SourceName, string DestinationName, string SuggestedName);
  public record ConstraintRenameItem(string SourceName, string DestinationName, string NewName);
  public record BuildConstraintRenameScriptRequest(SchemaEndpointRequest Source, SchemaEndpointRequest Destination, string ObjectKey, ConstraintRenameItem[]? Renames);
  public record ConstraintRenameScriptView(string SourceLabel, string DestinationLabel, string SourceScript, string DestinationScript);
  public record SchemaCompareNameOverrideView(Guid Id, string ObjectKey, string Schema, string Table, string ConstraintName, string CreatedBy, DateTime CreatedAt);
  public record CreateSchemaCompareNameOverridesDto(string ObjectKey, string[]? ConstraintNames);
  public record SchemaCompareView(string SourceLabel, string DestinationLabel, SchemaObjectView[] Objects);
  public record BuildSchemaUpdateScriptRequest(SchemaEndpointRequest Source, SchemaEndpointRequest Destination, string[]? ObjectKeys, bool IncludeDrops, string[]? ObjectTypes, SchemaCompareOptions? Options);
  public record SchemaUpdateScriptView(string Script, int ObjectCount, Services.ScriptIssue[]? Issues = null);

  public record CreateSchemaSnapshotDto(Guid TargetId, string Environment, string? Description, string[]? ObjectTypes);
  public record SchemaSnapshotSummaryView(Guid Id, string SourceTargetName, string Environment, string? Description, string[] ObjectTypes, int ObjectCount, string CapturedBy, DateTime CreatedAt, string Engine = DatabaseEngines.SqlServer);
  public record SchemaSnapshotObjectSummary(string Key, string Schema, string Name, string Type);
  public record SchemaSnapshotDetailView(Guid Id, string SourceTargetName, string Environment, string? Description, string[] ObjectTypes, string CapturedBy, DateTime CreatedAt, SchemaSnapshotObjectSummary[] Objects, string Engine = DatabaseEngines.SqlServer);

  // A clone always targets a new, empty database. Keeping the request to two
  // registered targets means connection strings never have to leave the API.
  // DataTables selects which tables also receive their rows; null means every
  // table. ExcludedTables can independently omit whole tables.
  public record CloneTableKey(string Schema, string Name);
  public record CloneDatabaseRequest(Guid SourceTargetId, Guid? DestinationTargetId, CloneTableKey[]? DataTables);
  public record CloneScriptRequest(Guid SourceTargetId, CloneTableKey[] DataTables, CloneRowFilter[] Filters, CloneMask[] Masks, CloneTableKey[]? ExcludedTables = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool UseReadCommitted = false);
  public record CloneDatabaseView(string SourceTargetName, string DestinationTargetName, int TableCount, long RowCount);
  // Read-only preview shown before a clone runs. SchemaObjects reuses the
  // schema-compare view so "SourceOnly" reads as "will be created" and any
  // other status flags an object that already exists in the destination.
  public record CloneTablePreviewView(string Schema, string Name, long RowCount, bool HasIdentity);
  public record CloneDatabasePreviewView(string SourceTargetName, string DestinationTargetName, bool DestinationIsEmpty, SchemaObjectView[] SchemaObjects, CloneTablePreviewView[] Tables, long TotalRowCount);

  public record MigrationFileView(string File, string Version, bool HasDown, DateTime ModifiedAt,
    string Topic = "", string ReleaseVersion = "", int Step = 0, string Revision = "");
  public record MigrationUploadView(string File, string Version);
  public record MigrationScriptView(string File, string Version, string Content, string Revision,
    string Topic = "", string ReleaseVersion = "", int Step = 0);
  public record UpdateMigrationRequest(string Content, string Revision, Services.MigrationMetadata? Metadata = null);
  public record AdaptMigrationRequest(string Content, string? FileName = null, string Engine = DatabaseEngines.SqlServer);

  public record DeploymentSummaryView(Guid Id, DeployMode Mode, string Status, string RequestedBy, DateTime CreatedAt, int TargetCount, string? ToVersion, string? ApprovedBy, DateTime? ScheduledForUtc = null);
  public record DeploymentPreviewTargetView(Guid Id, string Name, string[] Tags, Services.ConnectionContext? ConnectionContext = null);
  // Findings are the static-check warnings for this script (see MigrationLinter);
  // Environment policies can require review without High/Warning findings.
  public record DeploymentPreviewMigrationView(string Version, string Direction, string Sql, SqlDeploy.Api.Services.MigrationFinding[]? Findings = null, string TransactionMode = "Atomic");
  public record DeploymentApprovalPreviewView(
    Guid Id, DeployMode Mode, string RequestedBy, DateTime CreatedAt, string? ToVersion,
    DeploymentPreviewTargetView[] Targets, DeploymentPreviewMigrationView[] Migrations, DateTime? ScheduledForUtc = null, Guid? ReleaseId = null, string? ReleaseSha256 = null, Guid? PlanId = null, string? PlanSha256 = null, PlanDocument? Plan = null);
  public record DeploymentTargetStatusView(Guid TargetId, string TargetName, string Status, DateTime? StartedAt, DateTime? FinishedAt, string? Message, Services.ConnectionContext? ConnectionContext = null);
  public record DeploymentLogView(Guid TargetId, string TargetName, string Level, string Message, DateTime Timestamp);
  public record DeploymentScriptView(Guid Id, Guid TargetId, string TargetName, string Version, string FileName, string Direction, string Sql, DateTime CapturedAt);
  public record DeploymentDetailView(
    Guid Id, DeployMode Mode, string Status, string RequestedBy, DateTime CreatedAt, string? ToVersion, string[] Versions,
    string? ApprovedBy, DateTime? ApprovedAt, string? RejectedBy, DateTime? RejectedAt, string? RejectionReason,
    DeploymentTargetStatusView[] Targets, DeploymentLogView[] Logs,
    DateTime? ScheduledForUtc = null, string? CancelledBy = null, DateTime? CancelledAt = null, string? CancelReason = null,
    DateTime? CancellationRequestedAtUtc = null, string? CancellationRequestedBy = null,
    DateTime? PauseRequestedAtUtc = null, string? PauseRequestedBy = null, bool LogsTruncated = false, bool CanControl = false, DateTime? ObservationUntilUtc = null);
  public record RejectDeploymentDto(string? Reason);
  public record CancelDeploymentDto(string? Reason);

  public record CreatePipelineStageDto(string Name, Guid[] TargetIds, Guid? PlanId = null, Dictionary<string, System.Text.Json.JsonElement>? Parameters = null);
  public record CreatePipelineRequest(string? Label, DeployMode Mode, string[]? Versions, string? ToVersion, CreatePipelineStageDto[] Stages, Dictionary<Guid, Guid>? ProfileSelections = null, Guid? ReleaseId = null, Services.RolloutSettings? Rollout = null);
  public record ProgressivePipelineRequest(string? Label,Guid ReleaseId,Guid[] TargetIds,Guid[] CanaryTargetIds,Services.RolloutSettings? Settings=null,Dictionary<Guid,Guid>? ProfileSelections=null,Dictionary<string,System.Text.Json.JsonElement>? Parameters=null);
  public record PipelineStageView(int StageIndex, string StageName, Guid DeploymentId, string Status, int TargetCount, DateTime? ObservationUntilUtc = null);
  public record PipelineSummaryView(Guid Id, string? Label, DeployMode Mode, DateTime CreatedAt, string RequestedBy, int StageCount, string OverallStatus);
  public record PipelineDetailView(Guid Id, string? Label, DeployMode Mode, DateTime CreatedAt, string RequestedBy, PipelineStageView[] Stages);
}
