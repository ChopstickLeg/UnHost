using System.Text.Json.Serialization;

namespace Unhost.GitHub.Models;

public sealed record GitHubAppManifest(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("url")] string Url,
    [property: JsonPropertyName("hook_attributes")] GitHubAppManifestHookAttributes HookAttributes,
    [property: JsonPropertyName("redirect_url")] string RedirectUrl,
    [property: JsonPropertyName("setup_url")] string SetupUrl,
    [property: JsonPropertyName("public")] bool Public,
    [property: JsonPropertyName("default_permissions")] Dictionary<string, string> DefaultPermissions,
    [property: JsonPropertyName("default_events")] string[] DefaultEvents);

public sealed record GitHubAppManifestHookAttributes(
    [property: JsonPropertyName("url")] string Url,
    [property: JsonPropertyName("active")] bool Active = true);

public sealed record GitHubAccount(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("login")] string Login,
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("avatar_url")] string? AvatarUrl = null,
    [property: JsonPropertyName("html_url")] string? HtmlUrl = null);

public sealed record GitHubAppManifestConversionResponse(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("slug")] string Slug,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("owner")] GitHubAccount? Owner,
    [property: JsonPropertyName("html_url")] string HtmlUrl,
    [property: JsonPropertyName("client_id")] string ClientId,
    [property: JsonPropertyName("client_secret")] string ClientSecret,
    [property: JsonPropertyName("webhook_secret")] string WebhookSecret,
    [property: JsonPropertyName("pem")] string Pem,
    [property: JsonPropertyName("external_url")] string? ExternalUrl = null,
    [property: JsonPropertyName("description")] string? Description = null)
{
    public override string ToString() => $"GitHubAppManifestConversionResponse({Id}, {Slug})";
}
