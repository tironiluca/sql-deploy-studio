using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace SqlDeploy.Api.Persistence.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261126155500_KeepPollingRetryDataOnlyWhileActive")]
public sealed class KeepPollingRetryDataOnlyWhileActive : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(name: "PushBaseCommitHash", table: "SchemaPollingRuns", type: "TEXT", nullable: true);
        migrationBuilder.Sql("""
            UPDATE SchemaPollingRuns
            SET CaptureJson = NULL, CaptureOptionsJson = NULL, TaskSnapshotJson = NULL,
                BaseManifestHash = NULL, CommitMessage = NULL
            WHERE Status IN ('Published', 'NoChange') OR (Status = 'Failed' AND CaptureJson IS NULL)
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "PushBaseCommitHash", table: "SchemaPollingRuns");
    }
}
