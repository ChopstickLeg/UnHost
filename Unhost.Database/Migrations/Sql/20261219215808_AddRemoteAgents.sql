ALTER TABLE "LocalSwarms" ADD COLUMN "IsRemote" INTEGER NOT NULL DEFAULT 0;

CREATE TABLE "AgentJoinTokens" (
    "TokenHash" TEXT NOT NULL CONSTRAINT "PK_AgentJoinTokens" PRIMARY KEY,
    "ClusterId" TEXT NOT NULL,
    "Label" TEXT NULL,
    "ExpiresAt" INTEGER NOT NULL,
    "ConsumedAt" INTEGER NULL
);

CREATE TABLE "RemoteAgents" (
    "ClusterId" TEXT NOT NULL CONSTRAINT "PK_RemoteAgents" PRIMARY KEY,
    "SwarmId" TEXT NULL,
    "Label" TEXT NULL,
    "Hostname" TEXT NOT NULL,
    "AgentVersion" TEXT NOT NULL,
    "ImageDigest" TEXT NOT NULL,
    "CertificateSerial" TEXT NOT NULL,
    "CertificateExpiresAt" INTEGER NOT NULL,
    "PendingCertificateSerial" TEXT NULL,
    "PendingCertificateExpiresAt" INTEGER NULL,
    "EnrolledAt" INTEGER NOT NULL,
    "RevokedAt" INTEGER NULL
);

CREATE INDEX "IX_AgentJoinTokens_ClusterId" ON "AgentJoinTokens" ("ClusterId");

CREATE UNIQUE INDEX "IX_RemoteAgents_SwarmId" ON "RemoteAgents" ("SwarmId") WHERE "SwarmId" IS NOT NULL AND "RevokedAt" IS NULL;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261219215808_AddRemoteAgents', '11.0.1');

