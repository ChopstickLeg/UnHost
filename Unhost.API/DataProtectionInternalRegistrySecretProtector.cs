using Microsoft.AspNetCore.DataProtection;
using Unhost.Application;

namespace Unhost.API;

internal sealed class DataProtectionInternalRegistrySecretProtector(IDataProtectionProvider provider)
    : IInternalRegistrySecretProtector
{
    private readonly IDataProtector _protector = provider.CreateProtector("UnHost.InternalRegistry.v1");

    public string Protect(string plaintext) => _protector.Protect(plaintext);

    public string Unprotect(string ciphertext) => _protector.Unprotect(ciphertext);
}
