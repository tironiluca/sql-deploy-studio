using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SqlDeploy.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddPollingCaptureIntegrity : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Older diagnostics were stored before credential redaction existed.
            migrationBuilder.Sql("UPDATE SchemaPollingRuns SET Error = 'Historical diagnostic removed during credential-redaction upgrade; retry for sanitized details.' WHERE Error IS NOT NULL");
            migrationBuilder.AddColumn<string>(
                name: "BaselineRevision",
                table: "SchemaPollingRuns",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "CaptureAttemptCount",
                table: "SchemaPollingRuns",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "CaptureOptionsJson",
                table: "SchemaPollingRuns",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TaskSnapshotJson",
                table: "SchemaPollingRuns",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "BaselineRevision",
                table: "SchemaPollingRuns");

            migrationBuilder.DropColumn(
                name: "CaptureAttemptCount",
                table: "SchemaPollingRuns");

            migrationBuilder.DropColumn(
                name: "CaptureOptionsJson",
                table: "SchemaPollingRuns");

            migrationBuilder.DropColumn(
                name: "TaskSnapshotJson",
                table: "SchemaPollingRuns");
        }
    }
}
