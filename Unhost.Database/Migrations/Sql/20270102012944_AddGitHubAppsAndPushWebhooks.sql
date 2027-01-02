ALTER TABLE "GitBuilds" ADD "DisplayGitRef" TEXT NULL;

ALTER TABLE "GitBuilds" ADD "Trigger" TEXT NOT NULL DEFAULT 'git_deploy';

ALTER TABLE "GitBuilds" ADD "TriggerSummary" TEXT NULL;

ALTER TABLE "GitBuilds" ADD "WebhookDeliveryId" TEXT NULL;

ALTER TABLE "ApplicationGitSources" ADD "AutoDeployBranch" TEXT NULL;

ALTER TABLE "ApplicationGitSources" ADD "AutoDeployEnabled" INTEGER NOT NULL DEFAULT 0;

ALTER TABLE "ApplicationGitSources" ADD "GitHubAppId" TEXT NULL;

ALTER TABLE "ApplicationGitSources" ADD "GitHubInstallationId" INTEGER NULL;

ALTER TABLE "ApplicationGitSources" ADD "GitHubRepositoryFullName" TEXT NULL;

ALTER TABLE "ApplicationGitSources" ADD "GitHubRepositoryId" INTEGER NULL;

ALTER TABLE "ApplicationGitSources" ADD "LastAcceptedWebhookSequence" INTEGER NULL;

ALTER TABLE "ApplicationGitSources" ADD "PendingWebhookPushJson" TEXT NULL;

CREATE TABLE "GitHubApps" (
    "Id" TEXT NOT NULL CONSTRAINT "PK_GitHubApps" PRIMARY KEY,
    "GitHubAppId" INTEGER NOT NULL,
    "Name" TEXT NOT NULL,
    "Slug" TEXT NOT NULL,
    "OwnerLogin" TEXT NOT NULL,
    "OwnerType" TEXT NOT NULL,
    "HtmlUrl" TEXT NOT NULL,
    "PublicBaseUrl" TEXT NOT NULL,
    "ClientId" TEXT NOT NULL,
    "EncryptedClientSecret" TEXT NOT NULL,
    "EncryptedPrivateKeyPem" TEXT NOT NULL,
    "EncryptedWebhookSecret" TEXT NOT NULL,
    "CreatedAt" INTEGER NOT NULL,
    "UpdatedAt" INTEGER NOT NULL
);

CREATE TABLE "GitHubManifestSessions" (
    "State" TEXT NOT NULL CONSTRAINT "PK_GitHubManifestSessions" PRIMARY KEY,
    "OperatorUserId" TEXT NOT NULL,
    "AppName" TEXT NOT NULL,
    "Organization" TEXT NULL,
    "PublicBaseUrl" TEXT NOT NULL,
    "WebhookRouteId" TEXT NOT NULL,
    "CreatedAt" INTEGER NOT NULL,
    "ExpiresAt" INTEGER NOT NULL
);

CREATE TABLE "GitHubAppInstallations" (
    "InstallationId" INTEGER NOT NULL CONSTRAINT "PK_GitHubAppInstallations" PRIMARY KEY,
    "GitHubAppConnectionId" TEXT NOT NULL,
    "AccountLogin" TEXT NOT NULL,
    "AccountType" TEXT NOT NULL,
    "RepositorySelection" TEXT NOT NULL,
    "HtmlUrl" TEXT NULL,
    "SuspendedAt" INTEGER NULL,
    "SyncedAt" INTEGER NOT NULL,
    CONSTRAINT "FK_GitHubAppInstallations_GitHubApps_GitHubAppConnectionId" FOREIGN KEY ("GitHubAppConnectionId") REFERENCES "GitHubApps" ("Id") ON DELETE CASCADE
);

CREATE TABLE "GitHubWebhookDeliveries" (
    "Id" TEXT NOT NULL CONSTRAINT "PK_GitHubWebhookDeliveries" PRIMARY KEY,
    "GitHubAppConnectionId" TEXT NOT NULL,
    "DeliveryId" TEXT NOT NULL,
    "EventName" TEXT NOT NULL,
    "ReceiptSequence" INTEGER NOT NULL,
    "RepositoryId" INTEGER NULL,
    "RepositoryFullName" TEXT NULL,
    "Ref" TEXT NULL,
    "BranchName" TEXT NULL,
    "CommitSha" TEXT NULL,
    "Pusher" TEXT NULL,
    "Outcome" TEXT NOT NULL,
    "Detail" TEXT NULL,
    "TriggeredBuildIdsJson" TEXT NULL,
    "ReceivedAt" INTEGER NOT NULL,
    CONSTRAINT "FK_GitHubWebhookDeliveries_GitHubApps_GitHubAppConnectionId" FOREIGN KEY ("GitHubAppConnectionId") REFERENCES "GitHubApps" ("Id") ON DELETE CASCADE
);

CREATE TABLE "GitHubWebhookDeliveryDispatches" (
    "GitHubAppConnectionId" TEXT NOT NULL,
    "DeliveryId" TEXT NOT NULL,
    "SwarmId" TEXT NOT NULL,
    "ApplicationName" TEXT NOT NULL,
    "BuildId" TEXT NULL,
    "DispatchedAt" INTEGER NOT NULL,
    CONSTRAINT "PK_GitHubWebhookDeliveryDispatches" PRIMARY KEY ("GitHubAppConnectionId", "DeliveryId", "SwarmId", "ApplicationName"),
    CONSTRAINT "FK_GitHubWebhookDeliveryDispatches_GitHubApps_GitHubAppConnectionId" FOREIGN KEY ("GitHubAppConnectionId") REFERENCES "GitHubApps" ("Id") ON DELETE CASCADE
);

