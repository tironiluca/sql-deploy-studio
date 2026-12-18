using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace SqlDeploy.Api.Persistence.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261218120000_AddTargetEngine")]
public sealed class AddTargetEngine : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.AddColumn<string>("Engine", "Targets", type: "TEXT", nullable: false, defaultValue: "sqlserver");

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropColumn("Engine", "Targets");
}
