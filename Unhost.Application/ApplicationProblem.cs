namespace Unhost.Application;

public sealed class ApplicationProblem(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}
