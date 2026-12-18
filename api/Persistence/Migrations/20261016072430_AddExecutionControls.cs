using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SqlDeploy.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddExecutionControls : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "CancellationRequestedAtUtc",
                table: "Deployments",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CancellationRequestedBy",
                table: "Deployments",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "PauseRequestedAtUtc",
                table: "Deployments",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PauseRequestedBy",
                table: "Deployments",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_DeploymentLogs_DeploymentId_Timestamp",
                table: "DeploymentLogs",
                columns: new[] { "DeploymentId", "Timestamp" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_DeploymentLogs_DeploymentId_Timestamp",
                table: "DeploymentLogs");

            migrationBuilder.DropColumn(
                name: "CancellationRequestedAtUtc",
                table: "Deployments");

            migrationBuilder.DropColumn(
                name: "CancellationRequestedBy",
                table: "Deployments");

            migrationBuilder.DropColumn(
                name: "PauseRequestedAtUtc",
                table: "Deployments");

            migrationBuilder.DropColumn(
                name: "PauseRequestedBy",
                table: "Deployments");
        }
    }
}
