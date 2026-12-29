namespace Unhost.S3;

public interface IS3BackupStorage
{
    Task<S3ConnectionTestResult> TestConnectionAsync(
        S3ConnectionSettings settings,
        bool requireWrite,
        CancellationToken cancellationToken);

    Task UploadAsync(
        S3ConnectionSettings settings,
        string objectKey,
        Stream content,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<S3BackupObject>> ListBackupsAsync(
        S3ConnectionSettings settings,
        CancellationToken cancellationToken);

    Task DownloadToStreamAsync(
        S3ConnectionSettings settings,
        string objectKey,
        Stream destination,
        long maxBytes,
        CancellationToken cancellationToken);
}
