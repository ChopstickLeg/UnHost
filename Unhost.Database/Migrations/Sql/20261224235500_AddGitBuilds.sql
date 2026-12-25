CREATE TABLE "ApplicationGitSources" (
    "SwarmId" TEXT NOT NULL,
    "ApplicationName" TEXT NOT NULL,
    "RepositoryUrl" TEXT NOT NULL,
    "DefaultRef" TEXT NOT NULL,
    "DockerfilePath" TEXT NOT NULL,
    "BuildContext" TEXT NOT NULL,
    "TargetRepository" TEXT NOT NULL,
    "RegistryCredentialId" TEXT NULL,
    "GitUsername" TEXT NULL,
    "EncryptedGitSecret" TEXT NULL,
    "CreatedAt" INTEGER NOT NULL,
    "UpdatedAt" INTEGER NOT NULL,
    CONSTRAINT "PK_ApplicationGitSources" PRIMARY KEY ("SwarmId", "ApplicationName"),
    CONSTRAINT "FK_ApplicationGitSources_LocalSwarms_SwarmId" FOREIGN KEY ("SwarmId") REFERENCES "LocalSwarms" ("Id"),
    CONSTRAINT "FK_ApplicationGitSources_RegistryCredentials_RegistryCredentialId" FOREIGN KEY ("RegistryCredentialId") REFERENCES "RegistryCredentials" ("Id") ON DELETE RESTRICT,
    CONSTRAINT "FK_ApplicationGitSources_SwarmApplications_SwarmId_ApplicationName" FOREIGN KEY ("SwarmId", "ApplicationName") REFERENCES "SwarmApplications" ("SwarmId", "Name") ON DELETE CASCADE
);

CREATE TABLE "GitBuilds" (
    "Id" TEXT NOT NULL CONSTRAINT "PK_GitBuilds" PRIMARY KEY,
    "SwarmId" TEXT NOT NULL,
    "ApplicationName" TEXT NOT NULL,
    "ClusterId" TEXT NULL,
    "RepositoryUrl" TEXT NOT NULL,
    "RequestedRef" TEXT NOT NULL,
    "ResolvedCommit" TEXT NULL,
    "DockerfilePath" TEXT NOT NULL,
    "BuildContext" TEXT NOT NULL,
    "TargetRepository" TEXT NOT NULL,
    "RegistryCredentialId" TEXT NULL,
    "RegistryCredentialName" TEXT NULL,
    "Status" TEXT NOT NULL,
    "CurrentStage" TEXT NOT NULL,
    "FailedStage" TEXT NULL,
    "ImageDigest" TEXT NULL,
    "ImageReference" TEXT NULL,
    "ServiceId" TEXT NULL,
    "ErrorMessage" TEXT NULL,
    "LogText" TEXT NOT NULL,
    "LogTruncated" INTEGER NOT NULL,
    "CreatedAt" INTEGER NOT NULL,
    "StartedAt" INTEGER NULL,
    "FinishedAt" INTEGER NULL
);

CREATE INDEX "IX_ApplicationGitSources_RegistryCredentialId" ON "ApplicationGitSources" ("RegistryCredentialId");

CREATE INDEX "IX_GitBuilds_Status" ON "GitBuilds" ("Status");

CREATE INDEX "IX_GitBuilds_SwarmId_ApplicationName_CreatedAt" ON "GitBuilds" ("SwarmId", "ApplicationName", "CreatedAt");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261224235500_AddGitBuilds', '11.0.1');

