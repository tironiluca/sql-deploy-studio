using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace SqlDeploy.Api.Persistence.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261219010000_AddSnapshotEngine")]
public sealed class AddSnapshotEngine : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.AddColumn<string>("Engine", "SchemaSnapshots", type: "TEXT", nullable: false, defaultValue: "sqlserver");

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropColumn("Engine", "SchemaSnapshots");
}
