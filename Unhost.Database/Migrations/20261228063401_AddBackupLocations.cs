using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Unhost.Database.Migrations;

/// <inheritdoc />
public partial class _20261228063401_AddBackupLocations : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "BackupLocations",
            columns: table => new
            {
                Id = table.Column<string>(type: "TEXT", nullable: false),
                Name = table.Column<string>(type: "TEXT", nullable: false),
                Bucket = table.Column<string>(type: "TEXT", nullable: false),
                Region = table.Column<string>(type: "TEXT", nullable: false),
                EndpointUrl = table.Column<string>(type: "TEXT", nullable: true),
                Prefix = table.Column<string>(type: "TEXT", nullable: true),
                AccessKeyId = table.Column<string>(type: "TEXT", nullable: false),
                EncryptedSecretAccessKey = table.Column<string>(type: "TEXT", nullable: false),
                ForcePathStyle = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false),
                CreatedAt = table.Column<long>(type: "INTEGER", nullable: false),
                UpdatedAt = table.Column<long>(type: "INTEGER", nullable: false),
                LastBackupAt = table.Column<long>(type: "INTEGER", nullable: true),
                LastBackupKey = table.Column<string>(type: "TEXT", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_BackupLocations", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_BackupLocations_Name",
            table: "BackupLocations",
            column: "Name",
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "BackupLocations");
    }
}
