using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SqlDeploy.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddProjectGroupAndEnvironmentAccess : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(name: "SourceEnvironment", table: "SchemaPollingRuns", type: "TEXT", nullable: true);
            migrationBuilder.AddColumn<string>(
                name: "SourceEnvironment",
                table: "SchemaSnapshots",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ProjectGroupGrants",
                columns: table => new
                {
                    ProjectId = table.Column<Guid>(type: "TEXT", nullable: false),
                    GroupSid = table.Column<string>(type: "TEXT", nullable: false),
                    GroupName = table.Column<string>(type: "TEXT", nullable: false),
                    Permissions = table.Column<int>(type: "INTEGER", nullable: false),
                    Revision = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ProjectGroupGrants", x => new { x.ProjectId, x.GroupSid });
                    table.ForeignKey(
                        name: "FK_ProjectGroupGrants_Projects_ProjectId",
                        column: x => x.ProjectId,
                        principalTable: "Projects",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(name: "SourceEnvironment", table: "SchemaPollingRuns");
            migrationBuilder.DropTable(
                name: "ProjectGroupGrants");

            migrationBuilder.DropColumn(
                name: "SourceEnvironment",
                table: "SchemaSnapshots");
        }
    }
}
