using Microsoft.AspNetCore.DataProtection;
using Unhost.Application;
using Unhost.Registry;

namespace Unhost.API;

internal sealed class DataProtectionRegistrySecretProtector(IDataProtectionProvider provider) : IRegistrySecretProtector
{
    private readonly IDataProtector _root = provider.CreateProtector("UnHost.RegistryCredentials.v1");

    public string Protect(string plaintext, string credentialId, string serverAddress) =>
        ForCredential(credentialId, serverAddress).Protect(plaintext);

    public string Unprotect(string ciphertext, string credentialId, string serverAddress) =>
        ForCredential(credentialId, serverAddress).Unprotect(ciphertext);

    private IDataProtector ForCredential(string credentialId, string serverAddress) =>
        _root.CreateProtector(credentialId, RegistryAddress.CanonicalHost(serverAddress));
}
