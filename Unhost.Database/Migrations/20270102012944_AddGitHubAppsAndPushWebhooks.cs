using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Unhost.Database.Migrations;

/// <inheritdoc />
public partial class _20270102012944_AddGitHubAppsAndPushWebhooks : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "DisplayGitRef",
            table: "GitBuilds",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "Trigger",
            table: "GitBuilds",
            type: "TEXT",
            nullable: false,
            defaultValue: "git_deploy");

        migrationBuilder.AddColumn<string>(
            name: "TriggerSummary",
            table: "GitBuilds",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "WebhookDeliveryId",
            table: "GitBuilds",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "AutoDeployBranch",
            table: "ApplicationGitSources",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "AutoDeployEnabled",
            table: "ApplicationGitSources",
            type: "INTEGER",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<string>(
            name: "GitHubAppId",
            table: "ApplicationGitSources",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<long>(
            name: "GitHubInstallationId",
            table: "ApplicationGitSources",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "GitHubRepositoryFullName",
            table: "ApplicationGitSources",
            type: "TEXT",
            nullable: true);

        migrationBuilder.AddColumn<long>(
            name: "GitHubRepositoryId",
            table: "ApplicationGitSources",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.AddColumn<long>(
            name: "LastAcceptedWebhookSequence",
            table: "ApplicationGitSources",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "PendingWebhookPushJson",
            table: "ApplicationGitSources",
            type: "TEXT",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "GitHubApps",
            columns: table => new
            {
                Id = table.Column<string>(type: "TEXT", nullable: false),
                GitHubAppId = table.Column<long>(type: "INTEGER", nullable: false),
                Name = table.Column<string>(type: "TEXT", nullable: false),
                Slug = table.Column<string>(type: "TEXT", nullable: false),
                OwnerLogin = table.Column<string>(type: "TEXT", nullable: false),
                OwnerType = table.Column<string>(type: "TEXT", nullable: false),
                HtmlUrl = table.Column<string>(type: "TEXT", nullable: false),
                PublicBaseUrl = table.Column<string>(type: "TEXT", nullable: false),
                ClientId = table.Column<string>(type: "TEXT", nullable: false),
                EncryptedClientSecret = table.Column<string>(type: "TEXT", nullable: false),
                EncryptedPrivateKeyPem = table.Column<string>(type: "TEXT", nullable: false),
                EncryptedWebhookSecret = table.Column<string>(type: "TEXT", nullable: false),
                CreatedAt = table.Column<long>(type: "INTEGER", nullable: false),
                UpdatedAt = table.Column<long>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_GitHubApps", x => x.Id);
            });

        migrationBuilder.CreateTable(
            name: "GitHubManifestSessions",
            columns: table => new
            {
                State = table.Column<string>(type: "TEXT", nullable: false),
                OperatorUserId = table.Column<string>(type: "TEXT", nullable: false),
                AppName = table.Column<string>(type: "TEXT", nullable: false),
                Organization = table.Column<string>(type: "TEXT", nullable: true),
                PublicBaseUrl = table.Column<string>(type: "TEXT", nullable: false),
                WebhookRouteId = table.Column<string>(type: "TEXT", nullable: false),
                CreatedAt = table.Column<long>(type: "INTEGER", nullable: false),
                ExpiresAt = table.Column<long>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_GitHubManifestSessions", x => x.State);
            });

        migrationBuilder.CreateTable(
            name: "GitHubAppInstallations",
            columns: table => new
            {
                InstallationId = table.Column<long>(type: "INTEGER", nullable: false),
                GitHubAppConnectionId = table.Column<string>(type: "TEXT", nullable: false),
                AccountLogin = table.Column<string>(type: "TEXT", nullable: false),
                AccountType = table.Column<string>(type: "TEXT", nullable: false),
                RepositorySelection = table.Column<string>(type: "TEXT", nullable: false),
                HtmlUrl = table.Column<string>(type: "TEXT", nullable: true),
                SuspendedAt = table.Column<long>(type: "INTEGER", nullable: true),
                SyncedAt = table.Column<long>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_GitHubAppInstallations", x => x.InstallationId);
                table.ForeignKey(
                    name: "FK_GitHubAppInstallations_GitHubApps_GitHubAppConnectionId",
                    column: x => x.GitHubAppConnectionId,
                    principalTable: "GitHubApps",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "GitHubWebhookDeliveries",
            columns: table => new
            {
                Id = table.Column<string>(type: "TEXT", nullable: false),
                GitHubAppConnectionId = table.Column<string>(type: "TEXT", nullable: false),
                DeliveryId = table.Column<string>(type: "TEXT", nullable: false),
                EventName = table.Column<string>(type: "TEXT", nullable: false),
                ReceiptSequence = table.Column<long>(type: "INTEGER", nullable: false),
                RepositoryId = table.Column<long>(type: "INTEGER", nullable: true),
                RepositoryFullName = table.Column<string>(type: "TEXT", nullable: true),
                Ref = table.Column<string>(type: "TEXT", nullable: true),
                BranchName = table.Column<string>(type: "TEXT", nullable: true),
                CommitSha = table.Column<string>(type: "TEXT", nullable: true),
                Pusher = table.Column<string>(type: "TEXT", nullable: true),
                Outcome = table.Column<string>(type: "TEXT", nullable: false),
                Detail = table.Column<string>(type: "TEXT", nullable: true),
                TriggeredBuildIdsJson = table.Column<string>(type: "TEXT", nullable: true),
                ReceivedAt = table.Column<long>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_GitHubWebhookDeliveries", x => x.Id);
                table.ForeignKey(
                    name: "FK_GitHubWebhookDeliveries_GitHubApps_GitHubAppConnectionId",
                    column: x => x.GitHubAppConnectionId,
                    principalTable: "GitHubApps",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "GitHubWebhookDeliveryDispatches",
            columns: table => new
            {
                GitHubAppConnectionId = table.Column<string>(type: "TEXT", nullable: false),
                DeliveryId = table.Column<string>(type: "TEXT", nullable: false),
                SwarmId = table.Column<string>(type: "TEXT", nullable: false),
                ApplicationName = table.Column<string>(type: "TEXT", nullable: false),
                BuildId = table.Column<string>(type: "TEXT", nullable: true),
                DispatchedAt = table.Column<long>(type: "INTEGER", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_GitHubWebhookDeliveryDispatches", x => new { x.GitHubAppConnectionId, x.DeliveryId, x.SwarmId, x.ApplicationName });
                table.ForeignKey(
                    name: "FK_GitHubWebhookDeliveryDispatches_GitHubApps_GitHubAppConnectionId",
                    column: x => x.GitHubAppConnectionId,
                    principalTable: "GitHubApps",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_ApplicationGitSources_GitHubAppId",
            table: "ApplicationGitSources",
            column: "GitHubAppId");

        migrationBuilder.CreateIndex(
            name: "IX_ApplicationGitSources_GitHubAppId_GitHubRepositoryId_AutoDeployEnabled",
            table: "ApplicationGitSources",
            columns: new[] { "GitHubAppId", "GitHubRepositoryId", "AutoDeployEnabled" });

        migrationBuilder.CreateIndex(
            name: "IX_GitHubAppInstallations_GitHubAppConnectionId",
            table: "GitHubAppInstallations",
            column: "GitHubAppConnectionId");

        migrationBuilder.CreateIndex(
            name: "IX_GitHubApps_GitHubAppId",
            table: "GitHubApps",
            column: "GitHubAppId",
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_GitHubManifestSessions_ExpiresAt",
            table: "GitHubManifestSessions",
            column: "ExpiresAt");

        migrationBuilder.CreateIndex(
            name: "IX_GitHubWebhookDeliveries_GitHubAppConnectionId_DeliveryId",
            table: "GitHubWebhookDeliveries",
            columns: new[] { "GitHubAppConnectionId", "DeliveryId" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_GitHubWebhookDeliveries_GitHubAppConnectionId_ReceivedAt",
            table: "GitHubWebhookDeliveries",
            columns: new[] { "GitHubAppConnectionId", "ReceivedAt" });

        migrationBuilder.AddForeignKey(
            name: "FK_ApplicationGitSources_GitHubApps_GitHubAppId",
            table: "ApplicationGitSources",
            column: "GitHubAppId",
            principalTable: "GitHubApps",
            principalColumn: "Id",
            onDelete: ReferentialAction.Restrict);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
            name: "FK_ApplicationGitSources_GitHubApps_GitHubAppId",
            table: "ApplicationGitSources");

        migrationBuilder.DropTable(
            name: "GitHubAppInstallations");

        migrationBuilder.DropTable(
            name: "GitHubManifestSessions");

        migrationBuilder.DropTable(
            name: "GitHubWebhookDeliveries");

        migrationBuilder.DropTable(
            name: "GitHubWebhookDeliveryDispatches");

        migrationBuilder.DropTable(
            name: "GitHubApps");

        migrationBuilder.DropIndex(
            name: "IX_ApplicationGitSources_GitHubAppId",
            table: "ApplicationGitSources");

        migrationBuilder.DropIndex(
            name: "IX_ApplicationGitSources_GitHubAppId_GitHubRepositoryId_AutoDeployEnabled",
            table: "ApplicationGitSources");

        migrationBuilder.DropColumn(
            name: "DisplayGitRef",
            table: "GitBuilds");

        migrationBuilder.DropColumn(
            name: "Trigger",
            table: "GitBuilds");

        migrationBuilder.DropColumn(
            name: "TriggerSummary",
            table: "GitBuilds");

        migrationBuilder.DropColumn(
            name: "WebhookDeliveryId",
            table: "GitBuilds");

        migrationBuilder.DropColumn(
            name: "AutoDeployBranch",
            table: "ApplicationGitSources");

        migrationBuilder.DropColumn(
            name: "AutoDeployEnabled",
            table: "ApplicationGitSources");

        migrationBuilder.DropColumn(
            name: "GitHubAppId",
            table: "ApplicationGitSources");

        migrationBuilder.DropColumn(
            name: "GitHubInstallationId",
            table: "ApplicationGitSources");

        migrationBuilder.DropColumn(
            name: "GitHubRepositoryFullName",
            table: "ApplicationGitSources");

        migrationBuilder.DropColumn(
            name: "GitHubRepositoryId",
            table: "ApplicationGitSources");

        migrationBuilder.DropColumn(
            name: "LastAcceptedWebhookSequence",
            table: "ApplicationGitSources");

        migrationBuilder.DropColumn(
            name: "PendingWebhookPushJson",
            table: "ApplicationGitSources");
    }
}
