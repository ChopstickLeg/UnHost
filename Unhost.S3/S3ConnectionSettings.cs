namespace Unhost.S3;

public sealed record S3ConnectionSettings(
    string Bucket,
    string Region,
    string? EndpointUrl,
    string? Prefix,
    string AccessKeyId,
    string SecretAccessKey,
    bool ForcePathStyle)
{
    public override string ToString() =>
        $"S3ConnectionSettings {{ Bucket = {Bucket}, Region = {Region}, EndpointUrl = {EndpointUrl ?? "(aws-default)"}, Prefix = {Prefix ?? ""}, ForcePathStyle = {ForcePathStyle} }}";
}

public sealed record S3BackupObject(
    string Key,
    string FileName,
    long SizeBytes,
    DateTimeOffset LastModifiedUtc);

public sealed record S3ConnectionTestResult(
    bool Valid,
    string Message);
