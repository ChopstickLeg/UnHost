using System.Security.Cryptography;
using Unhost.Application.Models.Database;
using Unhost.Application.Models.DTO.Request;
using Unhost.Application.Models.DTO.Response;
using Unhost.S3;

namespace Unhost.Application;

public sealed class BackupLocations(
    IBackupLocationStore store,
    IBackupSecretProtector protector,
    IS3BackupStorage storage,
    IControlPlaneBackupArchive archive,
    IBackupRestartTrigger restartTrigger,
    ApplicationMutationGate gate)
{
    public const long MaxBackupArchiveBytes = 256L * 1024 * 1024; // 256 MiB

    public async Task<BackupLocationResponse[]> ListAsync(CancellationToken cancellationToken)
    {
        var locations = await store.ListAsync(cancellationToken);
        return locations.Select(l => ToResponse(l)).ToArray();
    }

    public async Task<S3ConnectionTestResponse> TestConnectionAsync(
        TestS3ConnectionRequest request,
        CancellationToken cancellationToken)
    {
        var settings = ValidateConnectionSettings(
            request.Bucket,
            request.Region,
            request.EndpointUrl,
            request.Prefix,
            request.AccessKeyId,
            request.SecretAccessKey,
            request.ForcePathStyle);

        var outcome = await storage.TestConnectionAsync(settings, requireWrite: true, cancellationToken);
        return new S3ConnectionTestResponse(outcome.Valid, outcome.Message);
    }

    public async Task<BackupLocationResponse> CreateAsync(
        CreateBackupLocationRequest request,
        CancellationToken cancellationToken)
    {
        var name = ValidateName(request.Name);
        var settings = ValidateConnectionSettings(
            request.Bucket,
            request.Region,
            request.EndpointUrl,
            request.Prefix,
            request.AccessKeyId,
            request.SecretAccessKey,
            request.ForcePathStyle);

        if (await store.FindByNameAsync(name, cancellationToken) is not null)
            throw new ApplicationProblem(409, $"A backup location named '{name}' already exists. Choose another name.");

        var outcome = await storage.TestConnectionAsync(settings, requireWrite: true, cancellationToken);

        var id = Guid.NewGuid().ToString("N");
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var location = new BackupLocation
        {
            Id = id,
            Name = name,
            Bucket = settings.Bucket,
            Region = settings.Region,
            EndpointUrl = settings.EndpointUrl,
            Prefix = settings.Prefix,
            AccessKeyId = settings.AccessKeyId,
            EncryptedSecretAccessKey = protector.Protect(settings.SecretAccessKey, id, settings.Bucket, settings.EndpointUrl),
            ForcePathStyle = settings.ForcePathStyle,
            CreatedAt = now,
            UpdatedAt = now
        };

        store.Add(location);
        await store.SaveAsync(cancellationToken);
        return ToResponse(location, outcome.Message);
    }

    public async Task<BackupLocationResponse> UpdateAsync(
        string id,
        UpdateBackupLocationRequest request,
        CancellationToken cancellationToken)
    {
        var existing = await store.FindByIdAsync(id, cancellationToken)
            ?? throw new ApplicationProblem(404, "The backup location was not found.");

        var loadedUpdatedAt = existing.UpdatedAt;
        var name = ValidateName(request.Name);
        var bucket = ValidateBucket(request.Bucket);
        var region = ValidateRegion(request.Region);
        var endpointUrl = ValidateEndpointUrl(request.EndpointUrl);
        var prefix = ValidatePrefix(request.Prefix);
        var accessKeyId = ValidateAccessKeyId(request.AccessKeyId);
        var forcePathStyle = request.ForcePathStyle;

        if (!string.Equals(existing.Name, name, StringComparison.Ordinal) &&
            await store.FindByNameAsync(name, cancellationToken) is not null)
        {
            throw new ApplicationProblem(409, $"A backup location named '{name}' already exists. Choose another name.");
        }

        var connectionTargetChanged =
            !string.Equals(existing.Bucket, bucket, StringComparison.Ordinal) ||
            !string.Equals(existing.Region, region, StringComparison.Ordinal) ||
            !string.Equals(existing.EndpointUrl, endpointUrl, StringComparison.Ordinal) ||
            !string.Equals(existing.AccessKeyId, accessKeyId, StringComparison.Ordinal) ||
            existing.ForcePathStyle != forcePathStyle;

        var prefixChanged = !string.Equals(existing.Prefix, prefix, StringComparison.Ordinal);

        string? secret = null;
        var secretUpdated = false;
        if (!string.IsNullOrEmpty(request.SecretAccessKey))
        {
            secret = ValidateSecretAccessKey(request.SecretAccessKey);
            secretUpdated = true;
        }
        else if (connectionTargetChanged)
        {
            throw new ApplicationProblem(400,
                "Re-enter the secret access key when changing the bucket, region, endpoint URL, access key ID, or path-style setting.");
        }

        S3ConnectionTestResult? testOutcome = null;
        if (secretUpdated || prefixChanged)
        {
            var effectiveSecret = secretUpdated ? secret! : UnprotectSecret(existing);
            var settings = new S3ConnectionSettings(
                bucket, region, endpointUrl, prefix, accessKeyId, effectiveSecret, forcePathStyle);
            testOutcome = await storage.TestConnectionAsync(settings, requireWrite: true, cancellationToken);
        }

        await gate.CredentialGate.WaitAsync(cancellationToken);
        try
        {
            existing = await store.ReloadAsync(existing, cancellationToken)
                ?? throw new ApplicationProblem(404, "The backup location was not found.");

            if (existing.UpdatedAt != loadedUpdatedAt)
            {
                throw new ApplicationProblem(409,
                    "This backup location was modified concurrently. Refresh and try again.");
            }

            if (!string.Equals(existing.Name, name, StringComparison.Ordinal) &&
                await store.FindByNameAsync(name, cancellationToken) is not null)
            {
                throw new ApplicationProblem(409, $"A backup location named '{name}' already exists. Choose another name.");
            }

            existing.Name = name;
            existing.Bucket = bucket;
            existing.Region = region;
            existing.EndpointUrl = endpointUrl;
            existing.Prefix = prefix;
            existing.AccessKeyId = accessKeyId;
            existing.ForcePathStyle = forcePathStyle;
            if (secretUpdated)
            {
                existing.EncryptedSecretAccessKey = protector.Protect(secret!, existing.Id, bucket, endpointUrl);
            }

            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            existing.UpdatedAt = now > existing.UpdatedAt ? now : existing.UpdatedAt + 1;

            await store.SaveAsync(cancellationToken);
            return ToResponse(existing, testOutcome?.Message);
        }
        finally
        {
            gate.CredentialGate.Release();
        }
    }

    public async Task<S3ConnectionTestResponse> TestSavedAsync(
        string id,
        CancellationToken cancellationToken,
        string? prefixOverride = null)
    {
        var existing = await store.FindByIdAsync(id, cancellationToken)
            ?? throw new ApplicationProblem(404, "The backup location was not found.");

        var settings = ToConnectionSettings(existing);
        if (prefixOverride is not null)
        {
            settings = settings with { Prefix = ValidatePrefix(prefixOverride) };
        }

        var outcome = await storage.TestConnectionAsync(settings, requireWrite: true, cancellationToken);
        return new S3ConnectionTestResponse(outcome.Valid, outcome.Message);
    }

    public async Task RemoveAsync(string id, CancellationToken cancellationToken)
    {
        await gate.CredentialGate.WaitAsync(cancellationToken);
        try
        {
            var existing = await store.FindByIdAsync(id, cancellationToken)
                ?? throw new ApplicationProblem(404, "The backup location was not found.");

            store.Remove(existing);
            await store.SaveAsync(cancellationToken);
        }
        finally
        {
            gate.CredentialGate.Release();
        }
    }

    public async Task<BackupSnapshotResponse[]> ListSnapshotsAsync(string id, CancellationToken cancellationToken)
    {
        var existing = await store.FindByIdAsync(id, cancellationToken)
            ?? throw new ApplicationProblem(404, "The backup location was not found.");

        var settings = ToConnectionSettings(existing);
        var snapshots = await storage.ListBackupsAsync(settings, cancellationToken);
        return snapshots
            .Select(s => new BackupSnapshotResponse(s.Key, s.FileName, s.SizeBytes, s.LastModifiedUtc))
            .ToArray();
    }

    public async Task<ExportBackupResponse> ExportAsync(
        string id,
        ExportBackupRequest request,
        CancellationToken cancellationToken)
    {
        BackupArchiveCrypto.ValidatePassphrase(request.Passphrase);

        var existing = await store.FindByIdAsync(id, cancellationToken)
            ?? throw new ApplicationProblem(404, "The backup location was not found.");

        var settings = ToConnectionSettings(existing);
        var created = await archive.CreateEncryptedArchiveAsync(request.Passphrase, cancellationToken);
        var objectKey = S3Validation.CombineKey(settings.Prefix, created.SuggestedFileName);

        await using (var payload = new MemoryStream(created.EncryptedBytes, writable: false))
        {
            await storage.UploadAsync(settings, objectKey, payload, cancellationToken);
        }

        await gate.CredentialGate.WaitAsync(cancellationToken);
        try
        {
            var reloaded = await store.ReloadAsync(existing, cancellationToken);
            if (reloaded is not null)
            {
                reloaded.LastBackupAt = created.CreatedAtUtc.ToUnixTimeMilliseconds();
                reloaded.LastBackupKey = objectKey;
                var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                reloaded.UpdatedAt = now > reloaded.UpdatedAt ? now : reloaded.UpdatedAt + 1;
                await store.SaveAsync(cancellationToken);
            }
        }
        finally
        {
            gate.CredentialGate.Release();
        }

        return new ExportBackupResponse(
            existing.Id,
            existing.Name,
            objectKey,
            created.SuggestedFileName,
            created.EncryptedBytes.LongLength,
            created.CreatedAtUtc);
    }

    public async Task<RestoreBackupResponse> RestoreFromSavedAsync(
        string id,
        RestoreFromLocationRequest request,
        CancellationToken cancellationToken)
    {
        var existing = await store.FindByIdAsync(id, cancellationToken)
            ?? throw new ApplicationProblem(404, "The backup location was not found.");

        var settings = ToConnectionSettings(existing);
        var objectKey = ValidateObjectKey(settings.Prefix, request.ObjectKey);
        return await DownloadAndStageRestoreAsync(settings, objectKey, request.Passphrase, cancellationToken);
    }

    public async Task<BackupSnapshotResponse[]> ListSnapshotsForRestoreAsync(
        ListRestoreSnapshotsRequest request,
        CancellationToken cancellationToken)
    {
        var settings = ValidateConnectionSettings(
            request.Bucket,
            request.Region,
            request.EndpointUrl,
            request.Prefix,
            request.AccessKeyId,
            request.SecretAccessKey,
            request.ForcePathStyle);

        await storage.TestConnectionAsync(settings, requireWrite: false, cancellationToken);
        var snapshots = await storage.ListBackupsAsync(settings, cancellationToken);
        return snapshots
            .Select(s => new BackupSnapshotResponse(s.Key, s.FileName, s.SizeBytes, s.LastModifiedUtc))
            .ToArray();
    }

    public async Task<RestoreBackupResponse> RestoreFromS3Async(
        RestoreFromS3Request request,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task<bool>>? preCommitCheck = null)
    {
        var settings = ValidateConnectionSettings(
            request.Bucket,
            request.Region,
            request.EndpointUrl,
            request.Prefix,
            request.AccessKeyId,
            request.SecretAccessKey,
            request.ForcePathStyle);

        var objectKey = ValidateObjectKey(settings.Prefix, request.ObjectKey);
        return await DownloadAndStageRestoreAsync(settings, objectKey, request.Passphrase, cancellationToken, preCommitCheck);
    }

    private async Task<RestoreBackupResponse> DownloadAndStageRestoreAsync(
        S3ConnectionSettings settings,
        string objectKey,
        string passphrase,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task<bool>>? preCommitCheck = null)
    {
        if (string.IsNullOrEmpty(passphrase) || passphrase.Length > BackupArchiveCrypto.MaxPassphraseLength)
            throw new ApplicationProblem(400, "Enter the backup passphrase.");

        using var buffer = new MemoryStream();
        await storage.DownloadToStreamAsync(settings, objectKey, buffer, MaxBackupArchiveBytes, cancellationToken);
        var staged = await archive.StageEncryptedArchiveAsync(buffer.ToArray(), passphrase, cancellationToken, preCommitCheck);
        restartTrigger.ScheduleRestart();

        return new RestoreBackupResponse(
            Status: "restoring",
            Message: restartTrigger.TriggersProcessRestart
                ? "Backup verified and staged. UnHost is restarting to activate the restored control plane."
                : "Backup verified and staged for activation on next startup.",
            RestartRequired: restartTrigger.TriggersProcessRestart,
            ObjectKey: objectKey,
            BackupCreatedAtUtc: staged.BackupCreatedAtUtc);
    }

    private S3ConnectionSettings ToConnectionSettings(BackupLocation location) =>
        new(
            location.Bucket,
            location.Region,
            location.EndpointUrl,
            location.Prefix,
            location.AccessKeyId,
            UnprotectSecret(location),
            location.ForcePathStyle);

    private string UnprotectSecret(BackupLocation location)
    {
        try
        {
            return protector.Unprotect(location.EncryptedSecretAccessKey, location.Id, location.Bucket, location.EndpointUrl);
        }
        catch (CryptographicException)
        {
            throw new ApplicationProblem(422,
                $"The stored secret access key for backup location '{location.Name}' could not be decrypted. Update the location with a new secret access key.");
        }
    }

    private static S3ConnectionSettings ValidateConnectionSettings(
        string? bucket,
        string? region,
        string? endpointUrl,
        string? prefix,
        string? accessKeyId,
        string? secretAccessKey,
        bool forcePathStyle) =>
        new(
            ValidateBucket(bucket),
            ValidateRegion(region),
            ValidateEndpointUrl(endpointUrl),
            ValidatePrefix(prefix),
            ValidateAccessKeyId(accessKeyId),
            ValidateSecretAccessKey(secretAccessKey),
            forcePathStyle);

    private static string ValidateName(string? name)
    {
        var trimmed = name?.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed.Length > 100)
            throw new ApplicationProblem(400, "Enter a backup location name of up to 100 characters.");
        return trimmed;
    }

    private static string ValidateBucket(string? bucket) =>
        S3Validation.NormalizeBucket(bucket)
            ?? throw new ApplicationProblem(400,
                "Enter a valid S3 bucket name (3 to 63 lowercase letters, numbers, hyphens, or dots).");

    private static string ValidateRegion(string? region) =>
        S3Validation.NormalizeRegion(region)
            ?? throw new ApplicationProblem(400,
                "Enter a valid S3 region (for example, us-east-1 or auto).");

    private static string? ValidateEndpointUrl(string? endpointUrl)
    {
        var normalized = S3Validation.NormalizeEndpointUrl(endpointUrl, out var valid);
        if (!valid)
            throw new ApplicationProblem(400,
                "Enter a valid S3 endpoint origin (https://... or http://...) without credentials, path, query, or fragment.");
        return normalized;
    }

    private static string? ValidatePrefix(string? prefix)
    {
        var normalized = S3Validation.NormalizePrefix(prefix, out var valid);
        if (!valid)
            throw new ApplicationProblem(400,
                "Enter a valid optional key prefix without backslashes, '..' segments, or control characters.");
        return normalized;
    }

    private static string ValidateAccessKeyId(string? accessKeyId) =>
        S3Validation.NormalizeAccessKeyId(accessKeyId)
            ?? throw new ApplicationProblem(400, "Enter an S3 access key ID.");

    private static string ValidateSecretAccessKey(string? secretAccessKey) =>
        S3Validation.ValidateSecretAccessKey(secretAccessKey)
            ?? throw new ApplicationProblem(400, "Enter an S3 secret access key.");

    private static string ValidateObjectKey(string? prefix, string? objectKey) =>
        S3Validation.ValidateObjectKeyForPrefix(prefix, objectKey)
            ?? throw new ApplicationProblem(400, "Select a valid UnHost backup snapshot (.uhbk) within the configured prefix.");

    private static BackupLocationResponse ToResponse(BackupLocation location, string? validationMessage = null) =>
        new(
            location.Id,
            location.Name,
            location.Bucket,
            location.Region,
            location.EndpointUrl,
            location.Prefix,
            location.AccessKeyId,
            location.ForcePathStyle,
            location.CreatedAt,
            location.UpdatedAt,
            location.LastBackupAt,
            location.LastBackupKey,
            validationMessage);
}
