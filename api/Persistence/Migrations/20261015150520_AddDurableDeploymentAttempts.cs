using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SqlDeploy.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddDurableDeploymentAttempts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "DeploymentAttempts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    DeploymentId = table.Column<Guid>(type: "TEXT", nullable: false),
                    WorkerId = table.Column<string>(type: "TEXT", nullable: false),
                    State = table.Column<string>(type: "TEXT", nullable: false),
                    StartedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    HeartbeatAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    LeaseExpiresAtUtc = table.Column<DateTime>(type: "TEXT", nullable: false),
                    FinishedAtUtc = table.Column<DateTime>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DeploymentAttempts", x => x.Id);
                    table.ForeignKey(
                        name: "FK_DeploymentAttempts_Deployments_DeploymentId",
                        column: x => x.DeploymentId,
                        principalTable: "Deployments",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_DeploymentAttempts_DeploymentId",
                table: "DeploymentAttempts",
                column: "DeploymentId");

            migrationBuilder.CreateIndex(
                name: "IX_DeploymentAttempts_State_LeaseExpiresAtUtc",
                table: "DeploymentAttempts",
                columns: new[] { "State", "LeaseExpiresAtUtc" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "DeploymentAttempts");
        }
    }
}
