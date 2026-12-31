CREATE TABLE "OperatorUserApiKeys" (
    "Id" TEXT NOT NULL CONSTRAINT "PK_OperatorUserApiKeys" PRIMARY KEY,
    "UserId" TEXT NOT NULL,
    "Name" TEXT NOT NULL,
    "KeyPrefix" TEXT NOT NULL,
    "KeyHash" TEXT NOT NULL,
    "Scope" TEXT NOT NULL,
    "CreatedAt" INTEGER NOT NULL,
    "ExpiresAt" INTEGER NULL,
    "RevokedAt" INTEGER NULL,
    "LastUsedAt" INTEGER NULL,
    CONSTRAINT "FK_OperatorUserApiKeys_AspNetUsers_UserId" FOREIGN KEY ("UserId") REFERENCES "AspNetUsers" ("Id") ON DELETE CASCADE
);

CREATE UNIQUE INDEX "IX_OperatorUserApiKeys_KeyHash" ON "OperatorUserApiKeys" ("KeyHash");
CREATE INDEX "IX_OperatorUserApiKeys_UserId" ON "OperatorUserApiKeys" ("UserId");

INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261230230000_AddOperatorUserApiKeys', '11.0.1');
