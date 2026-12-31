namespace Unhost.Application.Models.DTO.Request;

public sealed record CreateOperatorApiKeyRequest(
    string? Name,
    string? Scope,
    int? ExpiresInDays = null);
