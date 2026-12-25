using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Unhost.Database.Migrations;

/// <inheritdoc />
public partial class _20261225194900_AddApplicationDeployments : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "ApplicationDeployments",
            columns: table => new
            {
                Id = table.Column<string>(type: "TEXT", nullable: false),
                SwarmId = table.Column<string>(type: "TEXT", nullable: false),
                ApplicationName = table.Column<string>(type: "TEXT", nullable: false),
                IntentId = table.Column<string>(type: "TEXT", nullable: false),
                ServiceId = table.Column<string>(type: "TEXT", nullable: true),
                ClusterId = table.Column<string>(type: "TEXT", nullable: true),
                ConfigVersion = table.Column<int>(type: "INTEGER", nullable: false),
                Trigger = table.Column<string>(type: "TEXT", nullable: false),
                Image = table.Column<string>(type: "TEXT", nullable: true),
                ImageDigest = table.Column<string>(type: "TEXT", nullable: true),
                GitCommit = table.Column<string>(type: "TEXT", nullable: true),
                GitRef = table.Column<string>(type: "TEXT", nullable: true),
                GitBuildId = table.Column<string>(type: "TEXT", nullable: true),
                RegistryCredentialId = table.Column<string>(type: "TEXT", nullable: true),
                SourceDeploymentId = table.Column<string>(type: "TEXT", nullable: true),
                SourceConfigVersion = table.Column<int>(type: "INTEGER", nullable: true),
                SpecSnapshotJson = table.Column<string>(type: "TEXT", nullable: false),
                DesiredReplicas = table.Column<long>(type: "INTEGER", nullable: false),
                PreviousServiceVersion = table.Column<long>(type: "INTEGER", nullable: true),
                BaselineUpdateStartedAt = table.Column<long>(type: "INTEGER", nullable: true),
                Status = table.Column<string>(type: "TEXT", nullable: false),
                FailureReason = table.Column<string>(type: "TEXT", nullable: true),
                RecoveryStatus = table.Column<string>(type: "TEXT", nullable: false),
                RecoveryTargetDeploymentId = table.Column<string>(type: "TEXT", nullable: true),
                RecoveryTargetConfigVersion = table.Column<int>(type: "INTEGER", nullable: true),
                RecoveryMessage = table.Column<string>(type: "TEXT", nullable: true),
                RecoveryServiceVersion = table.Column<long>(type: "INTEGER", nullable: true),
                RecoveryBaselineUpdateStartedAt = table.Column<long>(type: "INTEGER", nullable: true),
                RecoveryStartedAt = table.Column<long>(type: "INTEGER", nullable: true),
                Notes = table.Column<string>(type: "TEXT", nullable: true),
                CreatedAt = table.Column<long>(type: "INTEGER", nullable: false),
                FinishedAt = table.Column<long>(type: "INTEGER", nullable: true),
                RecoveredAt = table.Column<long>(type: "INTEGER", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ApplicationDeployments", x => x.Id);
                table.ForeignKey(
                    name: "FK_ApplicationDeployments_LocalSwarms_SwarmId",
                    column: x => x.SwarmId,
                    principalTable: "LocalSwarms",
                    principalColumn: "Id");
            });

        migrationBuilder.CreateIndex(
            name: "IX_ApplicationDeployments_Status_RecoveryStatus",
            table: "ApplicationDeployments",
            columns: new[] { "Status", "RecoveryStatus" });

        migrationBuilder.CreateIndex(
            name: "IX_ApplicationDeployments_SwarmId_ApplicationName_ConfigVersion",
            table: "ApplicationDeployments",
            columns: new[] { "SwarmId", "ApplicationName", "ConfigVersion" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_ApplicationDeployments_SwarmId_ApplicationName_Status_ConfigVersion",
            table: "ApplicationDeployments",
            columns: new[] { "SwarmId", "ApplicationName", "Status", "ConfigVersion" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "ApplicationDeployments");
    }
}
