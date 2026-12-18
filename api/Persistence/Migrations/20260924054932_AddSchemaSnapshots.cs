using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SqlDeploy.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddSchemaSnapshots : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SchemaSnapshots",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    SourceTargetId = table.Column<Guid>(type: "TEXT", nullable: true),
                    SourceTargetName = table.Column<string>(type: "TEXT", nullable: false),
                    Environment = table.Column<string>(type: "TEXT", nullable: false),
                    Description = table.Column<string>(type: "TEXT", nullable: true),
                    ObjectTypes = table.Column<string>(type: "TEXT", nullable: false),
                    Content = table.Column<string>(type: "TEXT", nullable: false),
                    ObjectCount = table.Column<int>(type: "INTEGER", nullable: false),
                    CapturedBy = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SchemaSnapshots", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SchemaSnapshots_SourceTargetId",
                table: "SchemaSnapshots",
                column: "SourceTargetId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SchemaSnapshots");
        }
    }
}
