CREATE TABLE "SwarmApplications" (
    "SwarmId" TEXT NOT NULL,
    "Name" TEXT NOT NULL,
    "IntentId" TEXT NOT NULL,
    "RequestHash" TEXT NOT NULL,
    "PinnedSpec" TEXT NOT NULL,
    "ServiceId" TEXT NULL,
    "Removing" INTEGER NOT NULL,
    CONSTRAINT "PK_SwarmApplications" PRIMARY KEY ("SwarmId", "Name"),
    CONSTRAINT "FK_SwarmApplications_LocalSwarms_SwarmId" FOREIGN KEY ("SwarmId") REFERENCES "LocalSwarms" ("Id")
);

CREATE TABLE "SwarmRestarts" (
    "SwarmId" TEXT NOT NULL,
    "ServiceId" TEXT NOT NULL,
    "RequestKey" TEXT NOT NULL,
    "ForceUpdate" TEXT NOT NULL,
    CONSTRAINT "PK_SwarmRestarts" PRIMARY KEY ("SwarmId", "ServiceId", "RequestKey")
);

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261130212415_AddSwarmApplications', '11.0.0');

