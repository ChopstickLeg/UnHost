namespace Unhost.Application.Models.Database;

// Timestamps use Unix milliseconds, matching the atomic enrollment and revocation SQL.
public class AgentJoinToken
{
    public string TokenHash { get; set; } = string.Empty;
    public string ClusterId { get; set; } = string.Empty;
    public string? Label { get; set; }
    public long ExpiresAt { get; set; }
    public long? ConsumedAt { get; set; }
}
