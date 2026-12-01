namespace Unhost.Application.Models.Docker;

public sealed record DockerMount
{
    public string? Target { get; init; }
    public string? Source { get; init; }
    public string? Type { get; init; }
    public bool? ReadOnly { get; init; }
    public string? Consistency { get; init; }
    public DockerBindOptions? BindOptions { get; init; }
    public DockerVolumeOptions? VolumeOptions { get; init; }
    public DockerImageOptions? ImageOptions { get; init; }
    public DockerTmpfsOptions? TmpfsOptions { get; init; }
}

public sealed record DockerTmpfsOptions
{
    public long? SizeBytes { get; init; }
    public uint? Mode { get; init; }
    public string[][]? Options { get; init; }
}

public sealed record DockerImageOptions
{
    public string? Subpath { get; init; }
}

public sealed record DockerVolumeOptions
{
    public bool? NoCopy { get; init; }
    public Dictionary<string, string>? Labels { get; init; }
    public DockerDriverConfig? DriverConfig { get; init; }
    public string? Subpath { get; init; }
}

public sealed record DockerDriverConfig
{
    public string? Name { get; init; }
    public Dictionary<string, string>? Options { get; init; }
}

public sealed record DockerBindOptions
{
    public string? Propagation { get; init; }
    public bool? NonRecursive { get; init; }
    public bool? CreateMountpoint { get; init; }
    public bool? ReadOnlyNonRecursive { get; init; }
    public bool? ReadOnlyForceRecursive { get; init; }
}
