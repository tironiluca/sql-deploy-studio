using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SqlDeploy.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddReusableQueryAssets : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Kind",
                table: "SavedQueries",
                type: "TEXT",
                nullable: false,
                defaultValue: "Query");

            migrationBuilder.AddColumn<string>(
                name: "ParametersJson",
                table: "SavedQueries",
                type: "TEXT",
                nullable: false,
                defaultValue: "[]");

            migrationBuilder.AddColumn<string>(
                name: "ParametersJson",
                table: "QueryHistory",
                type: "TEXT",
                nullable: false,
                defaultValue: "[]");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Kind",
                table: "SavedQueries");

            migrationBuilder.DropColumn(
                name: "ParametersJson",
                table: "SavedQueries");

            migrationBuilder.DropColumn(
                name: "ParametersJson",
                table: "QueryHistory");
        }
    }
}
