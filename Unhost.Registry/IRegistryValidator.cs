namespace Unhost.Registry;

public readonly record struct RegistryValidationOutcome(bool Verified, string Message);

public interface IRegistryValidator
{
    Task<RegistryValidationOutcome> ValidateAsync(
        string serverAddress,
        string username,
        string secret,
        CancellationToken cancellationToken);
}
