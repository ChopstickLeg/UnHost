ALTER TABLE "SwarmApplications" ADD "PendingExpectsRollout" INTEGER NOT NULL DEFAULT 0;

ALTER TABLE "SwarmApplications" ADD "PendingExpiresAt" INTEGER NULL;

ALTER TABLE "SwarmApplications" ADD "PendingRegistryCredentialId" TEXT NULL;

ALTER TABLE "SwarmApplications" ADD "PendingUpdateVersion" INTEGER NULL;

ALTER TABLE "SwarmApplications" ADD "PreviousRegistryCredentialId" TEXT NULL;

ALTER TABLE "SwarmApplications" ADD "RegistryCredentialId" TEXT NULL;

CREATE TABLE "RegistryCredentials" (
    "Id" TEXT NOT NULL CONSTRAINT "PK_RegistryCredentials" PRIMARY KEY,
    "Name" TEXT NOT NULL,
    "ServerAddress" TEXT NOT NULL,
    "Username" TEXT NOT NULL,
    "EncryptedSecret" TEXT NOT NULL,
    "CreatedAt" INTEGER NOT NULL,
    "UpdatedAt" INTEGER NOT NULL
);

CREATE INDEX "IX_SwarmApplications_PendingRegistryCredentialId" ON "SwarmApplications" ("PendingRegistryCredentialId");

CREATE INDEX "IX_SwarmApplications_PreviousRegistryCredentialId" ON "SwarmApplications" ("PreviousRegistryCredentialId");

CREATE INDEX "IX_SwarmApplications_RegistryCredentialId" ON "SwarmApplications" ("RegistryCredentialId");

CREATE UNIQUE INDEX "IX_RegistryCredentials_Name" ON "RegistryCredentials" ("Name");

CREATE TABLE "ef_temp_SwarmApplications" (
    "SwarmId" TEXT NOT NULL,
    "Name" TEXT NOT NULL,
    "IntentId" TEXT NOT NULL,
    "PendingExpectsRollout" INTEGER NOT NULL,
    "PendingExpiresAt" INTEGER NULL,
    "PendingRegistryCredentialId" TEXT NULL,
    "PendingUpdateVersion" INTEGER NULL,
    "PinnedSpec" TEXT NOT NULL,
    "PreviousRegistryCredentialId" TEXT NULL,
    "RegistryCredentialId" TEXT NULL,
    "Removing" INTEGER NOT NULL,
    "RequestHash" TEXT NOT NULL,
    "ServiceId" TEXT NULL,
    CONSTRAINT "PK_SwarmApplications" PRIMARY KEY ("SwarmId", "Name"),
    CONSTRAINT "FK_SwarmApplications_LocalSwarms_SwarmId" FOREIGN KEY ("SwarmId") REFERENCES "LocalSwarms" ("Id"),
    CONSTRAINT "FK_SwarmApplications_RegistryCredentials_PendingRegistryCredentialId" FOREIGN KEY ("PendingRegistryCredentialId") REFERENCES "RegistryCredentials" ("Id") ON DELETE RESTRICT,
    CONSTRAINT "FK_SwarmApplications_RegistryCredentials_PreviousRegistryCredentialId" FOREIGN KEY ("PreviousRegistryCredentialId") REFERENCES "RegistryCredentials" ("Id") ON DELETE RESTRICT,
    CONSTRAINT "FK_SwarmApplications_RegistryCredentials_RegistryCredentialId" FOREIGN KEY ("RegistryCredentialId") REFERENCES "RegistryCredentials" ("Id") ON DELETE RESTRICT
);

INSERT INTO "ef_temp_SwarmApplications" ("SwarmId", "Name", "IntentId", "PendingExpectsRollout", "PendingExpiresAt", "PendingRegistryCredentialId", "PendingUpdateVersion", "PinnedSpec", "PreviousRegistryCredentialId", "RegistryCredentialId", "Removing", "RequestHash", "ServiceId")
SELECT "SwarmId", "Name", "IntentId", "PendingExpectsRollout", "PendingExpiresAt", "PendingRegistryCredentialId", "PendingUpdateVersion", "PinnedSpec", "PreviousRegistryCredentialId", "RegistryCredentialId", "Removing", "RequestHash", "ServiceId"
FROM "SwarmApplications";

PRAGMA foreign_keys = 0;

DROP TABLE "SwarmApplications";

ALTER TABLE "ef_temp_SwarmApplications" RENAME TO "SwarmApplications";

PRAGMA foreign_keys = 1;

CREATE INDEX "IX_SwarmApplications_PendingRegistryCredentialId" ON "SwarmApplications" ("PendingRegistryCredentialId");

CREATE INDEX "IX_SwarmApplications_PreviousRegistryCredentialId" ON "SwarmApplications" ("PreviousRegistryCredentialId");

CREATE INDEX "IX_SwarmApplications_RegistryCredentialId" ON "SwarmApplications" ("RegistryCredentialId");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261221005314_AddRegistryCredentials', '11.0.1');

