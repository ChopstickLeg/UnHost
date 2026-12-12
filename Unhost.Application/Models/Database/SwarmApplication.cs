namespace Unhost.Application.Models.Database;

public class SwarmApplication
{
    public required string SwarmId { get; init; }
    public required string Name { get; init; }
    public required string IntentId { get; init; }
    public required string RequestHash { get; init; }
    public required string PinnedSpec { get; set; }
    public string? ServiceId { get; set; }
    public bool Removing { get; set; }
}
