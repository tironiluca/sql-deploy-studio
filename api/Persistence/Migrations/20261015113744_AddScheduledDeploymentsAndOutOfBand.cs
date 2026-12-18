using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SqlDeploy.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddScheduledDeploymentsAndOutOfBand : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "OutOfBand",
                table: "SchemaPollingRuns",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "CancelReason",
                table: "Deployments",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "CancelledAt",
                table: "Deployments",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CancelledBy",
                table: "Deployments",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ScheduledForUtc",
                table: "Deployments",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Deployments_Status_ScheduledForUtc",
                table: "Deployments",
                columns: new[] { "Status", "ScheduledForUtc" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Deployments_Status_ScheduledForUtc",
                table: "Deployments");

            migrationBuilder.DropColumn(
                name: "OutOfBand",
                table: "SchemaPollingRuns");

            migrationBuilder.DropColumn(
                name: "CancelReason",
                table: "Deployments");

            migrationBuilder.DropColumn(
                name: "CancelledAt",
                table: "Deployments");

            migrationBuilder.DropColumn(
                name: "CancelledBy",
                table: "Deployments");

            migrationBuilder.DropColumn(
                name: "ScheduledForUtc",
                table: "Deployments");
        }
    }
}
