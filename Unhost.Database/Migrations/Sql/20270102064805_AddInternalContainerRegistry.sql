ALTER TABLE "ApplicationGitSources" ADD "UseInternalRegistry" INTEGER NOT NULL DEFAULT 0;

ALTER TABLE "SwarmApplications" ADD "PreservedPreviousSpec" TEXT NULL;

CREATE TABLE "InternalRegistrySettings" (
    "Id" INTEGER NOT NULL CONSTRAINT "PK_InternalRegistrySettings" PRIMARY KEY,
    "Enabled" INTEGER NOT NULL DEFAULT 1,
    "LocalPort" INTEGER NOT NULL DEFAULT 5050,
    "PublicHostname" TEXT NULL,
    "ManageCaddyRoute" INTEGER NOT NULL DEFAULT 1,
    "Username" TEXT NOT NULL,
    "EncryptedPassword" TEXT NOT NULL,
    "PasswordBcryptHash" TEXT NOT NULL,
    "PreviousUsername" TEXT NULL,
    "PreviousPasswordBcryptHash" TEXT NULL,
    "RetentionKeepCount" INTEGER NOT NULL DEFAULT 5,
    "AutoGcEnabled" INTEGER NOT NULL DEFAULT 1,
    "GcIntervalHours" INTEGER NOT NULL DEFAULT 24,
    "LastGcAt" INTEGER NULL,
    "LastGcStatus" TEXT NULL,
    "LastGcSummary" TEXT NULL,
    "LastGcManifestsDeleted" INTEGER NULL,
    "LastGcReclaimedBytes" INTEGER NULL,
    "CreatedAt" INTEGER NOT NULL,
    "UpdatedAt" INTEGER NOT NULL,
    CONSTRAINT "CK_InternalRegistrySettings_SingleRow" CHECK (Id = 1)
);

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20270102064805_AddInternalContainerRegistry', '11.0.1');

