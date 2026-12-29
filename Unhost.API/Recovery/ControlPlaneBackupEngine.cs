using System.IO.Compression;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Unhost.API.Agents;
using Unhost.Application;
using Unhost.Database;
using Unhost.Git;
using Unhost.S3;

namespace Unhost.API.Recovery;

internal sealed class ControlPlaneBackupEngine(
    string dataDirectory,
    ApplicationMutationGate mutationGate,
    AgentCertificateAuthority? agentCa = null) : IControlPlaneBackupArchive, IDisposable
{
    private const int CurrentFormatVersion = 1;
    public const long MaxUncompressedBytes = BackupLocations.MaxBackupArchiveBytes; // 256 MiB
    public const long MaxEncryptedBytes = BackupLocations.MaxBackupArchiveBytes;    // 256 MiB
    public const int MaxArchiveEntries = 512;
    private const string ManifestFileName = "manifest.json";

    private static readonly HashSet<string> AllowedPkiFiles = new(StringComparer.Ordinal)
    {
        AgentCertificateAuthority.ActiveCaCertFileName,
        AgentCertificateAuthority.ActiveCaKeyFileName,
        AgentCertificateAuthority.NextCaCertFileName,
        AgentCertificateAuthority.NextCaKeyFileName,
        AgentCertificateAuthority.PreviousCaCertFileName,
        AgentCertificateAuthority.ServerBundleFileName,
        AgentCertificateAuthority.ServerSansFileName
    };

    private readonly string _dataDirectory = Path.GetFullPath(dataDirectory);
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<CreatedBackupArchive> CreateEncryptedArchiveAsync(
        string passphrase,
        CancellationToken cancellationToken)
    {
        BackupArchiveCrypto.ValidatePassphrase(passphrase);

        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await Task.Run(() => CreateEncryptedArchiveCore(passphrase, cancellationToken), cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<StagedBackupRestore> StageEncryptedArchiveAsync(
        byte[] encryptedArchive,
        string passphrase,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task<bool>>? preCommitCheck = null)
    {
        if (string.IsNullOrEmpty(passphrase) || passphrase.Length > BackupArchiveCrypto.MaxPassphraseLength)
            throw new ApplicationProblem(400, "Enter the backup passphrase.");

        if (encryptedArchive.LongLength > MaxEncryptedBytes)
            throw new ApplicationProblem(422, $"Backup archive exceeds the maximum allowed size of {MaxEncryptedBytes} bytes.");

        await _gate.WaitAsync(cancellationToken);
        try
        {
            return await StageEncryptedArchiveCoreAsync(encryptedArchive, passphrase, preCommitCheck, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private CreatedBackupArchive CreateEncryptedArchiveCore(string passphrase, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var sourceDbPath = Path.Combine(_dataDirectory, "unhost.db");
        if (!File.Exists(sourceDbPath))
            throw new ApplicationProblem(500, "The control-plane database file was not found.");

        var workDir = Path.Combine(Path.GetTempPath(), "unhost-backup-create-" + Guid.NewGuid().ToString("N"));
        ControlPlaneBackupApplier.CreateRestrictedDirectory(workDir);

        try
        {
            var snapshotDbPath = Path.Combine(workDir, "unhost.db");
            using (ControlPlaneBackupApplier.OpenRestrictedWriteStream(snapshotDbPath)) { }

            var pkiDir = Path.Combine(_dataDirectory, "agent-pki");
            var stagedPkiDir = Path.Combine(workDir, "agent-pki");
            ControlPlaneBackupApplier.CreateRestrictedDirectory(stagedPkiDir);

            // Coordinate SQLite and agent-pki snapshots under AgentPkiGate so a backup never spans
            // a live CA promotion/retirement or client certificate activation/renewal boundary.
            mutationGate.AgentPkiGate.Wait(cancellationToken);
            try
            {
                SnapshotSqliteDatabase(sourceDbPath, snapshotDbPath);
                if (agentCa is not null)
                {
                    agentCa.CopyPkiSnapshotTo(stagedPkiDir);
                }
                else
                {
                    foreach (var pkiFileName in AllowedPkiFiles.OrderBy(x => x, StringComparer.Ordinal))
                    {
                        var src = Path.Combine(pkiDir, pkiFileName);
                        if (File.Exists(src))
                        {
                            ControlPlaneBackupApplier.CopyFileDurable(src, Path.Combine(stagedPkiDir, pkiFileName));
                        }
                    }
                }
            }
            finally
            {
                mutationGate.AgentPkiGate.Release();
            }

            ControlPlaneBackupApplier.RestrictFileMode(snapshotDbPath);
            var (migrationIds, requiresDataProtectionKeys) = ValidateSnapshotDatabase(snapshotDbPath, requireOperator: false);

            var filesToArchive = new SortedDictionary<string, string>(StringComparer.Ordinal)
            {
                ["unhost.db"] = snapshotDbPath
            };

            var keysDir = Path.Combine(_dataDirectory, "DataProtection-Keys");
            var stagedKeysCopy = Path.Combine(workDir, "DataProtection-Keys");
            var keyCount = 0;
            if (Directory.Exists(keysDir))
            {
                ControlPlaneBackupApplier.CreateRestrictedDirectory(stagedKeysCopy);
                foreach (var keyFile in Directory.EnumerateFiles(keysDir, "*.xml").OrderBy(Path.GetFileName, StringComparer.Ordinal))
                {
                    var name = Path.GetFileName(keyFile);
                    if (string.IsNullOrWhiteSpace(name))
                        continue;
                    var copiedKey = Path.Combine(stagedKeysCopy, name);
                    ControlPlaneBackupApplier.CopyFileDurable(keyFile, copiedKey);
                    filesToArchive[$"DataProtection-Keys/{name}"] = copiedKey;
                    keyCount++;
                }
            }

            if (requiresDataProtectionKeys)
            {
                if (keyCount == 0)
                {
                    throw new ApplicationProblem(500,
                        "Credential encryption keys (DataProtection-Keys) were not found in the control-plane data directory. Cannot create a recoverable backup.");
                }

                ValidateArchivedCredentialsDecryptable(snapshotDbPath, stagedKeysCopy);
            }

            var caCertPath = Path.Combine(stagedPkiDir, AgentCertificateAuthority.ActiveCaCertFileName);
            var caKeyPath = Path.Combine(stagedPkiDir, AgentCertificateAuthority.ActiveCaKeyFileName);
            if (!File.Exists(caCertPath) || !File.Exists(caKeyPath))
            {
                throw new ApplicationProblem(500,
                    "Agent mTLS CA files (agent-pki/ca.crt and agent-pki/ca.key) were not found in the control-plane data directory.");
            }

            foreach (var pkiFileName in AllowedPkiFiles.OrderBy(x => x, StringComparer.Ordinal))
            {
                var pkiFilePath = Path.Combine(stagedPkiDir, pkiFileName);
                if (File.Exists(pkiFilePath))
                {
                    filesToArchive[$"agent-pki/{pkiFileName}"] = pkiFilePath;
                }
            }

            // Enforce the exact same entry count and uncompressed size caps as restore so we never upload an unrestorable backup.
            if (filesToArchive.Count + 1 > MaxArchiveEntries)
            {
                throw new ApplicationProblem(422,
                    $"Backup exceeds the maximum allowed entry count ({MaxArchiveEntries}).");
            }

            long totalUncompressedBytes = 0;
            foreach (var diskPath in filesToArchive.Values)
            {
                totalUncompressedBytes += new FileInfo(diskPath).Length;
                if (totalUncompressedBytes > MaxUncompressedBytes)
                {
                    throw new ApplicationProblem(422,
                        $"Control-plane state exceeds the maximum supported backup size of {MaxUncompressedBytes / (1024 * 1024)} MiB.");
                }
            }

            var createdAtUtc = DateTimeOffset.UtcNow;
            var fileDigests = new Dictionary<string, string>(StringComparer.Ordinal);

            using var zipBuffer = new MemoryStream();
            using (var zip = new ZipArchive(zipBuffer, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var (archivePath, diskPath) in filesToArchive)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var bytes = File.ReadAllBytes(diskPath);
                    fileDigests[archivePath] = Convert.ToHexStringLower(SHA256.HashData(bytes));

                    var entry = zip.CreateEntry(archivePath, CompressionLevel.Optimal);
                    using var entryStream = entry.Open();
                    entryStream.Write(bytes, 0, bytes.Length);
                }

                var manifest = new ControlPlaneBackupManifest(
                    FormatVersion: CurrentFormatVersion,
                    CreatedAtUtc: createdAtUtc,
                    MigrationIds: migrationIds,
                    HasDataProtectionKeys: keyCount > 0,
                    HasAgentCa: true,
                    Files: fileDigests);

                var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(
                    manifest,
                    BackupManifestJsonContext.Default.ControlPlaneBackupManifest);

                if (totalUncompressedBytes + manifestBytes.LongLength > MaxUncompressedBytes)
                {
                    throw new ApplicationProblem(422,
                        $"Control-plane state exceeds the maximum supported backup size of {MaxUncompressedBytes / (1024 * 1024)} MiB.");
                }

                var manifestEntry = zip.CreateEntry(ManifestFileName, CompressionLevel.Optimal);
                using var manifestStream = manifestEntry.Open();
                manifestStream.Write(manifestBytes, 0, manifestBytes.Length);
            }

            var encryptedBytes = BackupArchiveCrypto.Encrypt(zipBuffer.ToArray(), passphrase);
            if (encryptedBytes.LongLength > MaxEncryptedBytes)
            {
                throw new ApplicationProblem(422,
                    $"Encrypted backup archive exceeds the maximum supported size of {MaxEncryptedBytes / (1024 * 1024)} MiB.");
            }

            var uniqueSuffix = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
            var suggestedFileName = $"unhost-backup-{createdAtUtc:yyyyMMdd-HHmmss}Z-{uniqueSuffix}{S3Validation.BackupFileExtension}";
            return new CreatedBackupArchive(encryptedBytes, createdAtUtc, suggestedFileName);
        }
        finally
        {
            TryDeleteDirectory(workDir);
        }
    }

    private async Task<StagedBackupRestore> StageEncryptedArchiveCoreAsync(
        byte[] encryptedArchive,
        string passphrase,
        Func<CancellationToken, Task<bool>>? preCommitCheck,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var pendingDir = Path.Combine(_dataDirectory, ControlPlaneBackupApplier.PendingDirectoryName);
        var readyMarker = Path.Combine(pendingDir, ControlPlaneBackupApplier.ReadyMarkerFileName);
        if (File.Exists(readyMarker))
        {
            throw new ApplicationProblem(409,
                "A backup restore is already staged and waiting for UnHost to restart.");
        }

        var stagingTempDir = Path.Combine(_dataDirectory, ".pending-restore.tmp." + Guid.NewGuid().ToString("N"));
        ControlPlaneBackupApplier.CreateRestrictedDirectory(stagingTempDir);

        try
        {
            var manifest = await Task.Run(
                () => DecryptExtractAndValidateArchive(encryptedArchive, passphrase, stagingTempDir, cancellationToken),
                cancellationToken);

            await mutationGate.SetupRestoreGate.WaitAsync(cancellationToken);
            try
            {
                if (preCommitCheck is not null && !await preCommitCheck(cancellationToken))
                {
                    throw new ApplicationProblem(403,
                        "Control-plane setup was already completed. First-run restore is no longer permitted.");
                }

                if (File.Exists(readyMarker))
                {
                    throw new ApplicationProblem(409,
                        "A backup restore is already staged and waiting for UnHost to restart.");
                }

                if (Directory.Exists(pendingDir))
                    Directory.Delete(pendingDir, recursive: true);

                Directory.Move(stagingTempDir, pendingDir);
                ControlPlaneBackupApplier.SyncDirectory(_dataDirectory);
                ControlPlaneBackupApplier.WriteTextDurable(readyMarker, manifest.CreatedAtUtc.ToString("O"));
            }
            finally
            {
                mutationGate.SetupRestoreGate.Release();
            }

            return new StagedBackupRestore(manifest.CreatedAtUtc);
        }
        catch (InvalidDataException ex)
        {
            TryDeleteDirectory(stagingTempDir);
            throw new ApplicationProblem(422, $"Backup archive is corrupted: {ex.Message}");
        }
        catch (JsonException ex)
        {
            TryDeleteDirectory(stagingTempDir);
            throw new ApplicationProblem(422, $"Backup manifest is invalid: {ex.Message}");
        }
        catch
        {
            TryDeleteDirectory(stagingTempDir);
            throw;
        }
    }

    private static ControlPlaneBackupManifest DecryptExtractAndValidateArchive(
        byte[] encryptedArchive,
        string passphrase,
        string stagingTempDir,
        CancellationToken cancellationToken)
    {
        var zipBytes = BackupArchiveCrypto.Decrypt(encryptedArchive, passphrase);

        ControlPlaneBackupManifest? manifest = null;
        var extractedDigests = new Dictionary<string, string>(StringComparer.Ordinal);
        long totalExtractedBytes = 0;
        var entryCount = 0;

        using (var zipStream = new MemoryStream(zipBytes, writable: false))
        using (var zip = new ZipArchive(zipStream, ZipArchiveMode.Read))
        {
            foreach (var entry in zip.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                entryCount++;
                if (entryCount > MaxArchiveEntries)
                    throw new ApplicationProblem(422, "Backup archive contains too many entries.");

                var entryName = entry.FullName;
                if (string.IsNullOrEmpty(entryName) || entryName.EndsWith('/'))
                    continue;

                if (!IsAllowedArchiveEntry(entryName))
                {
                    throw new ApplicationProblem(422,
                        $"Backup archive contains an unexpected or unsafe entry '{entryName}'.");
                }

                using var entryData = new MemoryStream();
                using (var rawStream = entry.Open())
                {
                    var buffer = new byte[81920];
                    int read;
                    while ((read = rawStream.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        totalExtractedBytes += read;
                        if (totalExtractedBytes > MaxUncompressedBytes)
                            throw new ApplicationProblem(422, "Backup archive exceeds the maximum allowed uncompressed size.");
                        entryData.Write(buffer, 0, read);
                    }
                }

                var bytes = entryData.ToArray();
                if (string.Equals(entryName, ManifestFileName, StringComparison.Ordinal))
                {
                    if (manifest is not null)
                        throw new ApplicationProblem(422, "Backup archive contains duplicate manifest entries.");

                    manifest = JsonSerializer.Deserialize(
                        bytes,
                        BackupManifestJsonContext.Default.ControlPlaneBackupManifest);
                    continue;
                }

                if (!extractedDigests.TryAdd(entryName, Convert.ToHexStringLower(SHA256.HashData(bytes))))
                    throw new ApplicationProblem(422, $"Backup archive contains duplicate entry '{entryName}'.");

                var destinationPath = Path.Combine(stagingTempDir, entryName.Replace('/', Path.DirectorySeparatorChar));
                var destinationDir = Path.GetDirectoryName(destinationPath)!;
                ControlPlaneBackupApplier.CreateRestrictedDirectory(destinationDir);
                using (var fs = ControlPlaneBackupApplier.OpenRestrictedWriteStream(destinationPath))
                {
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush(flushToDisk: true);
                }
                ControlPlaneBackupApplier.SyncDirectory(destinationDir);
            }
        }

        if (manifest is null)
            throw new ApplicationProblem(422, "Backup archive is missing manifest.json.");

        if (manifest.FormatVersion != CurrentFormatVersion)
        {
            throw new ApplicationProblem(422,
                $"Unsupported backup manifest version {manifest.FormatVersion}. Upgrade UnHost before restoring this backup.");
        }

        if (manifest.Files is null || manifest.Files.Count == 0)
            throw new ApplicationProblem(422, "Backup manifest does not list any files.");

        if (manifest.Files.Count != extractedDigests.Count)
            throw new ApplicationProblem(422, "Backup archive contents do not match the manifest.");

        foreach (var (path, expectedHash) in manifest.Files)
        {
            if (!extractedDigests.TryGetValue(path, out var actualHash) ||
                !string.Equals(actualHash, expectedHash, StringComparison.OrdinalIgnoreCase))
            {
                throw new ApplicationProblem(422, $"Backup integrity verification failed for '{path}'.");
            }
        }

        var stagedDbPath = Path.Combine(stagingTempDir, "unhost.db");
        if (!File.Exists(stagedDbPath))
            throw new ApplicationProblem(422, "Backup archive is missing unhost.db.");

        var (migrationIds, requiresKeys) = ValidateSnapshotDatabase(stagedDbPath, requireOperator: true);

        var expectedMigrations = SqliteMigrations.GetExpectedMigrationIds();
        if (migrationIds.Length == 0 ||
            migrationIds.Length > expectedMigrations.Length ||
            !migrationIds.SequenceEqual(expectedMigrations.Take(migrationIds.Length), StringComparer.Ordinal))
        {
            throw new ApplicationProblem(422,
                "This backup was created by a newer or incompatible version of UnHost and cannot be restored into this installation.");
        }

        var stagedKeysDir = Path.Combine(stagingTempDir, "DataProtection-Keys");
        var stagedKeyCount = Directory.Exists(stagedKeysDir)
            ? Directory.EnumerateFiles(stagedKeysDir, "*.xml").Count()
            : 0;
        if (requiresKeys)
        {
            if (stagedKeyCount == 0)
            {
                throw new ApplicationProblem(422,
                    "This backup contains encrypted credentials but is missing DataProtection-Keys.");
            }

            ValidateArchivedCredentialsDecryptable(stagedDbPath, stagedKeysDir);
        }

        ValidateStagedPki(Path.Combine(stagingTempDir, "agent-pki"));
        return manifest;
    }

    private static void ValidateArchivedCredentialsDecryptable(string dbPath, string keysDirectory)
    {
        var dpProvider = DataProtectionProvider.Create(new DirectoryInfo(keysDirectory), configuration =>
        {
            configuration.SetApplicationName("UnHost");
            configuration.DisableAutomaticKeyGeneration();
        });

        try
        {
            var registryProtector = new DataProtectionRegistrySecretProtector(dpProvider);
            var backupProtector = new DataProtectionBackupSecretProtector(dpProvider);
            var gitProtector = new DataProtectionGitSecretProtector(dpProvider);

            var connStr = new SqliteConnectionStringBuilder
            {
                DataSource = dbPath,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ToString();

            using var connection = new SqliteConnection(connStr);
            connection.Open();

            if (TableExists(connection, "RegistryCredentials"))
            {
                using var cmd = connection.CreateCommand();
                cmd.CommandText = "SELECT Id, Name, ServerAddress, EncryptedSecret FROM RegistryCredentials";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var id = reader.GetString(0);
                    var name = reader.GetString(1);
                    var serverAddress = reader.GetString(2);
                    var encrypted = reader.GetString(3);
                    try
                    {
                        _ = registryProtector.Unprotect(encrypted, id, serverAddress);
                    }
                    catch (CryptographicException ex)
                    {
                        throw new ApplicationProblem(422,
                            $"Stored secret for registry credential '{name}' cannot be decrypted with the archived DataProtection-Keys: {ex.Message}");
                    }
                }
            }

            if (TableExists(connection, "BackupLocations"))
            {
                using var cmd = connection.CreateCommand();
                cmd.CommandText = "SELECT Id, Name, Bucket, EndpointUrl, EncryptedSecretAccessKey FROM BackupLocations";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var id = reader.GetString(0);
                    var name = reader.GetString(1);
                    var bucket = reader.GetString(2);
                    var endpointUrl = reader.IsDBNull(3) ? null : reader.GetString(3);
                    var encrypted = reader.GetString(4);
                    try
                    {
                        _ = backupProtector.Unprotect(encrypted, id, bucket, endpointUrl);
                    }
                    catch (CryptographicException ex)
                    {
                        throw new ApplicationProblem(422,
                            $"Stored secret for backup location '{name}' cannot be decrypted with the archived DataProtection-Keys: {ex.Message}");
                    }
                }
            }

            if (TableExists(connection, "ApplicationGitSources"))
            {
                using var cmd = connection.CreateCommand();
                cmd.CommandText = "SELECT SwarmId, ApplicationName, RepositoryUrl, EncryptedGitSecret FROM ApplicationGitSources WHERE EncryptedGitSecret IS NOT NULL AND EncryptedGitSecret <> ''";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var swarmId = reader.GetString(0);
                    var appName = reader.GetString(1);
                    var repoUrl = reader.GetString(2);
                    var encrypted = reader.GetString(3);
                    var origin = GitBuildValidation.ExtractOriginOrFallback(repoUrl);
                    try
                    {
                        _ = gitProtector.Unprotect(encrypted, swarmId, appName, origin);
                    }
                    catch (CryptographicException ex)
                    {
                        throw new ApplicationProblem(422,
                            $"Stored Git secret for application '{appName}' cannot be decrypted with the archived DataProtection-Keys: {ex.Message}");
                    }
                }
            }
        }
        finally
        {
            if (dpProvider is IDisposable disposable)
                disposable.Dispose();
        }
    }

    private static void SnapshotSqliteDatabase(string sourcePath, string destinationPath)
    {
        var sourceConnStr = new SqliteConnectionStringBuilder
        {
            DataSource = sourcePath,
            Pooling = false,
            DefaultTimeout = 15
        }.ToString();

        var destConnStr = new SqliteConnectionStringBuilder
        {
            DataSource = destinationPath,
            Pooling = false
        }.ToString();

        using var source = new SqliteConnection(sourceConnStr);
        using var destination = new SqliteConnection(destConnStr);
        source.Open();
        destination.Open();
        source.BackupDatabase(destination);
    }

    private static (string[] MigrationIds, bool RequiresDataProtectionKeys) ValidateSnapshotDatabase(
        string dbPath,
        bool requireOperator)
    {
        var connStr = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString();

        try
        {
            using var connection = new SqliteConnection(connStr);
            connection.Open();

            using (var integrity = connection.CreateCommand())
            {
                integrity.CommandText = "PRAGMA integrity_check";
                var result = integrity.ExecuteScalar()?.ToString();
                if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
                    throw new ApplicationProblem(422, "SQLite integrity check failed for the backup database.");
            }

            using (var fk = connection.CreateCommand())
            {
                fk.CommandText = "PRAGMA foreign_key_check";
                using var reader = fk.ExecuteReader();
                if (reader.Read())
                    throw new ApplicationProblem(422, "SQLite foreign key check failed for the backup database.");
            }

            var migrations = new List<string>();
            if (TableExists(connection, "__EFMigrationsHistory"))
            {
                using var cmd = connection.CreateCommand();
                cmd.CommandText = "SELECT MigrationId FROM __EFMigrationsHistory ORDER BY MigrationId";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    migrations.Add(reader.GetString(0));
                }
            }

            if (requireOperator)
            {
                if (!TableExists(connection, "AspNetUsers"))
                    throw new ApplicationProblem(422, "Backup database is missing the operator accounts table.");

                using var userCount = connection.CreateCommand();
                userCount.CommandText = "SELECT COUNT(*) FROM AspNetUsers";
                if (Convert.ToInt64(userCount.ExecuteScalar()) <= 0)
                    throw new ApplicationProblem(422, "Backup database does not contain an operator account.");
            }

            var hasProtectedSecrets =
                TableHasRows(connection, "RegistryCredentials") ||
                TableHasRows(connection, "BackupLocations") ||
                TableHasProtectedGitSecrets(connection);

            return (migrations.ToArray(), hasProtectedSecrets);
        }
        catch (SqliteException ex)
        {
            throw new ApplicationProblem(422, $"Backup database could not be opened or validated: {ex.Message}");
        }
    }

    private static void ValidateStagedPki(string pkiDir)
    {
        var caCertPath = Path.Combine(pkiDir, "ca.crt");
        var caKeyPath = Path.Combine(pkiDir, "ca.key");
        if (!File.Exists(caCertPath) || !File.Exists(caKeyPath))
        {
            throw new ApplicationProblem(422,
                "Backup archive is missing agent mTLS CA files (agent-pki/ca.crt and agent-pki/ca.key).");
        }

        X509Certificate2 caCert;
        try
        {
            caCert = X509Certificate2.CreateFromPemFile(caCertPath, caKeyPath);
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException or IOException)
        {
            throw new ApplicationProblem(422, $"Backup agent CA certificate or private key is invalid: {ex.Message}");
        }

        using (caCert)
        {
            if (!caCert.HasPrivateKey)
                throw new ApplicationProblem(422, "Backup agent CA private key could not be loaded.");

            var nextCaCertPath = Path.Combine(pkiDir, AgentCertificateAuthority.NextCaCertFileName);
            var nextCaKeyPath = Path.Combine(pkiDir, AgentCertificateAuthority.NextCaKeyFileName);
            var hasNextCert = File.Exists(nextCaCertPath);
            var hasNextKey = File.Exists(nextCaKeyPath);
            if (hasNextCert ^ hasNextKey)
            {
                throw new ApplicationProblem(422,
                    "Backup archive has an incomplete staged CA pair (agent-pki/ca-next.crt and agent-pki/ca-next.key must both be present).");
            }

            if (hasNextCert && hasNextKey)
            {
                try
                {
                    using var nextCaCert = X509Certificate2.CreateFromPemFile(nextCaCertPath, nextCaKeyPath);
                    if (!nextCaCert.HasPrivateKey)
                        throw new ApplicationProblem(422, "Backup staged agent CA private key could not be loaded.");
                }
                catch (Exception ex) when (ex is CryptographicException or ArgumentException or IOException)
                {
                    throw new ApplicationProblem(422, $"Backup staged agent CA certificate or private key is invalid: {ex.Message}");
                }
            }

            var prevCaCertPath = Path.Combine(pkiDir, AgentCertificateAuthority.PreviousCaCertFileName);
            if (File.Exists(prevCaCertPath))
            {
                try
                {
                    using var prevCaCert = X509CertificateLoader.LoadCertificateFromFile(prevCaCertPath);
                }
                catch (Exception ex) when (ex is CryptographicException or ArgumentException or IOException)
                {
                    throw new ApplicationProblem(422, $"Backup previous agent CA certificate is invalid: {ex.Message}");
                }
            }

            var serverPemPath = Path.Combine(pkiDir, AgentCertificateAuthority.ServerBundleFileName);
            if (File.Exists(serverPemPath))
            {
                try
                {
                    using var serverCert = X509Certificate2.CreateFromPemFile(serverPemPath);
                    using var chain = new X509Chain();
                    chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                    chain.ChainPolicy.CustomTrustStore.Add(caCert);
                    chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                    if (!serverCert.HasPrivateKey || !chain.Build(serverCert))
                    {
                        File.Delete(serverPemPath);
                    }
                }
                catch (Exception ex) when (ex is CryptographicException or ArgumentException or IOException)
                {
                    File.Delete(serverPemPath);
                }
            }
        }
    }

    private static bool IsAllowedArchiveEntry(string entryName)
    {
        if (entryName.Contains('\\', StringComparison.Ordinal) ||
            entryName.StartsWith('/') ||
            entryName.Contains("..", StringComparison.Ordinal))
        {
            return false;
        }

        if (entryName is ManifestFileName or "unhost.db")
            return true;

        if (entryName.StartsWith("DataProtection-Keys/", StringComparison.Ordinal))
        {
            var fileName = entryName["DataProtection-Keys/".Length..];
            return fileName.Length > 4 &&
                !fileName.Contains('/', StringComparison.Ordinal) &&
                fileName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase);
        }

        if (entryName.StartsWith("agent-pki/", StringComparison.Ordinal))
        {
            var fileName = entryName["agent-pki/".Length..];
            return AllowedPkiFiles.Contains(fileName);
        }

        return false;
    }

    private static bool TableExists(SqliteConnection connection, string tableName)
    {
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT EXISTS (SELECT 1 FROM sqlite_schema WHERE type = 'table' AND name = $name)";
        cmd.Parameters.AddWithValue("$name", tableName);
        return Convert.ToInt64(cmd.ExecuteScalar()) == 1;
    }

    private static bool TableHasRows(SqliteConnection connection, string tableName)
    {
        if (!TableExists(connection, tableName))
            return false;

        using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT EXISTS (SELECT 1 FROM \"{tableName}\")";
        return Convert.ToInt64(cmd.ExecuteScalar()) == 1;
    }

    private static bool TableHasProtectedGitSecrets(SqliteConnection connection)
    {
        if (!TableExists(connection, "ApplicationGitSources"))
            return false;

        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT EXISTS (SELECT 1 FROM \"ApplicationGitSources\" WHERE \"EncryptedGitSecret\" IS NOT NULL AND \"EncryptedGitSecret\" <> '')";
        return Convert.ToInt64(cmd.ExecuteScalar()) == 1;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Best effort cleanup.
        }
    }

    public void Dispose() => _gate.Dispose();
}

internal sealed record ControlPlaneBackupManifest(
    int FormatVersion,
    DateTimeOffset CreatedAtUtc,
    string[] MigrationIds,
    bool HasDataProtectionKeys,
    bool HasAgentCa,
    Dictionary<string, string> Files);

[JsonSerializable(typeof(ControlPlaneBackupManifest))]
internal partial class BackupManifestJsonContext : JsonSerializerContext;
