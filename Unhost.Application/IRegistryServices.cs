namespace Unhost.Application;

public interface IRegistrySecretProtector
{
    string Protect(string plaintext, string credentialId, string serverAddress);
    string Unprotect(string ciphertext, string credentialId, string serverAddress);
}
