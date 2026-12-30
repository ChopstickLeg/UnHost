using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Unhost.Application;

namespace Unhost.API.Auth;

public sealed class ApiKeyAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    OperatorApiKeys apiKeys)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "ApiKey";
    public const string ScopeClaimType = "mcp_scope";
    public const string KeyIdClaimType = "api_key_id";
    public const string KeyNameClaimType = "api_key_name";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue("Authorization", out var headerValues))
        {
            return AuthenticateResult.NoResult();
        }

        var header = headerValues.ToString();
        const string bearerPrefix = "Bearer ";
        if (!header.StartsWith(bearerPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return AuthenticateResult.NoResult();
        }

        var rawKey = header[bearerPrefix.Length..].Trim();
        if (string.IsNullOrEmpty(rawKey) || !rawKey.StartsWith(OperatorApiKeys.TokenPrefix, StringComparison.Ordinal))
        {
            return AuthenticateResult.Fail("Invalid API key format.");
        }

        var validated = await apiKeys.ValidateTokenAsync(rawKey, Context.RequestAborted);
        if (validated is null)
        {
            return AuthenticateResult.Fail("API key is invalid, expired, or revoked.");
        }

        try
        {
            await apiKeys.TouchLastUsedAsync(validated.KeyId, force: false, Context.RequestAborted);
        }
        catch (Exception ex) when (!Context.RequestAborted.IsCancellationRequested)
        {
            Logger.LogWarning(ex, "Could not update LastUsedAt for API key {ApiKeyId}.", validated.KeyId);
        }

        var claims = new List<Claim>(5)
        {
            new(ClaimTypes.NameIdentifier, validated.UserId),
            new(KeyIdClaimType, validated.KeyId),
            new(KeyNameClaimType, validated.KeyName),
            new(ScopeClaimType, validated.Scope)
        };
        if (!string.IsNullOrWhiteSpace(validated.UserEmail))
        {
            claims.Add(new Claim(ClaimTypes.Email, validated.UserEmail));
        }

        var identity = new ClaimsIdentity(claims, Scheme.Name);
        var principal = new ClaimsPrincipal(identity);
        var ticket = new AuthenticationTicket(principal, Scheme.Name);

        return AuthenticateResult.Success(ticket);
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.Headers.WWWAuthenticate = "Bearer realm=\"UnHost MCP\"";
        return base.HandleChallengeAsync(properties);
    }
}
