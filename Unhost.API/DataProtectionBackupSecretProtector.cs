using Microsoft.AspNetCore.DataProtection;
using Unhost.Application;

namespace Unhost.API;

internal sealed class DataProtectionBackupSecretProtector(IDataProtectionProvider provider) : IBackupSecretProtector
{
    private readonly IDataProtector _root = provider.CreateProtector("UnHost.BackupLocations.v1");

    public string Protect(string plaintext, string locationId, string bucket, string? endpointUrl) =>
        ForLocation(locationId, bucket, endpointUrl).Protect(plaintext);

    public string Unprotect(string ciphertext, string locationId, string bucket, string? endpointUrl) =>
        ForLocation(locationId, bucket, endpointUrl).Unprotect(ciphertext);

    private IDataProtector ForLocation(string locationId, string bucket, string? endpointUrl) =>
        _root.CreateProtector(locationId, bucket, endpointUrl ?? string.Empty);
}
