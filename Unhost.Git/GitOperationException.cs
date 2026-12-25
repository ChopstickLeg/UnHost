namespace Unhost.Git;

public sealed class GitOperationException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}
