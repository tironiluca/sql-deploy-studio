using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SqlDeploy.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddScopedDriftPolicies : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "DriftPolicies",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    WorkspaceId = table.Column<string>(type: "TEXT", nullable: true),
                    Name = table.Column<string>(type: "TEXT", nullable: false),
                    Environment = table.Column<string>(type: "TEXT", nullable: false),
                    BaselineSnapshotId = table.Column<Guid>(type: "TEXT", nullable: false),
                    BaselineSha256 = table.Column<string>(type: "TEXT", nullable: false),
                    DefinitionJson = table.Column<string>(type: "TEXT", nullable: false),
                    Revision = table.Column<string>(type: "TEXT", nullable: false),
                    Enabled = table.Column<bool>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DriftPolicies", x => x.Id);
                    table.ForeignKey(
                        name: "FK_DriftPolicies_SchemaSnapshots_BaselineSnapshotId",
                        column: x => x.BaselineSnapshotId,
                        principalTable: "SchemaSnapshots",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "DriftObservations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    WorkspaceId = table.Column<string>(type: "TEXT", nullable: true),
                    PolicyId = table.Column<Guid>(type: "TEXT", nullable: false),
                    PolicyRevision = table.Column<string>(type: "TEXT", nullable: false),
                    BaselineSnapshotId = table.Column<Guid>(type: "TEXT", nullable: false),
                    BaselineSha256 = table.Column<string>(type: "TEXT", nullable: false),
                    TargetId = table.Column<Guid>(type: "TEXT", nullable: false),
                    TargetRevision = table.Column<string>(type: "TEXT", nullable: false),
                    Environment = table.Column<string>(type: "TEXT", nullable: false),
                    DatabaseKey = table.Column<string>(type: "TEXT", nullable: false),
                    ActorUserId = table.Column<Guid>(type: "TEXT", nullable: false),
                    Status = table.Column<string>(type: "TEXT", nullable: false),
                    Fingerprint = table.Column<string>(type: "TEXT", nullable: false),
                    LiveSha256 = table.Column<string>(type: "TEXT", nullable: false),
                    EncryptedLiveJson = table.Column<string>(type: "TEXT", nullable: false),
                    FindingsJson = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DriftObservations", x => x.Id);
                    table.ForeignKey(
                        name: "FK_DriftObservations_DriftPolicies_PolicyId",
                        column: x => x.PolicyId,
                        principalTable: "DriftPolicies",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_DriftObservations_SchemaSnapshots_BaselineSnapshotId",
                        column: x => x.BaselineSnapshotId,
                        principalTable: "SchemaSnapshots",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "DriftDecisions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    WorkspaceId = table.Column<string>(type: "TEXT", nullable: true),
                    ObservationId = table.Column<Guid>(type: "TEXT", nullable: false),
                    PolicyId = table.Column<Guid>(type: "TEXT", nullable: false),
                    PolicyRevision = table.Column<string>(type: "TEXT", nullable: false),
                    TargetId = table.Column<Guid>(type: "TEXT", nullable: false),
                    ObjectKey = table.Column<string>(type: "TEXT", nullable: false),
                    FindingFingerprint = table.Column<string>(type: "TEXT", nullable: false),
                    Kind = table.Column<string>(type: "TEXT", nullable: false),
                    Reason = table.Column<string>(type: "TEXT", nullable: false),
                    ActorUserId = table.Column<Guid>(type: "TEXT", nullable: false),
                    RevokesId = table.Column<Guid>(type: "TEXT", nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ExpiresAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DriftDecisions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_DriftDecisions_DriftObservations_ObservationId",
                        column: x => x.ObservationId,
                        principalTable: "DriftObservations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_DriftDecisions_ObservationId",
                table: "DriftDecisions",
                column: "ObservationId");

            migrationBuilder.CreateIndex(
                name: "IX_DriftDecisions_PolicyId_TargetId_PolicyRevision",
                table: "DriftDecisions",
                columns: new[] { "PolicyId", "TargetId", "PolicyRevision" });

            migrationBuilder.CreateIndex(
                name: "IX_DriftObservations_BaselineSnapshotId",
                table: "DriftObservations",
                column: "BaselineSnapshotId");

            migrationBuilder.CreateIndex(
                name: "IX_DriftObservations_PolicyId",
                table: "DriftObservations",
                column: "PolicyId");

            migrationBuilder.CreateIndex(
                name: "IX_DriftObservations_WorkspaceId_PolicyId_TargetId_CreatedAtUtc",
                table: "DriftObservations",
                columns: new[] { "WorkspaceId", "PolicyId", "TargetId", "CreatedAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_DriftPolicies_BaselineSnapshotId",
                table: "DriftPolicies",
                column: "BaselineSnapshotId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "DriftDecisions");

            migrationBuilder.DropTable(
                name: "DriftObservations");

            migrationBuilder.DropTable(
                name: "DriftPolicies");
        }
    }
}
