namespace Unhost.Application.Models.Database;

public class SwarmApplication
{
    public required string SwarmId { get; init; }
    public required string Name { get; init; }
    public required string IntentId { get; init; }
    public required string RequestHash { get; init; }
    public required string PinnedSpec { get; set; }
    public string? PreservedPreviousSpec { get; set; }
    public string? ServiceId { get; set; }
    public bool Removing { get; set; }
    public string? RegistryCredentialId { get; set; }
    public string? PreviousRegistryCredentialId { get; set; }
    public string? PendingRegistryCredentialId { get; set; }
    public long? PendingUpdateVersion { get; set; }
    public bool PendingExpectsRollout { get; set; }
    public long? PendingExpiresAt { get; set; }
    public long? SecretHoldExpiresAt { get; set; }
}

public readonly record struct ApplicationCredentialRef(
    string SwarmId,
    string Name,
    string? RegistryCredentialId,
    string? PreviousRegistryCredentialId,
    string? PendingRegistryCredentialId);

public readonly record struct GitSourceCredentialRef(
    string SwarmId,
    string ApplicationName,
    string? RegistryCredentialId);

public readonly record struct ActiveBuildCredentialRef(
    string SwarmId,
    string ApplicationName,
    string? RegistryCredentialId);
