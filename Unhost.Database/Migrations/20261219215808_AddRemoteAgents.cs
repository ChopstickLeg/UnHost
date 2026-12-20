using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Unhost.Database.Migrations;

/// <inheritdoc />
public partial class _20261219215808_AddRemoteAgents : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "IsRemote",
            table: "LocalSwarms",
            type: "INTEGER",
            nullable: false,
            defaultValue: false);

        migrationBuilder.CreateTable(
            name: "AgentJoinTokens",
            columns: table => new
            {
                TokenHash = table.Column<string>(type: "TEXT", nullable: false),
                ClusterId = table.Column<string>(type: "TEXT", nullable: false),
                Label = table.Column<string>(type: "TEXT", nullable: true),
                ExpiresAt = table.Column<long>(type: "INTEGER", nullable: false),
                ConsumedAt = table.Column<long>(type: "INTEGER", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_AgentJoinTokens", x => x.TokenHash);
            });

        migrationBuilder.CreateTable(
            name: "RemoteAgents",
            columns: table => new
            {
                ClusterId = table.Column<string>(type: "TEXT", nullable: false),
                SwarmId = table.Column<string>(type: "TEXT", nullable: true),
                Label = table.Column<string>(type: "TEXT", nullable: true),
                Hostname = table.Column<string>(type: "TEXT", nullable: false),
                AgentVersion = table.Column<string>(type: "TEXT", nullable: false),
                ImageDigest = table.Column<string>(type: "TEXT", nullable: false),
                CertificateSerial = table.Column<string>(type: "TEXT", nullable: false),
                CertificateExpiresAt = table.Column<long>(type: "INTEGER", nullable: false),
                PendingCertificateSerial = table.Column<string>(type: "TEXT", nullable: true),
                PendingCertificateExpiresAt = table.Column<long>(type: "INTEGER", nullable: true),
                EnrolledAt = table.Column<long>(type: "INTEGER", nullable: false),
                RevokedAt = table.Column<long>(type: "INTEGER", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_RemoteAgents", x => x.ClusterId);
            });

        migrationBuilder.CreateIndex(
            name: "IX_AgentJoinTokens_ClusterId",
            table: "AgentJoinTokens",
            column: "ClusterId");

        migrationBuilder.CreateIndex(
            name: "IX_RemoteAgents_SwarmId",
            table: "RemoteAgents",
            column: "SwarmId",
            unique: true,
            filter: "\"SwarmId\" IS NOT NULL AND \"RevokedAt\" IS NULL");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "IsRemote",
            table: "LocalSwarms");

        migrationBuilder.DropTable(
            name: "AgentJoinTokens");

        migrationBuilder.DropTable(
            name: "RemoteAgents");
    }
}
