namespace Unhost.Application.Models.Database;

public sealed class LocalSwarm
{
    public required string Id { get; set; }
    public bool IsRemote { get; set; }
}
