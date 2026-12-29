using Unhost.Application.Models.Database;

namespace Unhost.Application;

public interface IBackupLocationStore
{
    Task<BackupLocation[]> ListAsync(CancellationToken cancellationToken);
    Task<BackupLocation?> FindByIdAsync(string id, CancellationToken cancellationToken);
    Task<BackupLocation?> FindByNameAsync(string name, CancellationToken cancellationToken);
    void Add(BackupLocation location);
    void Remove(BackupLocation location);
    Task<BackupLocation?> ReloadAsync(BackupLocation location, CancellationToken cancellationToken);
    Task SaveAsync(CancellationToken cancellationToken);
}

public interface IBackupSecretProtector
{
    string Protect(string plaintext, string locationId, string bucket, string? endpointUrl);
    string Unprotect(string ciphertext, string locationId, string bucket, string? endpointUrl);
}

public interface IControlPlaneBackupArchive
{
    Task<CreatedBackupArchive> CreateEncryptedArchiveAsync(string passphrase, CancellationToken cancellationToken);
    Task<StagedBackupRestore> StageEncryptedArchiveAsync(
        byte[] encryptedArchive,
        string passphrase,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task<bool>>? preCommitCheck = null);
}

public interface IBackupRestartTrigger
{
    bool TriggersProcessRestart { get; }
    void ScheduleRestart();
}

public sealed record CreatedBackupArchive(
    byte[] EncryptedBytes,
    DateTimeOffset CreatedAtUtc,
    string SuggestedFileName);

public sealed record StagedBackupRestore(
    DateTimeOffset BackupCreatedAtUtc);
