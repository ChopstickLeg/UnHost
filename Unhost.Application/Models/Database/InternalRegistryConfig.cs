namespace Unhost.Application.Models.Database;

public class InternalRegistryConfig
{
    public int Id { get; init; } = 1;
    public bool Enabled { get; set; } = true;
    public int LocalPort { get; set; } = 5050;
    public string? PublicHostname { get; set; }
    public bool ManageCaddyRoute { get; set; } = true;
    public required string Username { get; set; }
    public required string EncryptedPassword { get; set; }
    public required string PasswordBcryptHash { get; set; }
    public string? PreviousUsername { get; set; }
    public string? PreviousPasswordBcryptHash { get; set; }
    public int RetentionKeepCount { get; set; } = 5;
    public bool AutoGcEnabled { get; set; } = true;
    public int GcIntervalHours { get; set; } = 24;
    public long? LastGcAt { get; set; }
    public string? LastGcStatus { get; set; }
    public string? LastGcSummary { get; set; }
    public int? LastGcManifestsDeleted { get; set; }
    public long? LastGcReclaimedBytes { get; set; }
    public long CreatedAt { get; init; }
    public long UpdatedAt { get; set; }
}
