using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Unhost.Agent.V1;
using Unhost.API.Agents;
using Unhost.API.Recovery;
using Unhost.Application;
using Unhost.Application.Models.DTO.Response;
using Unhost.Registry;
using Unhost.S3;

namespace Unhost.Tests.Integration;

[Trait("Category", "Integration")]
public sealed class BackupsApiTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task BackupLocations_CrudTestEncryptsSecretSupportsMultipleAndRejectsInvalidTarget()
    {
        var s3 = new InMemoryS3BackupStorage();
        using var factory = new ApiFactory { S3BackupStorage = s3 };
        using var client = factory.NewClient();

        using var unauth = await client.GetAsync("/api/backups/locations");
        Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);

        await SignInAsync(client);

        // Connection test fails cleanly with 422 on bad credentials
        s3.Failure = new S3OperationException(422, "Authentication failed (InvalidAccessKeyId).");
        using var badTest = await client.PostAsJsonAsync("/api/backups/s3/test", new
        {
            bucket = "unhost-backups",
            region = "us-east-1",
            endpointUrl = "http://127.0.0.1:9000",
            prefix = "prod",
            accessKeyId = "bad-key",
            secretAccessKey = "bad-secret-value",
            forcePathStyle = true
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badTest.StatusCode);
        Assert.DoesNotContain("bad-secret-value", await badTest.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // Creating an invalid location is rejected and nothing is persisted
        using var badCreate = await client.PostAsJsonAsync("/api/backups/locations", new
        {
            name = "Broken S3",
            bucket = "unhost-backups",
            region = "us-east-1",
            endpointUrl = "http://127.0.0.1:9000",
            prefix = "prod",
            accessKeyId = "bad-key",
            secretAccessKey = "bad-secret-value",
            forcePathStyle = true
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, badCreate.StatusCode);
        Assert.Empty((await client.GetFromJsonAsync<BackupLocationResponse[]>("/api/backups/locations", JsonOptions))!);

        // Succeeding test + creating multiple valid S3 locations
        s3.Failure = null;
        const string secret1 = "s3_primary_secret_key_!@#$%^&*()";
        const string secret2 = "s3_secondary_secret_key_987654321";

        using var okTest = await client.PostAsJsonAsync("/api/backups/s3/test", new
        {
            bucket = "unhost-backups",
            region = "us-east-1",
            endpointUrl = "http://127.0.0.1:9000/",
            prefix = "/prod/control-plane/",
            accessKeyId = "minioadmin",
            secretAccessKey = secret1,
            forcePathStyle = true
        });
        Assert.Equal(HttpStatusCode.OK, okTest.StatusCode);
        var testResult = await okTest.Content.ReadFromJsonAsync<S3ConnectionTestResponse>(JsonOptions);
        Assert.True(testResult!.Valid);

        using var create1 = await client.PostAsJsonAsync("/api/backups/locations", new
        {
            name = "Primary MinIO",
            bucket = "unhost-backups",
            region = "US-EAST-1",
            endpointUrl = "http://127.0.0.1:9000/",
            prefix = "/prod/control-plane/",
            accessKeyId = "minioadmin",
            secretAccessKey = secret1,
            forcePathStyle = true
        });
        Assert.Equal(HttpStatusCode.Created, create1.StatusCode);
        Assert.Equal("no-store", create1.Headers.CacheControl?.ToString());
        var create1Json = await create1.Content.ReadAsStringAsync();
        Assert.DoesNotContain(secret1, create1Json, StringComparison.Ordinal);
        Assert.DoesNotContain("encryptedSecret", create1Json, StringComparison.OrdinalIgnoreCase);

        var loc1 = JsonSerializer.Deserialize<BackupLocationResponse>(create1Json, JsonOptions)!;
        Assert.Equal("Primary MinIO", loc1.Name);
        Assert.Equal("unhost-backups", loc1.Bucket);
        Assert.Equal("us-east-1", loc1.Region);
        Assert.Equal("http://127.0.0.1:9000", loc1.EndpointUrl);
        Assert.Equal("prod/control-plane", loc1.Prefix);
        Assert.True(loc1.ForcePathStyle);

        using var create2 = await client.PostAsJsonAsync("/api/backups/locations", new
        {
            name = "Secondary AWS",
            bucket = "unhost-dr-bucket",
            region = "eu-west-1",
            endpointUrl = (string?)null,
            prefix = (string?)null,
            accessKeyId = "AKIAEXAMPLE123",
            secretAccessKey = secret2,
            forcePathStyle = false
        });
        Assert.Equal(HttpStatusCode.Created, create2.StatusCode);
        var loc2 = (await create2.Content.ReadFromJsonAsync<BackupLocationResponse>(JsonOptions))!;

        var listed = await client.GetFromJsonAsync<BackupLocationResponse[]>("/api/backups/locations", JsonOptions);
        Assert.Equal(2, listed!.Length);

        // Verify SQLite stores encrypted secret, not plaintext
        var dbPath = Path.Combine(factory.DataDirectory, "unhost.db");
        string storedCiphertext;
        await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT EncryptedSecretAccessKey FROM BackupLocations WHERE Id = $id";
            cmd.Parameters.AddWithValue("$id", loc1.Id);
            storedCiphertext = (string)(await cmd.ExecuteScalarAsync())!;
        }
        Assert.NotEqual(secret1, storedCiphertext);
        Assert.DoesNotContain(secret1, storedCiphertext, StringComparison.Ordinal);

        // Duplicate name returns 409
        using var duplicate = await client.PostAsJsonAsync("/api/backups/locations", new
        {
            name = "Primary MinIO",
            bucket = "other-bucket",
            region = "us-east-1",
            accessKeyId = "key",
            secretAccessKey = "secret",
            forcePathStyle = false
        });
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);

        // Changing target bucket/endpoint without re-entering secret returns 400 before calling S3
        var testsBefore = s3.TestCalls;
        using var endpointHijack = await client.PutAsJsonAsync($"/api/backups/locations/{loc1.Id}", new
        {
            name = "Primary MinIO",
            bucket = "unhost-backups",
            region = "us-east-1",
            endpointUrl = "https://attacker.example.com",
            prefix = "prod/control-plane",
            accessKeyId = "minioadmin",
            forcePathStyle = true
        });
        Assert.Equal(HttpStatusCode.BadRequest, endpointHijack.StatusCode);
        Assert.Equal(testsBefore, s3.TestCalls);

        // Renaming without secret succeeds without calling S3
        using var rename = await client.PutAsJsonAsync($"/api/backups/locations/{loc1.Id}", new
        {
            name = "Primary MinIO Renamed",
            bucket = "unhost-backups",
            region = "us-east-1",
            endpointUrl = "http://127.0.0.1:9000",
            prefix = "prod/control-plane",
            accessKeyId = "minioadmin",
            forcePathStyle = true
        });
        Assert.Equal(HttpStatusCode.OK, rename.StatusCode);
        Assert.Equal(testsBefore, s3.TestCalls);

        // Corrupted ciphertext returns 422 on test instead of 500
        await using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE BackupLocations SET EncryptedSecretAccessKey = 'corrupt-ciphertext' WHERE Id = $id";
            cmd.Parameters.AddWithValue("$id", loc2.Id);
            await cmd.ExecuteNonQueryAsync();
        }
        using var decryptFail = await client.PostAsync($"/api/backups/locations/{loc2.Id}/test", null);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, decryptFail.StatusCode);
        Assert.Contains("decrypted", await decryptFail.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);

        // Delete removes location
        using var delete = await client.DeleteAsync($"/api/backups/locations/{loc2.Id}");
        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
        var remaining = await client.GetFromJsonAsync<BackupLocationResponse[]>("/api/backups/locations", JsonOptions);
        Assert.Single(remaining!);
    }

    [Fact]
    public async Task ExportAndRestoreToReplacementHost_PreservesOperatorCredentialsAgentCaAndAllowsLocalSwarmHandover()
    {
        var s3 = new InMemoryS3BackupStorage();
        var regValidator = new RecordingRegistryValidator();
        const string operatorEmail = "ops@example.com";
        const string operatorPassword = "CorrectHorseBatteryStaple1!";
        const string registrySecret = "ghp_original_registry_token_abc123";
        const string s3Secret = "minio_secret_key_for_backup_roundtrip";
        const string backupPassphrase = "very-strong-backup-passphrase-2026!";

        string originalCaFingerprint;
        string enrolledClusterId;
        X509Certificate2 enrolledAgentCert;
        string uploadedObjectKey;

        // 1. Original control plane: seed operator, registry credential, multiple S3 locations, enrolled agent, and local Swarm.
        using (var sourceFactory = new ApiFactory { S3BackupStorage = s3, RegistryValidator = regValidator })
        using (var sourceClient = sourceFactory.NewClient())
        {
            await SignInAsync(sourceClient, operatorEmail, operatorPassword);

            using var regResp = await sourceClient.PostAsJsonAsync("/api/registries", new
            {
                name = "GHCR Prod",
                serverAddress = "ghcr.io",
                username = "deploy-bot",
                secret = registrySecret
            });
            Assert.Equal(HttpStatusCode.Created, regResp.StatusCode);

            using var locResp = await sourceClient.PostAsJsonAsync("/api/backups/locations", new
            {
                name = "Primary S3",
                bucket = "unhost-backups",
                region = "us-east-1",
                endpointUrl = "http://127.0.0.1:9000",
                prefix = "control-plane",
                accessKeyId = "minioadmin",
                secretAccessKey = s3Secret,
                forcePathStyle = true
            });
            Assert.Equal(HttpStatusCode.Created, locResp.StatusCode);
            var loc = (await locResp.Content.ReadFromJsonAsync<BackupLocationResponse>(JsonOptions))!;

            using var loc2Resp = await sourceClient.PostAsJsonAsync("/api/backups/locations", new
            {
                name = "Secondary R2",
                bucket = "unhost-r2-bucket",
                region = "auto",
                endpointUrl = "https://r2.example.com",
                prefix = "dr",
                accessKeyId = "r2-key",
                secretAccessKey = "r2-secret-value",
                forcePathStyle = true
            });
            Assert.Equal(HttpStatusCode.Created, loc2Resp.StatusCode);

            // Enroll a remote agent and seed a formerly-local Swarm with an application.
            using (var scope = sourceFactory.Services.CreateScope())
            {
                var ca = scope.ServiceProvider.GetRequiredService<AgentCertificateAuthority>();
                originalCaFingerprint = ca.CaFingerprintSha256;

                var enrollmentStore = scope.ServiceProvider.GetRequiredService<IAgentEnrollmentStore>();
                var issued = await enrollmentStore.CreateTokenAsync("eu-prod");
                var consumed = await enrollmentStore.TryConsumeTokenAsync(issued.Token);
                Assert.True(consumed.Succeeded);
                enrolledClusterId = consumed.ClusterId;

                using var agentKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                var csr = new CertificateRequest("CN=agent", agentKey, HashAlgorithmName.SHA256);
                var signed = ca.SignAgentCsr(csr.CreateSigningRequest(), enrolledClusterId);
                enrolledAgentCert = X509Certificate2.CreateFromPem(signed.CertificatePem);

                await enrollmentStore.RecordEnrollmentAsync(
                    enrolledClusterId,
                    "eu-manager-1",
                    "0.1.0",
                    signed.SerialNumber,
                    signed.ExpiresAt,
                    "eu-prod");

                var localSwarmStore = scope.ServiceProvider.GetRequiredService<ILocalSwarmStore>();
                Assert.True(await localSwarmStore.RegisterAsync("swarm-formerly-local", CancellationToken.None));

                var appStore = scope.ServiceProvider.GetRequiredService<ISwarmApplicationStore>();
                appStore.Add(new Unhost.Application.Models.Database.SwarmApplication
                {
                    SwarmId = "swarm-formerly-local",
                    Name = "billing-api",
                    IntentId = "intent-billing-1",
                    RequestHash = "hash-billing-1",
                    PinnedSpec = "{}",
                    ServiceId = "svc-billing-1"
                });
                await appStore.SaveAsync(CancellationToken.None);
            }

            // Export two backups back-to-back within one second: unique suffixes prevent overwrites
            using var exportResp = await sourceClient.PostAsJsonAsync($"/api/backups/locations/{loc.Id}/export", new
            {
                passphrase = backupPassphrase
            });
            Assert.Equal(HttpStatusCode.OK, exportResp.StatusCode);
            var exported = (await exportResp.Content.ReadFromJsonAsync<ExportBackupResponse>(JsonOptions))!;
            uploadedObjectKey = exported.ObjectKey;
            Assert.StartsWith("control-plane/unhost-backup-", uploadedObjectKey, StringComparison.Ordinal);
            Assert.EndsWith(".uhbk", uploadedObjectKey, StringComparison.Ordinal);
            Assert.True(exported.SizeBytes > 100);

            using var exportResp2 = await sourceClient.PostAsJsonAsync($"/api/backups/locations/{loc.Id}/export", new
            {
                passphrase = backupPassphrase
            });
            Assert.Equal(HttpStatusCode.OK, exportResp2.StatusCode);
            var exported2 = (await exportResp2.Content.ReadFromJsonAsync<ExportBackupResponse>(JsonOptions))!;
            Assert.NotEqual(uploadedObjectKey, exported2.ObjectKey);

            // Snapshots endpoint lists both uploaded backups
            var snapshots = await sourceClient.GetFromJsonAsync<BackupSnapshotResponse[]>(
                $"/api/backups/locations/{loc.Id}/snapshots", JsonOptions);
            Assert.Equal(2, snapshots!.Length);
            Assert.Contains(snapshots, s => s.Key == uploadedObjectKey);
            Assert.Contains(snapshots, s => s.Key == exported2.ObjectKey);
        }

        // 2. Replacement host: brand-new empty DataDirectory.
        var replacementDir = Path.Combine(Path.GetTempPath(), "unhost-restore-test", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(replacementDir);
        await File.WriteAllTextAsync(Path.Combine(replacementDir, "bootstrap.txt"), ApiFactory.BootstrapSecret + "\n");

        try
        {
            using (var freshFactory = new ApiFactory(replacementDir) { S3BackupStorage = s3, RegistryValidator = regValidator })
            using (var freshClient = freshFactory.NewClient())
            {
                var statusBefore = await freshClient.GetFromJsonAsync<StatusResponse>("/api/status", JsonOptions);
                Assert.False(statusBefore!.SetupComplete);

                // Wrong bootstrap secret is forbidden (403)
                using var wrongBootstrap = await freshClient.PostAsJsonAsync("/api/backups/restore/snapshots", new
                {
                    bootstrapSecret = "wrong-bootstrap",
                    bucket = "unhost-backups",
                    region = "us-east-1",
                    endpointUrl = "http://127.0.0.1:9000",
                    prefix = "control-plane",
                    accessKeyId = "minioadmin",
                    secretAccessKey = s3Secret,
                    forcePathStyle = true
                });
                Assert.Equal(HttpStatusCode.Forbidden, wrongBootstrap.StatusCode);

                // Valid bootstrap secret lists snapshots
                using var listSnapResp = await freshClient.PostAsJsonAsync("/api/backups/restore/snapshots", new
                {
                    bootstrapSecret = ApiFactory.BootstrapSecret,
                    bucket = "unhost-backups",
                    region = "us-east-1",
                    endpointUrl = "http://127.0.0.1:9000",
                    prefix = "control-plane",
                    accessKeyId = "minioadmin",
                    secretAccessKey = s3Secret,
                    forcePathStyle = true
                });
                Assert.Equal(HttpStatusCode.OK, listSnapResp.StatusCode);
                var restoreSnaps = await listSnapResp.Content.ReadFromJsonAsync<BackupSnapshotResponse[]>(JsonOptions);
                Assert.Contains(restoreSnaps!, s => s.Key == uploadedObjectKey);

                // Wrong passphrase fails with 422 and leaves no pending restore marker
                using var wrongPass = await freshClient.PostAsJsonAsync("/api/backups/restore", new
                {
                    bootstrapSecret = ApiFactory.BootstrapSecret,
                    bucket = "unhost-backups",
                    region = "us-east-1",
                    endpointUrl = "http://127.0.0.1:9000",
                    prefix = "control-plane",
                    accessKeyId = "minioadmin",
                    secretAccessKey = s3Secret,
                    forcePathStyle = true,
                    objectKey = uploadedObjectKey,
                    passphrase = "completely-wrong-passphrase"
                });
                Assert.Equal(HttpStatusCode.UnprocessableEntity, wrongPass.StatusCode);
                Assert.False(File.Exists(Path.Combine(replacementDir, ".pending-restore", "READY")));

                // Valid passphrase stages restore and returns 202 Accepted
                using var restoreResp = await freshClient.PostAsJsonAsync("/api/backups/restore", new
                {
                    bootstrapSecret = ApiFactory.BootstrapSecret,
                    bucket = "unhost-backups",
                    region = "us-east-1",
                    endpointUrl = "http://127.0.0.1:9000",
                    prefix = "control-plane",
                    accessKeyId = "minioadmin",
                    secretAccessKey = s3Secret,
                    forcePathStyle = true,
                    objectKey = uploadedObjectKey,
                    passphrase = backupPassphrase
                });
                Assert.Equal(HttpStatusCode.Accepted, restoreResp.StatusCode);
                var pendingRestoreDir = Path.Combine(replacementDir, ".pending-restore");
                Assert.True(File.Exists(Path.Combine(pendingRestoreDir, "READY")));

                if (!OperatingSystem.IsWindows())
                {
                    const UnixFileMode ownerDir = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
                    const UnixFileMode ownerFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                    Assert.Equal(ownerDir, File.GetUnixFileMode(pendingRestoreDir));
                    Assert.Equal(ownerDir, File.GetUnixFileMode(Path.Combine(pendingRestoreDir, "agent-pki")));
                    Assert.Equal(ownerDir, File.GetUnixFileMode(Path.Combine(pendingRestoreDir, "DataProtection-Keys")));
                    Assert.Equal(ownerFile, File.GetUnixFileMode(Path.Combine(pendingRestoreDir, "unhost.db")));
                    Assert.Equal(ownerFile, File.GetUnixFileMode(Path.Combine(pendingRestoreDir, "agent-pki", "ca.key")));
                    Assert.Equal(ownerFile, File.GetUnixFileMode(Path.Combine(pendingRestoreDir, "READY")));
                    foreach (var keyFile in Directory.EnumerateFiles(Path.Combine(pendingRestoreDir, "DataProtection-Keys")))
                        Assert.Equal(ownerFile, File.GetUnixFileMode(keyFile));
                }

                // Competing second restore and concurrent setup are rejected with 409 while restore is staged
                using var competingRestore = await freshClient.PostAsJsonAsync("/api/backups/restore", new
                {
                    bootstrapSecret = ApiFactory.BootstrapSecret,
                    bucket = "unhost-backups",
                    region = "us-east-1",
                    endpointUrl = "http://127.0.0.1:9000",
                    prefix = "control-plane",
                    accessKeyId = "minioadmin",
                    secretAccessKey = s3Secret,
                    forcePathStyle = true,
                    objectKey = uploadedObjectKey,
                    passphrase = backupPassphrase
                });
                Assert.Equal(HttpStatusCode.Conflict, competingRestore.StatusCode);

                using var competingSetup = await freshClient.PostAsJsonAsync("/api/auth/setup", new
                {
                    email = "race@example.com",
                    password = operatorPassword,
                    bootstrapSecret = ApiFactory.BootstrapSecret
                });
                Assert.Equal(HttpStatusCode.Conflict, competingSetup.StatusCode);
            }

            // 3. Restart replacement host on the same DataDirectory: pending restore applies automatically at startup!
            using (var restoredFactory = new ApiFactory(replacementDir) { S3BackupStorage = s3, RegistryValidator = regValidator })
            using (var restoredClient = restoredFactory.NewClient())
            {
                Assert.False(Directory.Exists(Path.Combine(replacementDir, ".pending-restore")));

                var statusAfter = await restoredClient.GetFromJsonAsync<StatusResponse>("/api/status", JsonOptions);
                Assert.True(statusAfter!.SetupComplete);

                // First-run setup and bootstrap restore are now blocked
                using var blockedSetup = await restoredClient.PostAsJsonAsync("/api/auth/setup", new
                {
                    email = "attacker@example.com",
                    password = operatorPassword,
                    bootstrapSecret = ApiFactory.BootstrapSecret
                });
                Assert.Equal(HttpStatusCode.Forbidden, blockedSetup.StatusCode);

                using var blockedRestore = await restoredClient.PostAsJsonAsync("/api/backups/restore/snapshots", new
                {
                    bootstrapSecret = ApiFactory.BootstrapSecret,
                    bucket = "unhost-backups",
                    region = "us-east-1",
                    endpointUrl = "http://127.0.0.1:9000",
                    prefix = "control-plane",
                    accessKeyId = "minioadmin",
                    secretAccessKey = s3Secret,
                    forcePathStyle = true
                });
                Assert.Equal(HttpStatusCode.Forbidden, blockedRestore.StatusCode);

                // Original operator signs in successfully
                using var login = await restoredClient.PostAsJsonAsync("/api/auth/login", new
                {
                    email = operatorEmail,
                    password = operatorPassword
                });
                Assert.Equal(HttpStatusCode.OK, login.StatusCode);

                // Stored registry credential is present AND decrypts to the exact original secret!
                var registries = await restoredClient.GetFromJsonAsync<RegistryCredentialResponse[]>("/api/registries", JsonOptions);
                var ghcr = Assert.Single(registries!);
                Assert.Equal("GHCR Prod", ghcr.Name);
                using var validateReg = await restoredClient.PostAsync($"/api/registries/{ghcr.Id}/validate", null);
                Assert.Equal(HttpStatusCode.OK, validateReg.StatusCode);
                Assert.Equal(("ghcr.io", "deploy-bot", registrySecret), regValidator.LastCall);

                // Both saved S3 backup locations survived AND decrypt to their original secrets!
                var locations = await restoredClient.GetFromJsonAsync<BackupLocationResponse[]>("/api/backups/locations", JsonOptions);
                Assert.Equal(2, locations!.Length);
                var primary = locations.Single(l => l.Name == "Primary S3");
                using var testPrimary = await restoredClient.PostAsync($"/api/backups/locations/{primary.Id}/test", null);
                Assert.Equal(HttpStatusCode.OK, testPrimary.StatusCode);
                Assert.Equal(s3Secret, s3.LastTestedSettings!.SecretAccessKey);

                // Agent CA was restored intact, validates prior agent mTLS cert without re-enrollment,
                // and supports adding a new replacement host SAN.
                using var scope = restoredFactory.Services.CreateScope();
                var restoredCa = scope.ServiceProvider.GetRequiredService<AgentCertificateAuthority>();
                Assert.Equal(originalCaFingerprint, restoredCa.CaFingerprintSha256);
                Assert.True(restoredCa.ValidateClientCertificate(enrolledAgentCert, out var validatedClusterId, out var certErr), certErr);
                Assert.Equal(enrolledClusterId, validatedClusterId);
                Assert.True(restoredCa.EnsureServerHostname("replacement-host.example.com"));

                // Formerly-local Swarm can transition cleanly to remote-agent management without losing apps.
                var enrollmentStore = scope.ServiceProvider.GetRequiredService<IAgentEnrollmentStore>();
                Assert.False(await enrollmentStore.ClaimSwarmAsync(enrolledClusterId, "swarm-formerly-local", CancellationToken.None));
                Assert.True(await enrollmentStore.ClaimSwarmAsync(enrolledClusterId, "swarm-formerly-local", CancellationToken.None, allowLocalHandover: true));
                Assert.True(await enrollmentStore.OwnsSwarmAsync(enrolledClusterId, "swarm-formerly-local", CancellationToken.None));

                var appStore = scope.ServiceProvider.GetRequiredService<ISwarmApplicationStore>();
                var preservedApp = await appStore.FindAsync("swarm-formerly-local", "billing-api", CancellationToken.None);
                Assert.NotNull(preservedApp);
            }
        }
        finally
        {
            enrolledAgentCert.Dispose();
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(replacementDir))
                Directory.Delete(replacementDir, recursive: true);
        }
    }

    [Fact]
    public async Task Restore_RejectsBackupMissingDataProtectionKeysWhenEncryptedCredentialsExist()
    {
        var s3 = new InMemoryS3BackupStorage();
        var regValidator = new RecordingRegistryValidator();
        const string passphrase = "another-strong-passphrase-2026!";

        string objectKey;
        using (var sourceFactory = new ApiFactory { S3BackupStorage = s3, RegistryValidator = regValidator })
        using (var client = sourceFactory.NewClient())
        {
            await SignInAsync(client);
            using var locResp = await client.PostAsJsonAsync("/api/backups/locations", new
            {
                name = "S3",
                bucket = "unhost-backups",
                region = "us-east-1",
                endpointUrl = "http://127.0.0.1:9000",
                accessKeyId = "key",
                secretAccessKey = "secret",
                forcePathStyle = true
            });
            var loc = (await locResp.Content.ReadFromJsonAsync<BackupLocationResponse>(JsonOptions))!;

            using var exportResp = await client.PostAsJsonAsync($"/api/backups/locations/{loc.Id}/export", new { passphrase });
            Assert.Equal(HttpStatusCode.OK, exportResp.StatusCode);
            objectKey = (await exportResp.Content.ReadFromJsonAsync<ExportBackupResponse>(JsonOptions))!.ObjectKey;
        }

        // Tamper with the stored archive by stripping DataProtection-Keys and re-signing manifest + re-encrypting
        var rawEncrypted = s3.GetRawBytes("unhost-backups", objectKey);
        var plainZip = BackupArchiveCrypto.Decrypt(rawEncrypted, passphrase);
        byte[] strippedZip;
        using (var inStream = new MemoryStream(plainZip))
        using (var inZip = new ZipArchive(inStream, ZipArchiveMode.Read))
        using (var outStream = new MemoryStream())
        {
            using (var outZip = new ZipArchive(outStream, ZipArchiveMode.Create, leaveOpen: true))
            {
                var digests = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var entry in inZip.Entries)
                {
                    if (entry.FullName.StartsWith("DataProtection-Keys/", StringComparison.Ordinal) ||
                        entry.FullName == "manifest.json")
                    {
                        continue;
                    }

                    using var es = entry.Open();
                    using var ms = new MemoryStream();
                    await es.CopyToAsync(ms);
                    var bytes = ms.ToArray();
                    digests[entry.FullName] = Convert.ToHexStringLower(SHA256.HashData(bytes));
                    var outEntry = outZip.CreateEntry(entry.FullName);
                    await using var os = outEntry.Open();
                    await os.WriteAsync(bytes);
                }

                var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    FormatVersion = 1,
                    CreatedAtUtc = DateTimeOffset.UtcNow,
                    MigrationIds = Array.Empty<string>(),
                    HasDataProtectionKeys = false,
                    HasAgentCa = true,
                    Files = digests
                });
                var mEntry = outZip.CreateEntry("manifest.json");
                await using var mos = mEntry.Open();
                await mos.WriteAsync(manifestBytes);
            }
            strippedZip = outStream.ToArray();
        }

        s3.PutRawBytes("unhost-backups", objectKey, BackupArchiveCrypto.Encrypt(strippedZip, passphrase, BackupArchiveCrypto.MinIterations));

        using var targetFactory = new ApiFactory { S3BackupStorage = s3 };
        using var targetClient = targetFactory.NewClient();
        using var restore = await targetClient.PostAsJsonAsync("/api/backups/restore", new
        {
            bootstrapSecret = ApiFactory.BootstrapSecret,
            bucket = "unhost-backups",
            region = "us-east-1",
            endpointUrl = "http://127.0.0.1:9000",
            accessKeyId = "key",
            secretAccessKey = "secret",
            forcePathStyle = true,
            objectKey,
            passphrase
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, restore.StatusCode);
        Assert.Contains("DataProtection-Keys", await restore.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Restore_RejectsMismatchedDataProtectionKeyRingAndSupportsAuthenticatedInPlaceRestore()
    {
        var s3 = new InMemoryS3BackupStorage();
        const string passphrase = "keyring-check-passphrase-2026!";

        string locId;
        string objectKey;
        using (var sourceFactory = new ApiFactory { S3BackupStorage = s3 })
        using (var client = sourceFactory.NewClient())
        {
            await SignInAsync(client);
            using var locResp = await client.PostAsJsonAsync("/api/backups/locations", new
            {
                name = "Primary S3",
                bucket = "unhost-backups",
                region = "us-east-1",
                endpointUrl = "http://127.0.0.1:9000",
                accessKeyId = "key",
                secretAccessKey = "secret-value",
                forcePathStyle = true
            });
            locId = (await locResp.Content.ReadFromJsonAsync<BackupLocationResponse>(JsonOptions))!.Id;

            using var exportResp = await client.PostAsJsonAsync($"/api/backups/locations/{locId}/export", new { passphrase });
            Assert.Equal(HttpStatusCode.OK, exportResp.StatusCode);
            objectKey = (await exportResp.Content.ReadFromJsonAsync<ExportBackupResponse>(JsonOptions))!.ObjectKey;

            // Replace DataProtection-Keys in a copy of the archive with a DIFFERENT valid key ring XML
            var wrongKeyDir = Path.Combine(Path.GetTempPath(), "unhost-wrong-key", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(wrongKeyDir);
            try
            {
                var wrongProvider = DataProtectionProvider.Create(new DirectoryInfo(wrongKeyDir), cfg => cfg.SetApplicationName("UnHost"));
                _ = wrongProvider.CreateProtector("seed").Protect("trigger-key-creation");
                if (wrongProvider is IDisposable d) d.Dispose();

                var wrongKeyFile = Directory.EnumerateFiles(wrongKeyDir, "*.xml").Single();
                var wrongKeyBytes = await File.ReadAllBytesAsync(wrongKeyFile);
                var wrongKeyName = "DataProtection-Keys/" + Path.GetFileName(wrongKeyFile);

                var plainZip = BackupArchiveCrypto.Decrypt(s3.GetRawBytes("unhost-backups", objectKey), passphrase);
                byte[] swappedZip;
                using (var inStream = new MemoryStream(plainZip))
                using (var inZip = new ZipArchive(inStream, ZipArchiveMode.Read))
                using (var outStream = new MemoryStream())
                {
                    using (var outZip = new ZipArchive(outStream, ZipArchiveMode.Create, leaveOpen: true))
                    {
                        var digests = new Dictionary<string, string>(StringComparer.Ordinal);
                        foreach (var entry in inZip.Entries)
                        {
                            if (entry.FullName.StartsWith("DataProtection-Keys/", StringComparison.Ordinal) ||
                                entry.FullName == "manifest.json")
                                continue;

                            using var es = entry.Open();
                            using var ms = new MemoryStream();
                            await es.CopyToAsync(ms);
                            var bytes = ms.ToArray();
                            digests[entry.FullName] = Convert.ToHexStringLower(SHA256.HashData(bytes));
                            var outEntry = outZip.CreateEntry(entry.FullName);
                            await using var os = outEntry.Open();
                            await os.WriteAsync(bytes);
                        }

                        digests[wrongKeyName] = Convert.ToHexStringLower(SHA256.HashData(wrongKeyBytes));
                        var keyEntry = outZip.CreateEntry(wrongKeyName);
                        await using (var kos = keyEntry.Open())
                            await kos.WriteAsync(wrongKeyBytes);

                        var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(new
                        {
                            FormatVersion = 1,
                            CreatedAtUtc = DateTimeOffset.UtcNow,
                            MigrationIds = Array.Empty<string>(),
                            HasDataProtectionKeys = true,
                            HasAgentCa = true,
                            Files = digests
                        });
                        var mEntry = outZip.CreateEntry("manifest.json");
                        await using var mos = mEntry.Open();
                        await mos.WriteAsync(manifestBytes);
                    }
                    swappedZip = outStream.ToArray();
                }

                const string swappedKey = "unhost-backup-swapped-keys.uhbk";
                s3.PutRawBytes("unhost-backups", swappedKey, BackupArchiveCrypto.Encrypt(swappedZip, passphrase, BackupArchiveCrypto.MinIterations));

                // Authenticated in-place restore with mismatched keys fails with 422 before staging
                using var badInPlace = await client.PostAsJsonAsync($"/api/backups/locations/{locId}/restore", new
                {
                    objectKey = swappedKey,
                    passphrase
                });
                Assert.Equal(HttpStatusCode.UnprocessableEntity, badInPlace.StatusCode);
                Assert.Contains("cannot be decrypted", await badInPlace.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);

                // Authenticated in-place restore with valid backup succeeds (202 Accepted) and stages restore
                using var okInPlace = await client.PostAsJsonAsync($"/api/backups/locations/{locId}/restore", new
                {
                    objectKey,
                    passphrase
                });
                Assert.Equal(HttpStatusCode.Accepted, okInPlace.StatusCode);
                Assert.True(File.Exists(Path.Combine(sourceFactory.DataDirectory, ".pending-restore", "READY")));
            }
            finally
            {
                if (Directory.Exists(wrongKeyDir)) Directory.Delete(wrongKeyDir, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData("after-backup")]
    [InlineData("after-db")]
    [InlineData("after-keys")]
    [InlineData("after-pki")]
    [InlineData("after-commit")]
    public void BackupApplier_ResumesCleanlyAfterSimulatedCrashAtEveryPhase(string crashPhase)
    {
        var dir = Path.Combine(Path.GetTempPath(), "unhost-applier-crash", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            SeedLiveAndPendingState(dir, liveMarker: "old", stagedMarker: "new");

            // Simulate a sudden crash at the target phase by throwing a sentinel exception (mimicking SIGKILL/power loss).
            if (crashPhase is "after-backup" or "after-commit")
            {
                Assert.Throws<SimulatedCrashException>(() =>
                    ControlPlaneBackupApplier.ApplyPendingRestoreIfPresent(dir, phase =>
                    {
                        if (phase == crashPhase)
                            throw new SimulatedCrashException();
                    }));
            }
            else
            {
                // Phase B exceptions inside ApplyPendingRestoreIfPresent trigger rollback + quarantine.
                // To simulate a real SIGKILL (where catch does NOT run), run normally up to the phase and verify
                // both .pre-restore-backup/SAVED and .pending-restore/READY remain intact if we leave partial state.
                Directory.CreateDirectory(Path.Combine(dir, ControlPlaneBackupApplier.PreRestoreDirectoryName));
                File.Copy(Path.Combine(dir, "unhost.db"), Path.Combine(dir, ControlPlaneBackupApplier.PreRestoreDirectoryName, "unhost.db"));
                File.WriteAllText(Path.Combine(dir, ControlPlaneBackupApplier.PreRestoreDirectoryName, ControlPlaneBackupApplier.SavedMarkerFileName), "saved");
                File.WriteAllText(Path.Combine(dir, "unhost.db"), "partial-new");
            }

            // Second boot must succeed and leave clean restored state with no leftover temp/pending dirs.
            _ = ControlPlaneBackupApplier.ApplyPendingRestoreIfPresent(dir);

            Assert.Equal("new-db", File.ReadAllText(Path.Combine(dir, "unhost.db")));
            Assert.Equal("new-key", File.ReadAllText(Path.Combine(dir, "DataProtection-Keys", "key-new.xml")));
            Assert.Equal("new-ca", File.ReadAllText(Path.Combine(dir, "agent-pki", "ca.crt")));
            Assert.False(Directory.Exists(Path.Combine(dir, ControlPlaneBackupApplier.PendingDirectoryName)));
            Assert.False(Directory.Exists(Path.Combine(dir, ControlPlaneBackupApplier.PreRestoreDirectoryName)));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void BackupApplier_PhaseBFailureRollsBackAndQuarantinesWithoutCrashLooping()
    {
        var dir = Path.Combine(Path.GetTempPath(), "unhost-applier-fail", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            SeedLiveAndPendingState(dir, liveMarker: "old", stagedMarker: "new");

            var applied = ControlPlaneBackupApplier.ApplyPendingRestoreIfPresent(dir, phase =>
            {
                if (phase == "after-keys")
                    throw new IOException("Simulated disk full during apply.");
            });

            Assert.False(applied);
            // Live state must be completely rolled back to original values.
            Assert.Equal("old-db", File.ReadAllText(Path.Combine(dir, "unhost.db")));
            Assert.Equal("old-key", File.ReadAllText(Path.Combine(dir, "DataProtection-Keys", "key-old.xml")));
            Assert.Equal("old-ca", File.ReadAllText(Path.Combine(dir, "agent-pki", "ca.crt")));
            // READY must be gone and pending dir quarantined so next boot does not crash-loop.
            Assert.False(Directory.Exists(Path.Combine(dir, ControlPlaneBackupApplier.PendingDirectoryName)));
            var quarantinedDir = Assert.Single(Directory.EnumerateDirectories(dir, ".pending-restore.failed.*"));
            if (!OperatingSystem.IsWindows())
            {
                const UnixFileMode ownerDir = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
                const UnixFileMode ownerFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                Assert.Equal(ownerDir, File.GetUnixFileMode(quarantinedDir));
                Assert.Equal(ownerDir, File.GetUnixFileMode(Path.Combine(quarantinedDir, "agent-pki")));
                Assert.Equal(ownerFile, File.GetUnixFileMode(Path.Combine(quarantinedDir, "agent-pki", "ca.key")));
                Assert.Equal(ownerFile, File.GetUnixFileMode(Path.Combine(quarantinedDir, "ERROR.txt")));
            }
            Assert.False(ControlPlaneBackupApplier.ApplyPendingRestoreIfPresent(dir));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void BackupApplier_RollbackFailurePreservesBackupHaltsStartupAndResumesOnNextBoot()
    {
        var dir = Path.Combine(Path.GetTempPath(), "unhost-applier-rb-resume", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // An unrelated user directory matching *.old.* must never be touched by applier cleanup.
            var unrelatedDir = Path.Combine(dir, "custom.old.data");
            Directory.CreateDirectory(unrelatedDir);
            File.WriteAllText(Path.Combine(unrelatedDir, "keep.txt"), "keep-me");

            SeedLiveAndPendingState(dir, liveMarker: "old", stagedMarker: "new");

            // Fail during Phase B AND fail during rollback -> startup must halt (throw) and preserve .pre-restore-backup/ROLLBACK.
            Assert.Throws<IOException>(() =>
                ControlPlaneBackupApplier.ApplyPendingRestoreIfPresent(dir, phase =>
                {
                    if (phase == "after-keys")
                        throw new IOException("Simulated disk full during apply.");
                    if (phase == "before-rollback")
                        throw new IOException("Simulated disk still full during rollback.");
                }));

            Assert.True(File.Exists(Path.Combine(dir, ControlPlaneBackupApplier.PreRestoreDirectoryName, ControlPlaneBackupApplier.RollbackMarkerFileName)));
            if (!OperatingSystem.IsWindows())
            {
                const UnixFileMode ownerDir = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
                const UnixFileMode ownerFile = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                var preDir = Path.Combine(dir, ControlPlaneBackupApplier.PreRestoreDirectoryName);
                Assert.Equal(ownerDir, File.GetUnixFileMode(preDir));
                Assert.Equal(ownerDir, File.GetUnixFileMode(Path.Combine(preDir, "agent-pki")));
                Assert.Equal(ownerDir, File.GetUnixFileMode(Path.Combine(preDir, "DataProtection-Keys")));
                Assert.Equal(ownerFile, File.GetUnixFileMode(Path.Combine(preDir, "unhost.db")));
                Assert.Equal(ownerFile, File.GetUnixFileMode(Path.Combine(preDir, "agent-pki", "ca.key")));
                Assert.Equal(ownerFile, File.GetUnixFileMode(Path.Combine(preDir, ControlPlaneBackupApplier.RollbackMarkerFileName)));
            }
            Assert.True(Directory.Exists(unrelatedDir));
            Assert.Equal("keep-me", File.ReadAllText(Path.Combine(unrelatedDir, "keep.txt")));

            // On next boot (after disk space is freed), applier resumes rollback and restores all original files cleanly.
            var applied = ControlPlaneBackupApplier.ApplyPendingRestoreIfPresent(dir);
            Assert.False(applied);
            Assert.Equal("old-db", File.ReadAllText(Path.Combine(dir, "unhost.db")));
            Assert.Equal("old-key", File.ReadAllText(Path.Combine(dir, "DataProtection-Keys", "key-old.xml")));
            Assert.Equal("old-ca", File.ReadAllText(Path.Combine(dir, "agent-pki", "ca.crt")));
            Assert.False(Directory.Exists(Path.Combine(dir, ControlPlaneBackupApplier.PreRestoreDirectoryName)));
            Assert.True(File.Exists(Path.Combine(unrelatedDir, "keep.txt")));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void BackupApplier_PreservesRollbackJournalIfReadyCannotBeRemovedOrQuarantined()
    {
        if (OperatingSystem.IsWindows())
            return;

        var dir = Path.Combine(Path.GetTempPath(), "unhost-applier-ro-ready", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var pendingDir = Path.Combine(dir, ControlPlaneBackupApplier.PendingDirectoryName);
        var preRestoreDir = Path.Combine(dir, ControlPlaneBackupApplier.PreRestoreDirectoryName);
        var rollbackMarker = Path.Combine(preRestoreDir, ControlPlaneBackupApplier.RollbackMarkerFileName);
        try
        {
            SeedLiveAndPendingState(dir, liveMarker: "old", stagedMarker: "new");

            // Simulate a failed restore with ROLLBACK marker already persisted and an unwritable parent+pending
            // so neither File.Delete(READY) nor Directory.Move(.pending-restore) can succeed.
            Directory.CreateDirectory(preRestoreDir);
            File.Copy(Path.Combine(dir, "unhost.db"), Path.Combine(preRestoreDir, "unhost.db"));
            Directory.CreateDirectory(Path.Combine(preRestoreDir, "DataProtection-Keys"));
            File.Copy(Path.Combine(dir, "DataProtection-Keys", "key-old.xml"), Path.Combine(preRestoreDir, "DataProtection-Keys", "key-old.xml"));
            Directory.CreateDirectory(Path.Combine(preRestoreDir, "agent-pki"));
            File.Copy(Path.Combine(dir, "agent-pki", "ca.crt"), Path.Combine(preRestoreDir, "agent-pki", "ca.crt"));
            File.Copy(Path.Combine(dir, "agent-pki", "ca.key"), Path.Combine(preRestoreDir, "agent-pki", "ca.key"));
            File.WriteAllText(Path.Combine(preRestoreDir, ControlPlaneBackupApplier.SavedMarkerFileName), "saved");
            File.WriteAllText(rollbackMarker, "simulated failure");

            // Strip execute/traverse (+x) permission from .pending-restore (making File.Exists(READY) return false!)
            // and write permission from dataDirectory so neither delete nor quarantine can succeed.
            Assert.Throws<IOException>(() =>
                ControlPlaneBackupApplier.ApplyPendingRestoreIfPresent(dir, phase =>
                {
                    if (phase == "after-rollback" && !OperatingSystem.IsWindows())
                    {
                        File.SetUnixFileMode(pendingDir, UnixFileMode.None);
                        File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
                    }
                }));

            // Restore permissions to inspect and verify ROLLBACK stayed intact so the rejected READY cannot re-apply.
            File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.SetUnixFileMode(pendingDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            Assert.True(File.Exists(rollbackMarker));
            Assert.True(File.Exists(Path.Combine(pendingDir, ControlPlaneBackupApplier.ReadyMarkerFileName)));

            // Once permissions are writable again, next startup completes rollback and quarantines .pending-restore cleanly.
            Assert.False(ControlPlaneBackupApplier.ApplyPendingRestoreIfPresent(dir));
            Assert.False(Directory.Exists(preRestoreDir));
            Assert.False(Directory.Exists(pendingDir));
            Assert.Equal("old-db", File.ReadAllText(Path.Combine(dir, "unhost.db")));
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                try { File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); } catch { }
                if (Directory.Exists(pendingDir))
                {
                    try { File.SetUnixFileMode(pendingDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); } catch { }
                }
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task RemoteClusterEndpoint_LocalToRemoteHandoverFailsClosedAndAllowsConfirmedAbsent()
    {
        const string swarmId = "swarm-handover-endpoint";
        const string clusterId = "cluster-handover-1";

        // Case 1: Local Docker engine IS an active manager of the same Swarm -> 409 Conflict.
        await using (var sameSwarmEngine = await ProbeDockerEngine.StartAsync(localSwarmId: swarmId, failProbe: false))
        {
            var status = await InvokeRemoteClusterHandoverAsync(sameSwarmEngine.SocketPath, clusterId, swarmId);
            Assert.Equal(HttpStatusCode.Conflict, status);
        }

        // Case 2: Local Docker socket exists, but daemon returns 500 (indeterminate probe) -> fail closed with 409 Conflict.
        await using (var failingEngine = await ProbeDockerEngine.StartAsync(localSwarmId: null, failProbe: true))
        {
            var status = await InvokeRemoteClusterHandoverAsync(failingEngine.SocketPath, clusterId, swarmId);
            Assert.Equal(HttpStatusCode.Conflict, status);
        }

        // Case 3: Local Docker engine reports locked/pending Swarm state (indeterminate) -> fail closed with 409 Conflict.
        await using (var lockedEngine = await ProbeDockerEngine.StartAsync(localSwarmId: null, failProbe: false, localNodeState: "locked"))
        {
            var status = await InvokeRemoteClusterHandoverAsync(lockedEngine.SocketPath, clusterId, swarmId);
            Assert.Equal(HttpStatusCode.Conflict, status);
        }

        // Case 4: Local Docker engine is definitively standalone (inactive) -> handover succeeds (200 OK).
        await using (var standaloneEngine = await ProbeDockerEngine.StartAsync(localSwarmId: null, failProbe: false))
        {
            var status = await InvokeRemoteClusterHandoverAsync(standaloneEngine.SocketPath, clusterId, swarmId);
            Assert.Equal(HttpStatusCode.OK, status);
        }
    }

    private static async Task<HttpStatusCode> InvokeRemoteClusterHandoverAsync(
        string dockerSocketPath, string clusterId, string swarmId)
    {
        using var factory = new ApiFactory { DockerSocketPath = dockerSocketPath };
        using var client = factory.NewClient();
        await SignInAsync(client);

        using (var scope = factory.Services.CreateScope())
        {
            var localStore = scope.ServiceProvider.GetRequiredService<ILocalSwarmStore>();
            Assert.True(await localStore.RegisterAsync(swarmId, CancellationToken.None));

            var enrollmentStore = scope.ServiceProvider.GetRequiredService<IAgentEnrollmentStore>();
            await enrollmentStore.RecordEnrollmentAsync(
                clusterId, "remote-mgr", "0.1.0", "SERIAL-HANDOVER", DateTimeOffset.UtcNow.AddDays(30));
        }

        var registry = factory.Services.GetRequiredService<AgentSessionRegistry>();
        var writer = new FakeClusterStatusWriter(swarmId);
        using var session = registry.Register(clusterId, writer);
        writer.Attach(session);

        using var response = await client.GetAsync($"/api/agents/{clusterId}/cluster");
        return response.StatusCode;
    }

    private static void SeedLiveAndPendingState(string dir, string liveMarker, string stagedMarker)
    {
        File.WriteAllText(Path.Combine(dir, "unhost.db"), $"{liveMarker}-db");
        Directory.CreateDirectory(Path.Combine(dir, "DataProtection-Keys"));
        File.WriteAllText(Path.Combine(dir, "DataProtection-Keys", $"key-{liveMarker}.xml"), $"{liveMarker}-key");
        Directory.CreateDirectory(Path.Combine(dir, "agent-pki"));
        File.WriteAllText(Path.Combine(dir, "agent-pki", "ca.crt"), $"{liveMarker}-ca");
        File.WriteAllText(Path.Combine(dir, "agent-pki", "ca.key"), $"{liveMarker}-key");

        var pending = Path.Combine(dir, ControlPlaneBackupApplier.PendingDirectoryName);
        Directory.CreateDirectory(pending);
        File.WriteAllText(Path.Combine(pending, "unhost.db"), $"{stagedMarker}-db");
        Directory.CreateDirectory(Path.Combine(pending, "DataProtection-Keys"));
        File.WriteAllText(Path.Combine(pending, "DataProtection-Keys", $"key-{stagedMarker}.xml"), $"{stagedMarker}-key");
        Directory.CreateDirectory(Path.Combine(pending, "agent-pki"));
        File.WriteAllText(Path.Combine(pending, "agent-pki", "ca.crt"), $"{stagedMarker}-ca");
        File.WriteAllText(Path.Combine(pending, "agent-pki", "ca.key"), $"{stagedMarker}-key");
        File.WriteAllText(Path.Combine(pending, ControlPlaneBackupApplier.ReadyMarkerFileName), DateTimeOffset.UtcNow.ToString("O"));
    }

    private sealed class SimulatedCrashException : Exception;

    private sealed class FakeClusterStatusWriter(string swarmId) : IServerStreamWriter<ControlMessage>
    {
        private AgentSession? _session;
        public WriteOptions? WriteOptions { get; set; }
        public void Attach(AgentSession session) => _session = session;

        public Task WriteAsync(ControlMessage message)
        {
            if (message.PayloadCase == ControlMessage.PayloadOneofCase.GetClusterStatus && _session is not null)
            {
                _session.TryCompleteResponse(new AgentMessage
                {
                    RequestId = message.RequestId,
                    ClusterStatus = new GetClusterStatusResponse
                    {
                        State = "manager",
                        ServerVersion = "28.5.0",
                        SwarmId = swarmId,
                        HasIngressStatus = true,
                        IngressReady = true
                    }
                });
            }

            return Task.CompletedTask;
        }
    }

    private sealed class ProbeDockerEngine : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly string _dir;
        public string SocketPath { get; }

        private ProbeDockerEngine(WebApplication app, string dir, string socketPath)
        {
            _app = app;
            _dir = dir;
            SocketPath = socketPath;
        }

        public static async Task<ProbeDockerEngine> StartAsync(string? localSwarmId, bool failProbe, string? localNodeState = null)
        {
            var dir = Path.Combine(Path.GetTempPath(), "unhost-probe-docker", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            var socketPath = Path.Combine(dir, "docker.sock");

            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.ConfigureKestrel(k => k.ListenUnixSocket(socketPath));
            builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.PropertyNamingPolicy = null);
            var app = builder.Build();

            app.MapGet("/version", () => failProbe
                ? Results.StatusCode(StatusCodes.Status500InternalServerError)
                : Results.Json(new { ApiVersion = "1.47", MinAPIVersion = "1.42" }));
            app.MapGet("/v1.47/info", () => failProbe
                ? Results.StatusCode(StatusCodes.Status500InternalServerError)
                : Results.Json(new
                {
                    ServerVersion = "28.5.0",
                    Swarm = localSwarmId is null
                        ? new { LocalNodeState = localNodeState ?? "inactive", ControlAvailable = false, NodeID = "" }
                        : new { LocalNodeState = localNodeState ?? "active", ControlAvailable = true, NodeID = "node-1" }
                }));
            app.MapGet("/v1.47/swarm", () => localSwarmId is null
                ? Results.StatusCode(StatusCodes.Status503ServiceUnavailable)
                : Results.Json(new { ID = localSwarmId }));

            await app.StartAsync();
            return new ProbeDockerEngine(app, dir, socketPath);
        }

        public async ValueTask DisposeAsync()
        {
            await _app.DisposeAsync();
            if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
        }
    }

    private static async Task SignInAsync(
        HttpClient client,
        string email = "operator@example.com",
        string password = "CorrectHorseBatteryStaple1!")
    {
        using var setup = await client.PostAsJsonAsync("/api/auth/setup", new
        {
            email,
            password,
            bootstrapSecret = ApiFactory.BootstrapSecret
        });
        Assert.Equal(HttpStatusCode.Created, setup.StatusCode);

        using var login = await client.PostAsJsonAsync("/api/auth/login", new { email, password });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
    }

    private sealed class RecordingRegistryValidator : IRegistryValidator
    {
        public (string Server, string User, string Secret)? LastCall { get; private set; }

        public Task<RegistryValidationOutcome> ValidateAsync(
            string serverAddress, string username, string secret, CancellationToken cancellationToken)
        {
            LastCall = (serverAddress, username, secret);
            return Task.FromResult(new RegistryValidationOutcome(true, $"Verified credentials for '{serverAddress}'."));
        }
    }

    private sealed class InMemoryS3BackupStorage : IS3BackupStorage
    {
        private readonly ConcurrentDictionary<(string Bucket, string Key), (byte[] Data, DateTimeOffset Modified)> _objects = new();

        public int TestCalls { get; private set; }
        public S3ConnectionSettings? LastTestedSettings { get; private set; }
        public S3OperationException? Failure { get; set; }

        public byte[] GetRawBytes(string bucket, string key) => _objects[(bucket, key)].Data;

        public void PutRawBytes(string bucket, string key, byte[] data) =>
            _objects[(bucket, key)] = (data, DateTimeOffset.UtcNow);

        public Task<S3ConnectionTestResult> TestConnectionAsync(
            S3ConnectionSettings settings, bool requireWrite, CancellationToken cancellationToken)
        {
            TestCalls++;
            LastTestedSettings = settings;
            if (Failure is not null)
                throw Failure;
            return Task.FromResult(new S3ConnectionTestResult(true, $"Connected to S3 bucket '{settings.Bucket}'."));
        }

        public async Task UploadAsync(
            S3ConnectionSettings settings, string objectKey, Stream content, CancellationToken cancellationToken)
        {
            if (Failure is not null)
                throw Failure;
            using var ms = new MemoryStream();
            await content.CopyToAsync(ms, cancellationToken);
            _objects[(settings.Bucket, objectKey)] = (ms.ToArray(), DateTimeOffset.UtcNow);
        }

        public Task<IReadOnlyList<S3BackupObject>> ListBackupsAsync(
            S3ConnectionSettings settings, CancellationToken cancellationToken)
        {
            if (Failure is not null)
                throw Failure;
            var results = new List<S3BackupObject>();
            foreach (var ((bucket, key), (data, modified)) in _objects)
            {
                if (!string.Equals(bucket, settings.Bucket, StringComparison.Ordinal))
                    continue;
                var fileName = S3Validation.ExtractBackupFileName(settings.Prefix, key);
                if (fileName is null)
                    continue;
                results.Add(new S3BackupObject(key, fileName, data.LongLength, modified));
            }

            return Task.FromResult<IReadOnlyList<S3BackupObject>>(
                results.OrderByDescending(x => x.LastModifiedUtc).ToArray());
        }

        public async Task DownloadToStreamAsync(
            S3ConnectionSettings settings, string objectKey, Stream destination, long maxBytes, CancellationToken cancellationToken)
        {
            if (Failure is not null)
                throw Failure;
            if (!_objects.TryGetValue((settings.Bucket, objectKey), out var entry))
                throw new S3OperationException(404, $"Object '{objectKey}' was not found.");
            if (entry.Data.LongLength > maxBytes)
                throw new S3OperationException(422, "Object exceeds max allowed bytes.");
            await destination.WriteAsync(entry.Data, cancellationToken);
        }
    }
}
