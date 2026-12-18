using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SqlDeploy.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddScopedRepositoryCredentials : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "RepositoryCredentialId",
                table: "SchemaPollingTasks",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "RepositoryCredentials",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    WorkspaceId = table.Column<string>(type: "TEXT", nullable: true),
                    OwnerUserId = table.Column<Guid>(type: "TEXT", nullable: true),
                    RepositoryUrl = table.Column<string>(type: "TEXT", nullable: false),
                    EncryptedSecret = table.Column<string>(type: "TEXT", nullable: false),
                    IsService = table.Column<bool>(type: "INTEGER", nullable: false),
                    AllowBackgroundUse = table.Column<bool>(type: "INTEGER", nullable: false),
                    Disabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    Revision = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RepositoryCredentials", x => x.Id);
                });

            migrationBuilder.AddForeignKey(
                name: "FK_ConnectionProfiles_Targets_TargetId",
                table: "ConnectionProfiles",
                column: "TargetId",
                principalTable: "Targets",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_ConnectionProfiles_Targets_TargetId",
                table: "ConnectionProfiles");

            migrationBuilder.DropTable(
                name: "RepositoryCredentials");

            migrationBuilder.DropColumn(
                name: "RepositoryCredentialId",
                table: "SchemaPollingTasks");
        }
    }
}
