using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using SqlDeploy.Api.Persistence;

#nullable disable

namespace SqlDeploy.Api.Persistence.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20260928090000_AddSchemaPolling")]
public partial class AddSchemaPolling : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(name: "SchemaPollingTasks", columns: table => new
        {
            Id = table.Column<Guid>(type: "TEXT", nullable: false), TargetId = table.Column<Guid>(type: "TEXT", nullable: false),
            PollIntervalMinutes = table.Column<int>(type: "INTEGER", nullable: false), RepositoryUrl = table.Column<string>(type: "TEXT", nullable: false),
            Branch = table.Column<string>(type: "TEXT", nullable: false), CredentialRef = table.Column<string>(type: "TEXT", nullable: false),
            Enabled = table.Column<bool>(type: "INTEGER", nullable: false), NextDueAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
            CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false), UpdatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
        }, constraints: table => table.PrimaryKey("PK_SchemaPollingTasks", x => x.Id));
        migrationBuilder.CreateTable(name: "SchemaPollingRuns", columns: table => new
        {
            Id = table.Column<Guid>(type: "TEXT", nullable: false), TaskId = table.Column<Guid>(type: "TEXT", nullable: false),
            ScheduledAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false), StartedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
            FinishedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true), Status = table.Column<string>(type: "TEXT", nullable: false),
            ObjectCount = table.Column<int>(type: "INTEGER", nullable: false), AddedCount = table.Column<int>(type: "INTEGER", nullable: false),
            ChangedCount = table.Column<int>(type: "INTEGER", nullable: false), RemovedCount = table.Column<int>(type: "INTEGER", nullable: false),
            AttemptCount = table.Column<int>(type: "INTEGER", nullable: false), RetryAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
            BaseManifestHash = table.Column<string>(type: "TEXT", nullable: true), CommitHash = table.Column<string>(type: "TEXT", nullable: true), Error = table.Column<string>(type: "TEXT", nullable: true), CaptureJson = table.Column<string>(type: "TEXT", nullable: true)
        }, constraints: table => table.PrimaryKey("PK_SchemaPollingRuns", x => x.Id));
        migrationBuilder.CreateIndex(name: "IX_SchemaPollingTasks_Enabled_NextDueAtUtc", table: "SchemaPollingTasks", columns: new[] { "Enabled", "NextDueAtUtc" });
        migrationBuilder.CreateIndex(name: "IX_SchemaPollingRuns_TaskId_Status_StartedAtUtc", table: "SchemaPollingRuns", columns: new[] { "TaskId", "Status", "StartedAtUtc" });
    }
    protected override void Down(MigrationBuilder migrationBuilder) { migrationBuilder.DropTable("SchemaPollingRuns"); migrationBuilder.DropTable("SchemaPollingTasks"); }
}
