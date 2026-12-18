using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using SqlDeploy.Api.Persistence;

#nullable disable

namespace SqlDeploy.Api.Persistence.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20260928091000_DescriptiveSchemaCommits")]
public partial class DescriptiveSchemaCommits : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(name: "Alias", table: "SchemaPollingTasks", type: "TEXT", nullable: true);
        migrationBuilder.AddColumn<string>(name: "CommitMessage", table: "SchemaPollingRuns", type: "TEXT", nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "Alias", table: "SchemaPollingTasks");
        migrationBuilder.DropColumn(name: "CommitMessage", table: "SchemaPollingRuns");
    }
}
