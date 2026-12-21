namespace Unhost.Application.Models.DTO.Response;

public sealed record RegistryCredentialResponse(
    string Id,
    string Name,
    string ServerAddress,
    string Username,
    long CreatedAt,
    long UpdatedAt,
    int ApplicationCount = 0,
    bool? Verified = null,
    string? ValidationMessage = null);

public sealed record RegistryValidationResponse(bool Valid, string Message, bool Verified = true);
