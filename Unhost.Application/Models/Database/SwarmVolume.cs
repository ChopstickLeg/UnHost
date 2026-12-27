namespace Unhost.Application.Models.Database;

public class SwarmVolume
{
    public required string SwarmId { get; init; }
    public required string Name { get; init; }
    public required string StorageNodeId { get; set; }
    public string? StorageNodeHostname { get; set; }
    public string? LastApplicationName { get; set; }
    public long CreatedAt { get; init; }
    public long UpdatedAt { get; set; }
}
