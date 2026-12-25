using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Unhost.Database.Migrations;

/// <inheritdoc />
public partial class _20261224235500_AddGitBuilds : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "ApplicationGitSources",
            columns: table => new
            {
                SwarmId = table.Column<string>(type: "TEXT", nullable: false),
                ApplicationName = table.Column<string>(type: "TEXT", nullable: false),
                RepositoryUrl = table.Column<string>(type: "TEXT", nullable: false),
                DefaultRef = table.Column<string>(type: "TEXT", nullable: false),
                DockerfilePath = table.Column<string>(type: "TEXT", nullable: false),
                BuildContext = table.Column<string>(type: "TEXT", nullable: false),
                TargetRepository = table.Column<string>(type: "TEXT", nullable: false),
                RegistryCredentialId = table.Column<string>(type: "TEXT", nullable: true),
                GitUsername = table.Column<string>(type: "TEXT", nullable: true),
                EncryptedGitSecret = table.Column<string>(type: "TEXT", nullable: true),
                CreatedAt = table.Column<long>(type: "INTEGER", nullable: false),
                UpdatedAt = table.Column<long>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ApplicationGitSources", x => new { x.SwarmId, x.ApplicationName });
                table.ForeignKey(
                    name: "FK_ApplicationGitSources_LocalSwarms_SwarmId",
                    column: x => x.SwarmId,
                    principalTable: "LocalSwarms",
                    principalColumn: "Id");
                table.ForeignKey(
                    name: "FK_ApplicationGitSources_RegistryCredentials_RegistryCredentialId",
                    column: x => x.RegistryCredentialId,
                    principalTable: "RegistryCredentials",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "FK_ApplicationGitSources_SwarmApplications_SwarmId_ApplicationName",
                    columns: x => new { x.SwarmId, x.ApplicationName },
                    principalTable: "SwarmApplications",
                    principalColumns: new[] { "SwarmId", "Name" },
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "GitBuilds",
            columns: table => new
            {
                Id = table.Column<string>(type: "TEXT", nullable: false),
                SwarmId = table.Column<string>(type: "TEXT", nullable: false),
                ApplicationName = table.Column<string>(type: "TEXT", nullable: false),
                ClusterId = table.Column<string>(type: "TEXT", nullable: true),
                RepositoryUrl = table.Column<string>(type: "TEXT", nullable: false),
                RequestedRef = table.Column<string>(type: "TEXT", nullable: false),
                ResolvedCommit = table.Column<string>(type: "TEXT", nullable: true),
                DockerfilePath = table.Column<string>(type: "TEXT", nullable: false),
                BuildContext = table.Column<string>(type: "TEXT", nullable: false),
                TargetRepository = table.Column<string>(type: "TEXT", nullable: false),
                RegistryCredentialId = table.Column<string>(type: "TEXT", nullable: true),
                RegistryCredentialName = table.Column<string>(type: "TEXT", nullable: true),
                Status = table.Column<string>(type: "TEXT", nullable: false),
                CurrentStage = table.Column<string>(type: "TEXT", nullable: false),
                FailedStage = table.Column<string>(type: "TEXT", nullable: true),
                ImageDigest = table.Column<string>(type: "TEXT", nullable: true),
                ImageReference = table.Column<string>(type: "TEXT", nullable: true),
                ServiceId = table.Column<string>(type: "TEXT", nullable: true),
                ErrorMessage = table.Column<string>(type: "TEXT", nullable: true),
                LogText = table.Column<string>(type: "TEXT", nullable: false),
                LogTruncated = table.Column<bool>(type: "INTEGER", nullable: false),
                CreatedAt = table.Column<long>(type: "INTEGER", nullable: false),
                StartedAt = table.Column<long>(type: "INTEGER", nullable: true),
                FinishedAt = table.Column<long>(type: "INTEGER", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_GitBuilds", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_ApplicationGitSources_RegistryCredentialId",
            table: "ApplicationGitSources",
            column: "RegistryCredentialId");

        migrationBuilder.CreateIndex(
            name: "IX_GitBuilds_Status",
            table: "GitBuilds",
            column: "Status");

        migrationBuilder.CreateIndex(
            name: "IX_GitBuilds_SwarmId_ApplicationName_CreatedAt",
            table: "GitBuilds",
            columns: new[] { "SwarmId", "ApplicationName", "CreatedAt" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "ApplicationGitSources");

        migrationBuilder.DropTable(
            name: "GitBuilds");
    }
}
