namespace Unhost.Application;

public sealed class DeploymentTrackingOptions
{
    public int PollIntervalMs { get; init; } = 2000;
    public int MinFailureAgeMs { get; init; } = 1000;
    public int RolloutTimeoutSeconds { get; init; } = 120;
    public int RecoveryTimeoutSeconds { get; init; } = 120;

    public TimeSpan PollInterval => TimeSpan.FromMilliseconds(Math.Clamp(PollIntervalMs, 50, 60_000));
    public TimeSpan MinFailureAge => TimeSpan.FromMilliseconds(Math.Clamp(MinFailureAgeMs, 0, 60_000));
    public TimeSpan RolloutTimeout => TimeSpan.FromSeconds(Math.Clamp(RolloutTimeoutSeconds, 1, 3600));
    public TimeSpan RecoveryTimeout => TimeSpan.FromSeconds(Math.Clamp(RecoveryTimeoutSeconds, 1, 3600));
}

public sealed record DeploymentSourceMetadata(
    string Trigger,
    string? GitCommit = null,
    string? GitRef = null,
    string? GitBuildId = null,
    string? Notes = null);
