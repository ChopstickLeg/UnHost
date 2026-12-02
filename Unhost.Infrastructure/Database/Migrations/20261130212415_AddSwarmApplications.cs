using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Unhost.Infrastructure.Database.Migrations;

/// <inheritdoc />
public partial class _20261130212415_AddSwarmApplications : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "SwarmApplications",
            columns: table => new
            {
                SwarmId = table.Column<string>(type: "TEXT", nullable: false),
                Name = table.Column<string>(type: "TEXT", nullable: false),
                IntentId = table.Column<string>(type: "TEXT", nullable: false),
                RequestHash = table.Column<string>(type: "TEXT", nullable: false),
                PinnedSpec = table.Column<string>(type: "TEXT", nullable: false),
                ServiceId = table.Column<string>(type: "TEXT", nullable: true),
                Removing = table.Column<bool>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_SwarmApplications", x => new { x.SwarmId, x.Name });
                table.ForeignKey(
                    name: "FK_SwarmApplications_LocalSwarms_SwarmId",
                    column: x => x.SwarmId,
                    principalTable: "LocalSwarms",
                    principalColumn: "Id");
            });

        migrationBuilder.CreateTable(
            name: "SwarmRestarts",
            columns: table => new
            {
                SwarmId = table.Column<string>(type: "TEXT", nullable: false),
                ServiceId = table.Column<string>(type: "TEXT", nullable: false),
                RequestKey = table.Column<string>(type: "TEXT", nullable: false),
                ForceUpdate = table.Column<string>(type: "TEXT", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_SwarmRestarts", x => new { x.SwarmId, x.ServiceId, x.RequestKey });
            });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "SwarmApplications");

        migrationBuilder.DropTable(
            name: "SwarmRestarts");
    }
}
