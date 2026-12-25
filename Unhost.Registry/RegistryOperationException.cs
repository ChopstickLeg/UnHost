namespace Unhost.Registry;

public sealed class RegistryOperationException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}
