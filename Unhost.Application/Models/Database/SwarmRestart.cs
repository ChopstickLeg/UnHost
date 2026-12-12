namespace Unhost.Application.Models.Database;

public class SwarmRestart
{
    public required string SwarmId { get; init; }
    public required string ServiceId { get; init; }
    public required string RequestKey { get; init; }
    public ulong ForceUpdate { get; init; }
}
