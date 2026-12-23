namespace Unhost.Application.Models.Database;

public class RegistryCredential
{
    public required string Id { get; init; }
    public required string Name { get; set; }
    public required string ServerAddress { get; set; }
    public required string Username { get; set; }
    public required string EncryptedSecret { get; set; }
    public long CreatedAt { get; init; }
    public long UpdatedAt { get; set; }
}
