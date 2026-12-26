CREATE TABLE "SwarmVolumes" (
    "SwarmId" TEXT NOT NULL,
    "Name" TEXT NOT NULL,
    "StorageNodeId" TEXT NOT NULL,
    "StorageNodeHostname" TEXT NULL,
    "LastApplicationName" TEXT NULL,
    "CreatedAt" INTEGER NOT NULL,
    "UpdatedAt" INTEGER NOT NULL,
    CONSTRAINT "PK_SwarmVolumes" PRIMARY KEY ("SwarmId", "Name"),
    CONSTRAINT "FK_SwarmVolumes_LocalSwarms_SwarmId" FOREIGN KEY ("SwarmId") REFERENCES "LocalSwarms" ("Id")
);

CREATE INDEX "IX_SwarmVolumes_SwarmId_StorageNodeId" ON "SwarmVolumes" ("SwarmId", "StorageNodeId");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261226064031_AddSwarmVolumes', '11.0.1');

