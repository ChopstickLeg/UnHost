ALTER TABLE "RemoteAgents" ADD COLUMN "CertificateIssuerFingerprint" TEXT NULL;
ALTER TABLE "RemoteAgents" ADD COLUMN "PendingCertificateIssuerFingerprint" TEXT NULL;
ALTER TABLE "RemoteAgents" ADD COLUMN "TrustedCaFingerprints" TEXT NULL;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261229022113_AddAgentPkiTracking', '11.0.1');
