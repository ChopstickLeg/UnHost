namespace Unhost.Docker.Models;

public sealed record DockerVolume(
    string Name,
    string? Driver = null,
    string? Mountpoint = null,
    string? CreatedAt = null,
    Dictionary<string, string>? Labels = null,
    string? Scope = null);

public sealed record DockerVolumeListResponse(
    DockerVolume[]? Volumes,
    string[]? Warnings = null);

public sealed record DockerVolumeCreateRequest(
    string Name,
    Dictionary<string, string>? Labels = null,
    string? Driver = null);
