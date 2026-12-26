CREATE TABLE "ApplicationDeployments" (
    "Id" TEXT NOT NULL CONSTRAINT "PK_ApplicationDeployments" PRIMARY KEY,
    "SwarmId" TEXT NOT NULL,
    "ApplicationName" TEXT NOT NULL,
    "IntentId" TEXT NOT NULL,
    "ServiceId" TEXT NULL,
    "ClusterId" TEXT NULL,
    "ConfigVersion" INTEGER NOT NULL,
    "Trigger" TEXT NOT NULL,
    "Image" TEXT NULL,
    "ImageDigest" TEXT NULL,
    "GitCommit" TEXT NULL,
    "GitRef" TEXT NULL,
    "GitBuildId" TEXT NULL,
    "RegistryCredentialId" TEXT NULL,
    "SourceDeploymentId" TEXT NULL,
    "SourceConfigVersion" INTEGER NULL,
    "SpecSnapshotJson" TEXT NOT NULL,
    "DesiredReplicas" INTEGER NOT NULL,
    "PreviousServiceVersion" INTEGER NULL,
    "BaselineUpdateStartedAt" INTEGER NULL,
    "Status" TEXT NOT NULL,
    "FailureReason" TEXT NULL,
    "RecoveryStatus" TEXT NOT NULL,
    "RecoveryTargetDeploymentId" TEXT NULL,
    "RecoveryTargetConfigVersion" INTEGER NULL,
    "RecoveryMessage" TEXT NULL,
    "RecoveryServiceVersion" INTEGER NULL,
    "RecoveryBaselineUpdateStartedAt" INTEGER NULL,
    "RecoveryStartedAt" INTEGER NULL,
    "Notes" TEXT NULL,
    "CreatedAt" INTEGER NOT NULL,
    "FinishedAt" INTEGER NULL,
    "RecoveredAt" INTEGER NULL,
    CONSTRAINT "FK_ApplicationDeployments_LocalSwarms_SwarmId" FOREIGN KEY ("SwarmId") REFERENCES "LocalSwarms" ("Id")
);

CREATE INDEX "IX_ApplicationDeployments_Status_RecoveryStatus" ON "ApplicationDeployments" ("Status", "RecoveryStatus");

CREATE UNIQUE INDEX "IX_ApplicationDeployments_SwarmId_ApplicationName_ConfigVersion" ON "ApplicationDeployments" ("SwarmId", "ApplicationName", "ConfigVersion");

CREATE INDEX "IX_ApplicationDeployments_SwarmId_ApplicationName_Status_ConfigVersion" ON "ApplicationDeployments" ("SwarmId", "ApplicationName", "Status", "ConfigVersion");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261225194900_AddApplicationDeployments', '11.0.1');

