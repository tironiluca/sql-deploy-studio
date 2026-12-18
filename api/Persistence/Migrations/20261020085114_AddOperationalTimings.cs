using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SqlDeploy.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddOperationalTimings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<double>(
                name: "DurationMilliseconds",
                table: "ValidationEvidence",
                type: "REAL",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ApprovalRequestedAtUtc",
                table: "Deployments",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "QueuedAtUtc",
                table: "Deployments",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CorrelationId",
                table: "DeploymentAttempts",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<double>(
                name: "QueueWaitMilliseconds",
                table: "DeploymentAttempts",
                type: "REAL",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "DurationMilliseconds",
                table: "ValidationEvidence");

            migrationBuilder.DropColumn(
                name: "ApprovalRequestedAtUtc",
                table: "Deployments");

            migrationBuilder.DropColumn(
                name: "QueuedAtUtc",
                table: "Deployments");

            migrationBuilder.DropColumn(
                name: "CorrelationId",
                table: "DeploymentAttempts");

            migrationBuilder.DropColumn(
                name: "QueueWaitMilliseconds",
                table: "DeploymentAttempts");
        }
    }
}
