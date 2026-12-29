CREATE INDEX "IX_SwarmApplications_SwarmId_IntentId" ON "SwarmApplications" ("SwarmId", "IntentId");
CREATE INDEX "IX_SwarmApplications_SwarmId_ServiceId" ON "SwarmApplications" ("SwarmId", "ServiceId");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261229063536_AddSwarmApplicationLookupIndexes', '11.0.1');
