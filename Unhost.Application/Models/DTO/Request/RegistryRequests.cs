namespace Unhost.Application.Models.DTO.Request;

public sealed record CreateRegistryCredentialRequest(
    string? Name,
    string? ServerAddress,
    string? Username,
    string? Secret)
{
    public override string ToString() => nameof(CreateRegistryCredentialRequest);
}

public sealed record UpdateRegistryCredentialRequest(
    string? Name,
    string? ServerAddress,
    string? Username,
    string? Secret)
{
    public override string ToString() => nameof(UpdateRegistryCredentialRequest);
}
