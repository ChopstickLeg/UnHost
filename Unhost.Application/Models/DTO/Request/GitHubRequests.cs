namespace Unhost.Application.Models.DTO.Request;

public sealed record CreateGitHubAppManifestRequest(
    string? Name,
    string? Organization = null,
    string? PublicBaseUrl = null);
