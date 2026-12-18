using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SqlDeploy.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddSchemaCompareNameOverrides : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SchemaCompareNameOverrides",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "TEXT", nullable: false),
                    ObjectKey = table.Column<string>(type: "TEXT", nullable: false),
                    ConstraintName = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SchemaCompareNameOverrides", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SchemaCompareNameOverrides_ObjectKey_ConstraintName",
                table: "SchemaCompareNameOverrides",
                columns: new[] { "ObjectKey", "ConstraintName" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SchemaCompareNameOverrides");
        }
    }
}
