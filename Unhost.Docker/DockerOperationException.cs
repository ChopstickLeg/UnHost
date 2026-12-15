namespace Unhost.Docker;

public sealed class DockerOperationException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}
