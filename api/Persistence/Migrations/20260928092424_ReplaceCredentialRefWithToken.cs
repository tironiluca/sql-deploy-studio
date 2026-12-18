using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SqlDeploy.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ReplaceCredentialRefWithToken : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // A rename would carry old plaintext CredentialRef values into
            // EncryptedToken, where they'd fail to decrypt at publish time.
            migrationBuilder.DropColumn(
                name: "CredentialRef",
                table: "SchemaPollingTasks");

            migrationBuilder.AddColumn<string>(
                name: "EncryptedToken",
                table: "SchemaPollingTasks",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "CreatedBy",
                table: "SchemaPollingTasks",
                type: "TEXT",
                nullable: false,
                defaultValue: "");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CreatedBy",
                table: "SchemaPollingTasks");

            migrationBuilder.DropColumn(
                name: "EncryptedToken",
                table: "SchemaPollingTasks");

            migrationBuilder.AddColumn<string>(
                name: "CredentialRef",
                table: "SchemaPollingTasks",
                type: "TEXT",
                nullable: false,
                defaultValue: "");
        }
    }
}
