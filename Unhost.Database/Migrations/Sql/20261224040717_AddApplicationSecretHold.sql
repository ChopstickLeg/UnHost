ALTER TABLE "SwarmApplications" ADD "SecretHoldExpiresAt" INTEGER NULL;

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261224040717_AddApplicationSecretHold', '11.0.1');
