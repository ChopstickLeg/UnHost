namespace Unhost.Application.Models.DTO.Request;

public sealed record TestS3ConnectionRequest(
    string Bucket,
    string Region,
    string? EndpointUrl,
    string? Prefix,
    string AccessKeyId,
    string SecretAccessKey,
    bool ForcePathStyle = false);

public sealed record CreateBackupLocationRequest(
    string Name,
    string Bucket,
    string Region,
    string? EndpointUrl,
    string? Prefix,
    string AccessKeyId,
    string SecretAccessKey,
    bool ForcePathStyle = false);

public sealed record UpdateBackupLocationRequest(
    string Name,
    string Bucket,
    string Region,
    string? EndpointUrl,
    string? Prefix,
    string AccessKeyId,
    string? SecretAccessKey = null,
    bool ForcePathStyle = false);

public sealed record ExportBackupRequest(string Passphrase);

public sealed record RestoreFromLocationRequest(string ObjectKey, string Passphrase);

public sealed record ListRestoreSnapshotsRequest(
    string BootstrapSecret,
    string Bucket,
    string Region,
    string? EndpointUrl,
    string? Prefix,
    string AccessKeyId,
    string SecretAccessKey,
    bool ForcePathStyle = false);

public sealed record RestoreFromS3Request(
    string BootstrapSecret,
    string Bucket,
    string Region,
    string? EndpointUrl,
    string? Prefix,
    string AccessKeyId,
    string SecretAccessKey,
    bool ForcePathStyle,
    string ObjectKey,
    string Passphrase);
