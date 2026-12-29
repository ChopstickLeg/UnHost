using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Unhost.Database.Migrations;

/// <inheritdoc />
public partial class _20261229022113_AddAgentPkiTracking : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "CertificateIssuerFingerprint",
            table: "RemoteAgents",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "PendingCertificateIssuerFingerprint",
            table: "RemoteAgents",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "TrustedCaFingerprints",
            table: "RemoteAgents",
            type: "TEXT",
            nullable: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "CertificateIssuerFingerprint",
            table: "RemoteAgents");

        migrationBuilder.DropColumn(
            name: "PendingCertificateIssuerFingerprint",
            table: "RemoteAgents");

        migrationBuilder.DropColumn(
            name: "TrustedCaFingerprints",
            table: "RemoteAgents");
    }
}
