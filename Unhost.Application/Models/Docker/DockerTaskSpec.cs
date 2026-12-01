namespace Unhost.Application.Models.Docker;

public sealed record DockerServiceTaskTemplate
{
    public DockerPluginSpec? PluginSpec { get; init; }
    public DockerServiceContainerSpec? ContainerSpec { get; init; }
    public DockerNetworkAttachmentSpec? NetworkAttachmentSpec { get; init; }
    public DockerTaskResources? Resources { get; init; }
    public DockerRestartPolicy? RestartPolicy { get; init; }
    public DockerPlacement? Placement { get; init; }
    public ulong? ForceUpdate { get; init; }
    public string? Runtime { get; init; }
    public DockerNetworkAttachmentConfig[]? Networks { get; init; }
    public DockerLogDriver? LogDriver { get; init; }
}

public sealed record DockerLogDriver
{
    public string? Name { get; init; }
    public Dictionary<string, string>? Options { get; init; }
}

public sealed record DockerPlacement
{
    public string[]? Constraints { get; init; }
    public DockerPlacementPreference[]? Preferences { get; init; }
    public ulong? MaxReplicas { get; init; }
    public DockerTaskPlatform[]? Platforms { get; init; }
}

public sealed record DockerTaskPlatform
{
    public string? Architecture { get; init; }
    public string? OS { get; init; }
}

public sealed record DockerPlacementPreference
{
    public DockerSpreadPreference? Spread { get; init; }
}

public sealed record DockerSpreadPreference
{
    public string? SpreadDescriptor { get; init; }
}

public sealed record DockerRestartPolicy
{
    public string? Condition { get; init; }
    public long? Delay { get; init; }
    public ulong? MaxAttempts { get; init; }
    public long? Window { get; init; }
}

public sealed record DockerTaskResources
{
    public DockerResourceLimits? Limits { get; init; }
    public DockerResourceReservations? Reservations { get; init; }
    public long? SwapBytes { get; init; }
    public long? MemorySwappiness { get; init; }
}

public sealed record DockerResourceReservations
{
    public long? NanoCPUs { get; init; }
    public long? MemoryBytes { get; init; }
    public DockerGenericResource[]? GenericResources { get; init; }
}

public sealed record DockerGenericResource
{
    public DockerNamedResourceSpec? NamedResourceSpec { get; init; }
    public DockerDiscreteResourceSpec? DiscreteResourceSpec { get; init; }
}

public sealed record DockerDiscreteResourceSpec
{
    public string? Kind { get; init; }
    public long? Value { get; init; }
}

public sealed record DockerNamedResourceSpec
{
    public string? Kind { get; init; }
    public string? Value { get; init; }
}

public sealed record DockerResourceLimits
{
    public long? NanoCPUs { get; init; }
    public long? MemoryBytes { get; init; }
    public long? Pids { get; init; }
}

public sealed record DockerNetworkAttachmentSpec
{
    public string? ContainerID { get; init; }
}

public sealed record DockerServiceContainerSpec
{
    public string? Image { get; init; }
    public Dictionary<string, string>? Labels { get; init; }
    public string[]? Command { get; init; }
    public string[]? Args { get; init; }
    public string? Hostname { get; init; }
    public string[]? Env { get; init; }
    public string? Dir { get; init; }
    public string? User { get; init; }
    public string[]? Groups { get; init; }
    public DockerContainerPrivileges? Privileges { get; init; }
    public bool? TTY { get; init; }
    public bool? OpenStdin { get; init; }
    public bool? ReadOnly { get; init; }
    public DockerMount[]? Mounts { get; init; }
    public string? StopSignal { get; init; }
    public long? StopGracePeriod { get; init; }
    public DockerHealthConfig? Healthcheck { get; init; }
    public string[]? Hosts { get; init; }
    public DockerDnsConfig? DNSConfig { get; init; }
    public DockerSecretReference[]? Secrets { get; init; }
    public long? OomScoreAdj { get; init; }
    public DockerConfigReference[]? Configs { get; init; }
    public string? Isolation { get; init; }
    public bool? Init { get; init; }
    public Dictionary<string, string>? Sysctls { get; init; }
    public string[]? CapabilityAdd { get; init; }
    public string[]? CapabilityDrop { get; init; }
    public DockerUlimit[]? Ulimits { get; init; }
}

public sealed record DockerUlimit
{
    public string? Name { get; init; }
    public long? Soft { get; init; }
    public long? Hard { get; init; }
}

public sealed record DockerConfigReference
{
    public DockerFileTarget? File { get; init; }
    public DockerConfigRuntimeTarget? Runtime { get; init; }
    public string? ConfigID { get; init; }
    public string? ConfigName { get; init; }
}

public sealed record DockerConfigRuntimeTarget;

public sealed record DockerSecretReference
{
    public DockerFileTarget? File { get; init; }
    public string? SecretID { get; init; }
    public string? SecretName { get; init; }
}

public sealed record DockerFileTarget
{
    public string? Name { get; init; }
    public string? UID { get; init; }
    public string? GID { get; init; }
    public uint? Mode { get; init; }
}

public sealed record DockerDnsConfig
{
    public string[]? Nameservers { get; init; }
    public string[]? Search { get; init; }
    public string[]? Options { get; init; }
}

public sealed record DockerHealthConfig
{
    public string[]? Test { get; init; }
    public long? Interval { get; init; }
    public long? Timeout { get; init; }
    public int? Retries { get; init; }
    public long? StartPeriod { get; init; }
    public long? StartInterval { get; init; }
}

public sealed record DockerContainerPrivileges
{
    public DockerCredentialSpec? CredentialSpec { get; init; }
    public DockerSELinuxContext? SELinuxContext { get; init; }
    public DockerSeccomp? Seccomp { get; init; }
    public DockerAppArmor? AppArmor { get; init; }
    public bool? NoNewPrivileges { get; init; }
}

public sealed record DockerAppArmor
{
    public string? Mode { get; init; }
}

public sealed record DockerSeccomp
{
    public string? Mode { get; init; }
    public string? Profile { get; init; }
}

public sealed record DockerSELinuxContext
{
    public bool? Disable { get; init; }
    public string? User { get; init; }
    public string? Role { get; init; }
    public string? Type { get; init; }
    public string? Level { get; init; }
}

public sealed record DockerCredentialSpec
{
    public string? Config { get; init; }
    public string? File { get; init; }
    public string? Registry { get; init; }
}

public sealed record DockerPluginSpec
{
    public string? Name { get; init; }
    public string? Remote { get; init; }
    public bool? Disabled { get; init; }
    public DockerPluginPrivilege[]? PluginPrivilege { get; init; }
}

public sealed record DockerPluginPrivilege
{
    public string? Name { get; init; }
    public string? Description { get; init; }
    public string[]? Value { get; init; }
}
