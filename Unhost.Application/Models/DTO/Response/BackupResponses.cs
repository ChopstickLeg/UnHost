namespace Unhost.Application.Models.DTO.Response;

public sealed record S3ConnectionTestResponse(
    bool Valid,
    string Message);

public sealed record BackupLocationResponse(
    string Id,
    string Name,
    string Bucket,
    string Region,
    string? EndpointUrl,
    string? Prefix,
    string AccessKeyId,
    bool ForcePathStyle,
    long CreatedAt,
    long UpdatedAt,
    long? LastBackupAt,
    string? LastBackupKey,
    string? ValidationMessage = null);

public sealed record BackupSnapshotResponse(
    string Key,
    string FileName,
    long SizeBytes,
    DateTimeOffset LastModifiedUtc);

public sealed record ExportBackupResponse(
    string LocationId,
    string LocationName,
    string ObjectKey,
    string FileName,
    long SizeBytes,
    DateTimeOffset CreatedAtUtc);

public sealed record RestoreBackupResponse(
    string Status,
    string Message,
    bool RestartRequired,
    string ObjectKey,
    DateTimeOffset BackupCreatedAtUtc);
