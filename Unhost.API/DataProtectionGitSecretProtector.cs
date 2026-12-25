using Microsoft.AspNetCore.DataProtection;
using Unhost.Application;

namespace Unhost.API;

internal sealed class DataProtectionGitSecretProtector(IDataProtectionProvider provider) : IGitSecretProtector
{
    private readonly IDataProtector _root = provider.CreateProtector("UnHost.GitSources.v1");

    public string Protect(string plaintext, string swarmId, string applicationName, string repositoryOrigin) =>
        ForSource(swarmId, applicationName, repositoryOrigin).Protect(plaintext);

    public string Unprotect(string ciphertext, string swarmId, string applicationName, string repositoryOrigin) =>
        ForSource(swarmId, applicationName, repositoryOrigin).Unprotect(ciphertext);

    private IDataProtector ForSource(string swarmId, string applicationName, string repositoryOrigin) =>
        _root.CreateProtector(swarmId, applicationName, repositoryOrigin.Trim().ToLowerInvariant());
}