CREATE INDEX "IX_ApplicationGitSources_GitHubAppId" ON "ApplicationGitSources" ("GitHubAppId");

CREATE INDEX "IX_ApplicationGitSources_GitHubAppId_GitHubRepositoryId_AutoDeployEnabled" ON "ApplicationGitSources" ("GitHubAppId", "GitHubRepositoryId", "AutoDeployEnabled");

CREATE INDEX "IX_GitHubAppInstallations_GitHubAppConnectionId" ON "GitHubAppInstallations" ("GitHubAppConnectionId");

CREATE UNIQUE INDEX "IX_GitHubApps_GitHubAppId" ON "GitHubApps" ("GitHubAppId");

CREATE INDEX "IX_GitHubManifestSessions_ExpiresAt" ON "GitHubManifestSessions" ("ExpiresAt");

CREATE UNIQUE INDEX "IX_GitHubWebhookDeliveries_GitHubAppConnectionId_DeliveryId" ON "GitHubWebhookDeliveries" ("GitHubAppConnectionId", "DeliveryId");

CREATE INDEX "IX_GitHubWebhookDeliveries_GitHubAppConnectionId_ReceivedAt" ON "GitHubWebhookDeliveries" ("GitHubAppConnectionId", "ReceivedAt");

CREATE TABLE "ef_temp_ApplicationGitSources" (
    "SwarmId" TEXT NOT NULL,
    "ApplicationName" TEXT NOT NULL,
    "AutoDeployBranch" TEXT NULL,
    "AutoDeployEnabled" INTEGER NOT NULL DEFAULT 0,
    "BuildContext" TEXT NOT NULL,
    "CreatedAt" INTEGER NOT NULL,
    "DefaultRef" TEXT NOT NULL,
    "DockerfilePath" TEXT NOT NULL,
    "EncryptedGitSecret" TEXT NULL,
    "GitHubAppId" TEXT NULL,
    "GitHubInstallationId" INTEGER NULL,
    "GitHubRepositoryFullName" TEXT NULL,
    "GitHubRepositoryId" INTEGER NULL,
    "GitUsername" TEXT NULL,
    "LastAcceptedWebhookSequence" INTEGER NULL,
    "PendingWebhookPushJson" TEXT NULL,
    "RegistryCredentialId" TEXT NULL,
    "RepositoryUrl" TEXT NOT NULL,
    "TargetRepository" TEXT NOT NULL,
    "UpdatedAt" INTEGER NOT NULL,
    CONSTRAINT "PK_ApplicationGitSources" PRIMARY KEY ("SwarmId", "ApplicationName"),
    CONSTRAINT "FK_ApplicationGitSources_GitHubApps_GitHubAppId" FOREIGN KEY ("GitHubAppId") REFERENCES "GitHubApps" ("Id") ON DELETE RESTRICT,
    CONSTRAINT "FK_ApplicationGitSources_LocalSwarms_SwarmId" FOREIGN KEY ("SwarmId") REFERENCES "LocalSwarms" ("Id"),
    CONSTRAINT "FK_ApplicationGitSources_RegistryCredentials_RegistryCredentialId" FOREIGN KEY ("RegistryCredentialId") REFERENCES "RegistryCredentials" ("Id") ON DELETE RESTRICT,
    CONSTRAINT "FK_ApplicationGitSources_SwarmApplications_SwarmId_ApplicationName" FOREIGN KEY ("SwarmId", "ApplicationName") REFERENCES "SwarmApplications" ("SwarmId", "Name") ON DELETE CASCADE
);

INSERT INTO "ef_temp_ApplicationGitSources" ("SwarmId", "ApplicationName", "AutoDeployBranch", "AutoDeployEnabled", "BuildContext", "CreatedAt", "DefaultRef", "DockerfilePath", "EncryptedGitSecret", "GitHubAppId", "GitHubInstallationId", "GitHubRepositoryFullName", "GitHubRepositoryId", "GitUsername", "LastAcceptedWebhookSequence", "PendingWebhookPushJson", "RegistryCredentialId", "RepositoryUrl", "TargetRepository", "UpdatedAt")
SELECT "SwarmId", "ApplicationName", "AutoDeployBranch", "AutoDeployEnabled", "BuildContext", "CreatedAt", "DefaultRef", "DockerfilePath", "EncryptedGitSecret", "GitHubAppId", "GitHubInstallationId", "GitHubRepositoryFullName", "GitHubRepositoryId", "GitUsername", "LastAcceptedWebhookSequence", "PendingWebhookPushJson", "RegistryCredentialId", "RepositoryUrl", "TargetRepository", "UpdatedAt"
FROM "ApplicationGitSources";

PRAGMA foreign_keys = 0;

DROP TABLE "ApplicationGitSources";

ALTER TABLE "ef_temp_ApplicationGitSources" RENAME TO "ApplicationGitSources";

PRAGMA foreign_keys = 1;

CREATE INDEX "IX_ApplicationGitSources_GitHubAppId" ON "ApplicationGitSources" ("GitHubAppId");

CREATE INDEX "IX_ApplicationGitSources_GitHubAppId_GitHubRepositoryId_AutoDeployEnabled" ON "ApplicationGitSources" ("GitHubAppId", "GitHubRepositoryId", "AutoDeployEnabled");

CREATE INDEX "IX_ApplicationGitSources_RegistryCredentialId" ON "ApplicationGitSources" ("RegistryCredentialId");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20270102012944_AddGitHubAppsAndPushWebhooks', '11.0.1');

