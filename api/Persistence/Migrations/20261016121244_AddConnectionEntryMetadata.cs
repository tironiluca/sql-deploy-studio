using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SqlDeploy.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddConnectionEntryMetadata : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Database",
                table: "Targets",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "HeaderColor",
                table: "Targets",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Server",
                table: "Targets",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ConnectionContextJson",
                table: "DeploymentTargetStatuses",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Database",
                table: "ConnectionProfiles",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ExpiresAtUtc",
                table: "ConnectionProfiles",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "HeaderColor",
                table: "ConnectionProfiles",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "LastSuccessfulTestAtUtc",
                table: "ConnectionProfiles",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "RotatedAtUtc",
                table: "ConnectionProfiles",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Server",
                table: "ConnectionProfiles",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Database",
                table: "Targets");

            migrationBuilder.DropColumn(
                name: "HeaderColor",
                table: "Targets");

            migrationBuilder.DropColumn(
                name: "Server",
                table: "Targets");

            migrationBuilder.DropColumn(
                name: "ConnectionContextJson",
                table: "DeploymentTargetStatuses");

            migrationBuilder.DropColumn(
                name: "Database",
                table: "ConnectionProfiles");

            migrationBuilder.DropColumn(
                name: "ExpiresAtUtc",
                table: "ConnectionProfiles");

            migrationBuilder.DropColumn(
                name: "HeaderColor",
                table: "ConnectionProfiles");

            migrationBuilder.DropColumn(
                name: "LastSuccessfulTestAtUtc",
                table: "ConnectionProfiles");

            migrationBuilder.DropColumn(
                name: "RotatedAtUtc",
                table: "ConnectionProfiles");

            migrationBuilder.DropColumn(
                name: "Server",
                table: "ConnectionProfiles");
        }
    }
}
