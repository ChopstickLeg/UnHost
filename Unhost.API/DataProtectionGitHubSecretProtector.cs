using Microsoft.AspNetCore.DataProtection;
using Unhost.Application;

namespace Unhost.API;

internal sealed class DataProtectionGitHubSecretProtector(IDataProtectionProvider provider) : IGitHubSecretProtector
{
    private readonly IDataProtector _root = provider.CreateProtector("UnHost.GitHubApps.v1");

    public string Protect(string plaintext, string appConnectionId, string purpose) =>
        ForSecret(appConnectionId, purpose).Protect(plaintext);

    public string Unprotect(string ciphertext, string appConnectionId, string purpose) =>
        ForSecret(appConnectionId, purpose).Unprotect(ciphertext);

    private IDataProtector ForSecret(string appConnectionId, string purpose) =>
        _root.CreateProtector(appConnectionId.Trim(), purpose.Trim().ToLowerInvariant());
}
