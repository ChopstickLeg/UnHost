CREATE TABLE "BackupLocations" (
    "Id" TEXT NOT NULL CONSTRAINT "PK_BackupLocations" PRIMARY KEY,
    "Name" TEXT NOT NULL,
    "Bucket" TEXT NOT NULL,
    "Region" TEXT NOT NULL,
    "EndpointUrl" TEXT NULL,
    "Prefix" TEXT NULL,
    "AccessKeyId" TEXT NOT NULL,
    "EncryptedSecretAccessKey" TEXT NOT NULL,
    "ForcePathStyle" INTEGER NOT NULL DEFAULT 0,
    "CreatedAt" INTEGER NOT NULL,
    "UpdatedAt" INTEGER NOT NULL,
    "LastBackupAt" INTEGER NULL,
    "LastBackupKey" TEXT NULL
);

CREATE UNIQUE INDEX "IX_BackupLocations_Name" ON "BackupLocations" ("Name");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261228063401_AddBackupLocations', '11.0.1');
