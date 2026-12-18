using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SqlDeploy.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddDurableCloneJobs : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "CloneJobs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    WorkspaceId = table.Column<string>(type: "TEXT", nullable: true),
                    ActorUserId = table.Column<Guid>(type: "TEXT", nullable: false),
                    SourceTargetId = table.Column<Guid>(type: "TEXT", nullable: false),
                    DestinationTargetId = table.Column<Guid>(type: "TEXT", nullable: false),
                    EncryptedRequest = table.Column<string>(type: "TEXT", nullable: false),
                    RequestSha256 = table.Column<string>(type: "TEXT", nullable: false),
                    ProfileBindingsJson = table.Column<string>(type: "TEXT", nullable: false),
                    ActiveDestinationKey = table.Column<string>(type: "TEXT", nullable: true),
                    ServerName = table.Column<string>(type: "TEXT", nullable: false),
                    DatabaseName = table.Column<string>(type: "TEXT", nullable: false),
                    Status = table.Column<string>(type: "TEXT", nullable: false),
                    Phase = table.Column<string>(type: "TEXT", nullable: false),
                    TablesCopied = table.Column<int>(type: "INTEGER", nullable: false),
                    RowsCopied = table.Column<long>(type: "INTEGER", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ExpiresAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    FinishedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    CancellationRequestedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    CleanupRequestedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true),
                    CleanupActorUserId = table.Column<Guid>(type: "TEXT", nullable: true),
                    CleanupBindingJson = table.Column<string>(type: "TEXT", nullable: true),
                    ClaimNonce = table.Column<string>(type: "TEXT", nullable: true),
                    LeaseExpiresAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CloneJobs", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_CloneJobs_ActiveDestinationKey",
                table: "CloneJobs",
                column: "ActiveDestinationKey",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_CloneJobs_Status_LeaseExpiresAtUtc",
                table: "CloneJobs",
                columns: new[] { "Status", "LeaseExpiresAtUtc" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CloneJobs");
        }
    }
}
