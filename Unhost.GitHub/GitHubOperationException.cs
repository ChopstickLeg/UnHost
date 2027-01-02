namespace Unhost.GitHub;

public sealed class GitHubOperationException(int statusCode, string message, Exception? innerException = null)
    : Exception(message, innerException)
{
    public int StatusCode { get; } = statusCode;
}
