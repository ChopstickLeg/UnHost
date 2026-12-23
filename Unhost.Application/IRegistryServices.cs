namespace Unhost.Application;

public interface IRegistrySecretProtector
{
    string Protect(string plaintext, string credentialId, string serverAddress);
    string Unprotect(string ciphertext, string credentialId, string serverAddress);
}

public readonly record struct RegistryValidationOutcome(bool Verified, string Message);

public interface IRegistryValidator
{
    Task<RegistryValidationOutcome> ValidateAsync(
        string serverAddress,
        string username,
        string secret,
        CancellationToken cancellationToken);
}
