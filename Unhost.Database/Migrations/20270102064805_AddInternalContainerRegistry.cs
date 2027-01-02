using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Unhost.Database.Migrations;

/// <inheritdoc />
public partial class _20270102064805_AddInternalContainerRegistry : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "UseInternalRegistry",
            table: "ApplicationGitSources",
            type: "INTEGER",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<string>(
            name: "PreservedPreviousSpec",
            table: "SwarmApplications",
            type: "TEXT",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "InternalRegistrySettings",
            columns: table => new
            {
                Id = table.Column<int>(type: "INTEGER", nullable: false),
                Enabled = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                LocalPort = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 5050),
                PublicHostname = table.Column<string>(type: "TEXT", nullable: true),
                ManageCaddyRoute = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                Username = table.Column<string>(type: "TEXT", nullable: false),
                EncryptedPassword = table.Column<string>(type: "TEXT", nullable: false),
                PasswordBcryptHash = table.Column<string>(type: "TEXT", nullable: false),
                PreviousUsername = table.Column<string>(type: "TEXT", nullable: true),
                PreviousPasswordBcryptHash = table.Column<string>(type: "TEXT", nullable: true),
                RetentionKeepCount = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 5),
                AutoGcEnabled = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                GcIntervalHours = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 24),
                LastGcAt = table.Column<long>(type: "INTEGER", nullable: true),
                LastGcStatus = table.Column<string>(type: "TEXT", nullable: true),
                LastGcSummary = table.Column<string>(type: "TEXT", nullable: true),
                LastGcManifestsDeleted = table.Column<int>(type: "INTEGER", nullable: true),
                LastGcReclaimedBytes = table.Column<long>(type: "INTEGER", nullable: true),
                CreatedAt = table.Column<long>(type: "INTEGER", nullable: false),
                UpdatedAt = table.Column<long>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_InternalRegistrySettings", x => x.Id);
                table.CheckConstraint("CK_InternalRegistrySettings_SingleRow", "Id = 1");
            });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "InternalRegistrySettings");

        migrationBuilder.DropColumn(
            name: "PreservedPreviousSpec",
            table: "SwarmApplications");

        migrationBuilder.DropColumn(
            name: "UseInternalRegistry",
            table: "ApplicationGitSources");
    }
}
