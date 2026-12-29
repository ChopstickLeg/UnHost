using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Unhost.Database.Migrations;

/// <inheritdoc />
public partial class _20261229063536_AddSwarmApplicationLookupIndexes : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateIndex(
            name: "IX_SwarmApplications_SwarmId_IntentId",
            table: "SwarmApplications",
            columns: new[] { "SwarmId", "IntentId" });

        migrationBuilder.CreateIndex(
            name: "IX_SwarmApplications_SwarmId_ServiceId",
            table: "SwarmApplications",
            columns: new[] { "SwarmId", "ServiceId" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_SwarmApplications_SwarmId_IntentId",
            table: "SwarmApplications");

        migrationBuilder.DropIndex(
            name: "IX_SwarmApplications_SwarmId_ServiceId",
            table: "SwarmApplications");
    }
}
