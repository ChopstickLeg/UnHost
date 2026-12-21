using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Unhost.Database.Migrations;

/// <inheritdoc />
public partial class _20261221005314_AddRegistryCredentials : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "PendingExpectsRollout",
            table: "SwarmApplications",
            type: "INTEGER",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<long>(
            name: "PendingExpiresAt",
            table: "SwarmApplications",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "PendingRegistryCredentialId",
            table: "SwarmApplications",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<long>(
            name: "PendingUpdateVersion",
            table: "SwarmApplications",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "PreviousRegistryCredentialId",
            table: "SwarmApplications",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "RegistryCredentialId",
            table: "SwarmApplications",
            type: "TEXT",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "RegistryCredentials",
            columns: table => new
            {
                Id = table.Column<string>(type: "TEXT", nullable: false),
                Name = table.Column<string>(type: "TEXT", nullable: false),
                ServerAddress = table.Column<string>(type: "TEXT", nullable: false),
                Username = table.Column<string>(type: "TEXT", nullable: false),
                EncryptedSecret = table.Column<string>(type: "TEXT", nullable: false),
                CreatedAt = table.Column<long>(type: "INTEGER", nullable: false),
                UpdatedAt = table.Column<long>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_RegistryCredentials", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_SwarmApplications_PendingRegistryCredentialId",
            table: "SwarmApplications",
            column: "PendingRegistryCredentialId");

        migrationBuilder.CreateIndex(
            name: "IX_SwarmApplications_PreviousRegistryCredentialId",
            table: "SwarmApplications",
            column: "PreviousRegistryCredentialId");

        migrationBuilder.CreateIndex(
            name: "IX_SwarmApplications_RegistryCredentialId",
            table: "SwarmApplications",
            column: "RegistryCredentialId");

        migrationBuilder.CreateIndex(
            name: "IX_RegistryCredentials_Name",
            table: "RegistryCredentials",
            column: "Name",
            unique: true);

        migrationBuilder.AddForeignKey(
            name: "FK_SwarmApplications_RegistryCredentials_PendingRegistryCredentialId",
            table: "SwarmApplications",
            column: "PendingRegistryCredentialId",
            principalTable: "RegistryCredentials",
            principalColumn: "Id",
            onDelete: ReferentialAction.Restrict);

        migrationBuilder.AddForeignKey(
            name: "FK_SwarmApplications_RegistryCredentials_PreviousRegistryCredentialId",
            table: "SwarmApplications",
            column: "PreviousRegistryCredentialId",
            principalTable: "RegistryCredentials",
            principalColumn: "Id",
            onDelete: ReferentialAction.Restrict);

        migrationBuilder.AddForeignKey(
            name: "FK_SwarmApplications_RegistryCredentials_RegistryCredentialId",
            table: "SwarmApplications",
            column: "RegistryCredentialId",
            principalTable: "RegistryCredentials",
            principalColumn: "Id",
            onDelete: ReferentialAction.Restrict);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
            name: "FK_SwarmApplications_RegistryCredentials_PendingRegistryCredentialId",
            table: "SwarmApplications");

        migrationBuilder.DropForeignKey(
            name: "FK_SwarmApplications_RegistryCredentials_PreviousRegistryCredentialId",
            table: "SwarmApplications");

        migrationBuilder.DropForeignKey(
            name: "FK_SwarmApplications_RegistryCredentials_RegistryCredentialId",
            table: "SwarmApplications");

        migrationBuilder.DropTable(
            name: "RegistryCredentials");

        migrationBuilder.DropIndex(
            name: "IX_SwarmApplications_PendingRegistryCredentialId",
            table: "SwarmApplications");

        migrationBuilder.DropIndex(
            name: "IX_SwarmApplications_PreviousRegistryCredentialId",
            table: "SwarmApplications");

        migrationBuilder.DropIndex(
            name: "IX_SwarmApplications_RegistryCredentialId",
            table: "SwarmApplications");

        migrationBuilder.DropColumn(
            name: "PendingExpectsRollout",
            table: "SwarmApplications");

        migrationBuilder.DropColumn(
            name: "PendingExpiresAt",
            table: "SwarmApplications");

        migrationBuilder.DropColumn(
            name: "PendingRegistryCredentialId",
            table: "SwarmApplications");

        migrationBuilder.DropColumn(
            name: "PendingUpdateVersion",
            table: "SwarmApplications");

        migrationBuilder.DropColumn(
            name: "PreviousRegistryCredentialId",
            table: "SwarmApplications");

        migrationBuilder.DropColumn(
            name: "RegistryCredentialId",
            table: "SwarmApplications");
    }
}
