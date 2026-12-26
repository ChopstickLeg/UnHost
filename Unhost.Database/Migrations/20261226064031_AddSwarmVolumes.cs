using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Unhost.Database.Migrations;

/// <inheritdoc />
public partial class _20261226064031_AddSwarmVolumes : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "SwarmVolumes",
            columns: table => new
            {
                SwarmId = table.Column<string>(type: "TEXT", nullable: false),
                Name = table.Column<string>(type: "TEXT", nullable: false),
                StorageNodeId = table.Column<string>(type: "TEXT", nullable: false),
                StorageNodeHostname = table.Column<string>(type: "TEXT", nullable: true),
                LastApplicationName = table.Column<string>(type: "TEXT", nullable: true),
                CreatedAt = table.Column<long>(type: "INTEGER", nullable: false),
                UpdatedAt = table.Column<long>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_SwarmVolumes", x => new { x.SwarmId, x.Name });
                table.ForeignKey(
                    name: "FK_SwarmVolumes_LocalSwarms_SwarmId",
                    column: x => x.SwarmId,
                    principalTable: "LocalSwarms",
                    principalColumn: "Id");
            });

        migrationBuilder.CreateIndex(
            name: "IX_SwarmVolumes_SwarmId_StorageNodeId",
            table: "SwarmVolumes",
            columns: new[] { "SwarmId", "StorageNodeId" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "SwarmVolumes");
    }
}
