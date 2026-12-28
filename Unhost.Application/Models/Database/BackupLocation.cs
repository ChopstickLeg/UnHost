namespace Unhost.Application.Models.Database;

public class BackupLocation
{
    public required string Id { get; init; }
    public required string Name { get; set; }
    public required string Bucket { get; set; }
    public required string Region { get; set; }
    public string? EndpointUrl { get; set; }
    public string? Prefix { get; set; }
    public required string AccessKeyId { get; set; }
    public required string EncryptedSecretAccessKey { get; set; }
    public bool ForcePathStyle { get; set; }
    public long CreatedAt { get; init; }
    public long UpdatedAt { get; set; }
    public long? LastBackupAt { get; set; }
    public string? LastBackupKey { get; set; }
}
