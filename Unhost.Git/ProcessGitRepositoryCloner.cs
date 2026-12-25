using System.Diagnostics;
using System.Text;

namespace Unhost.Git;

public sealed class ProcessGitRepositoryCloner : IGitRepositoryCloner
{
    private const int MaxDiagnosticChars = 64 * 1024;
    private const int MaxLineChars = 16 * 1024;

    public async Task<string> CloneAndResolveCommitAsync(
        GitCloneRequest request,
        Func<string, Task> onLogLine,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(request.DestinationDirectory);

        await onLogLine($"Cloning {request.RepositoryUrl} (ref: {request.GitRef})...");

        await RunGitAsync(request, ["init", "--quiet", request.DestinationDirectory], null, cancellationToken);
        await RunGitAsync(request, ["-C", request.DestinationDirectory, "remote", "add", "origin", "--", request.RepositoryUrl], null, cancellationToken);

        var checkoutTarget = "FETCH_HEAD";
        var shallowResult = await RunGitRawAsync(
            request,
            ["-C", request.DestinationDirectory, "fetch", "--depth=1", "--no-tags", "--progress", "origin", "--", request.GitRef],
            onLogLine,
            cancellationToken);

        if (shallowResult.ExitCode != 0)
        {
            if (GitBuildValidation.LooksLikeCommitSha(request.GitRef))
            {
                await onLogLine($"Direct fetch for commit '{request.GitRef}' was not supported by the remote; fetching branch history to resolve revision...");
                var fullFetch = await RunGitRawAsync(
                    request,
                    ["-C", request.DestinationDirectory, "fetch", "--no-tags", "--progress", "origin"],
                    onLogLine,
                    cancellationToken);

                if (fullFetch.ExitCode != 0)
                {
                    throw new GitOperationException(422, ClassifyGitFailure(fullFetch.CombinedOutput, request.GitRef));
                }

                checkoutTarget = request.GitRef;
            }
            else
            {
                throw new GitOperationException(422, ClassifyGitFailure(shallowResult.CombinedOutput, request.GitRef));
            }
        }

        var checkout = await RunGitRawAsync(
            request,
            ["-C", request.DestinationDirectory, "checkout", "--force", "--detach", checkoutTarget],
            onLogLine,
            cancellationToken);
        if (checkout.ExitCode != 0)
        {
            throw new GitOperationException(422, ClassifyGitFailure(checkout.CombinedOutput, request.GitRef));
        }

        var revParse = await RunGitRawAsync(
            request,
            ["-C", request.DestinationDirectory, "rev-parse", "--verify", "HEAD"],
            null,
            cancellationToken);
        if (revParse.ExitCode != 0)
        {
            throw new GitOperationException(422, "Could not resolve the checked-out Git commit SHA.");
        }

        var commit = revParse.StandardOutput.Trim().ToLowerInvariant();
        if (!GitBuildValidation.IsFullCommitSha(commit))
        {
            throw new GitOperationException(502, "Git returned an unexpected commit SHA format.");
        }

        await onLogLine($"Checked out commit {commit}.");
        return commit;
    }

    private static async Task RunGitAsync(
        GitCloneRequest request,
        string[] args,
        Func<string, Task>? onLogLine,
        CancellationToken cancellationToken)
    {
        var result = await RunGitRawAsync(request, args, onLogLine, cancellationToken);
        if (result.ExitCode != 0)
        {
            throw new GitOperationException(422, ClassifyGitFailure(result.CombinedOutput, request.GitRef));
        }
    }

    private static async Task<GitProcessResult> RunGitRawAsync(
        GitCloneRequest request,
        string[] args,
        Func<string, Task>? onLogLine,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "git",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (var arg in args)
            startInfo.ArgumentList.Add(arg);

        // Lock down Git environment so no host config, credential helper, hooks, or non-HTTPS protocols run.
        startInfo.Environment["GIT_TERMINAL_PROMPT"] = "0";
        startInfo.Environment["GIT_LFS_SKIP_SMUDGE"] = "1";
        startInfo.Environment["GIT_ALLOW_PROTOCOL"] = request.IsLoopbackHttp ? "http" : "https";
        startInfo.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        startInfo.Environment["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";

        var configEntries = new List<(string Key, string Value)>
        {
            ("core.hooksPath", OperatingSystem.IsWindows() ? "NUL" : "/dev/null"),
            ("credential.helper", string.Empty),
            ("protocol.version", "2")
        };

        if (!string.IsNullOrEmpty(request.Token) && !string.IsNullOrEmpty(request.Username))
        {
            // Scope the Basic auth header to the exact repository origin AND disable HTTP redirects
            // so Git can never replay the Authorization header to a redirected cross-origin host.
            var basicValue = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{request.Username}:{request.Token}"));
            var originScope = request.RepositoryOrigin.TrimEnd('/') + "/";
            configEntries.Add(("http.followRedirects", "false"));
            configEntries.Add(($"http.{originScope}.extraHeader", $"Authorization: Basic {basicValue}"));
        }

        startInfo.Environment["GIT_CONFIG_COUNT"] = configEntries.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        for (var i = 0; i < configEntries.Count; i++)
        {
            startInfo.Environment[$"GIT_CONFIG_KEY_{i}"] = configEntries[i].Key;
            startInfo.Environment[$"GIT_CONFIG_VALUE_{i}"] = configEntries[i].Value;
        }

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
                throw new GitOperationException(503, "Could not start the git process on the builder.");
        }
        catch (System.ComponentModel.Win32Exception)
        {
            throw new GitOperationException(503, "Git is not installed on the UnHost builder host.");
        }

        // Close stdin immediately so git can never block waiting for interactive input.
        process.StandardInput.Close();

        var stdoutBuilder = new StringBuilder();
        var stderrBuilder = new StringBuilder();

        using var cancelRegistration = cancellationToken.Register(() =>
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch
            {
                // Ignore race with process exit.
            }
        });

        var stdoutTask = ReadStreamLinesAsync(process.StandardOutput, stdoutBuilder, onLogLine, cancellationToken);
        var stderrTask = ReadStreamLinesAsync(process.StandardError, stderrBuilder, onLogLine, cancellationToken);

        await Task.WhenAll(stdoutTask, stderrTask, process.WaitForExitAsync(cancellationToken));

        var stdout = stdoutBuilder.ToString();
        var stderr = stderrBuilder.ToString();
        var combined = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
        return new GitProcessResult(process.ExitCode, stdout, combined);
    }

    private static async Task ReadStreamLinesAsync(
        StreamReader reader,
        StringBuilder buffer,
        Func<string, Task>? onLogLine,
        CancellationToken cancellationToken)
    {
        var lineBuffer = new StringBuilder();
        var lineTruncated = false;
        var chunk = new char[1024];
        while (true)
        {
            int read;
            try
            {
                read = await reader.ReadAsync(chunk.AsMemory(), cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (read == 0)
                break;

            for (var i = 0; i < read; i++)
            {
                var ch = chunk[i];
                if (ch is '\n' or '\r')
                {
                    if (lineBuffer.Length > 0)
                    {
                        var line = lineTruncated ? lineBuffer.ToString() + " [line truncated]" : lineBuffer.ToString();
                        lineBuffer.Clear();
                        lineTruncated = false;
                        AppendBoundedDiagnostic(buffer, line);
                        if (onLogLine is not null)
                            await onLogLine(line);
                    }
                }
                else if (lineBuffer.Length < MaxLineChars)
                {
                    lineBuffer.Append(ch);
                }
                else
                {
                    lineTruncated = true;
                }
            }
        }

        if (lineBuffer.Length > 0)
        {
            var line = lineTruncated ? lineBuffer.ToString() + " [line truncated]" : lineBuffer.ToString();
            AppendBoundedDiagnostic(buffer, line);
            if (onLogLine is not null)
                await onLogLine(line);
        }
    }

    private static void AppendBoundedDiagnostic(StringBuilder buffer, string line)
    {
        var remaining = MaxDiagnosticChars - buffer.Length;
        if (remaining <= 0)
            return;
        if (line.Length + 1 <= remaining)
        {
            buffer.AppendLine(line);
        }
        else
        {
            buffer.Append(line.AsSpan(0, remaining));
        }
    }

    private static string ClassifyGitFailure(string output, string gitRef)
    {
        if ((output.Contains("redirect", StringComparison.OrdinalIgnoreCase) &&
             output.Contains("followRedirects", StringComparison.OrdinalIgnoreCase)) ||
            output.Contains("returned error: 301", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("returned error: 302", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("returned error: 303", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("returned error: 307", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("returned error: 308", StringComparison.OrdinalIgnoreCase))
        {
            return "Git server redirected an authenticated request. Use the canonical repository URL.";
        }

        if (output.Contains("Authentication failed", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("returned error: 401", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("could not read Username", StringComparison.OrdinalIgnoreCase))
        {
            return "Git authentication failed. Verify the repository URL and credentials.";
        }

        if (output.Contains("returned error: 403", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("access denied", StringComparison.OrdinalIgnoreCase))
        {
            return "Git server denied access to the repository. Verify that the credentials have read access.";
        }

        if (output.Contains("not found", StringComparison.OrdinalIgnoreCase) &&
            output.Contains("repository", StringComparison.OrdinalIgnoreCase))
        {
            return "Git repository was not found or requires authentication.";
        }

        if (output.Contains("couldn't find remote ref", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("not a valid object name", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("did not match any file(s) known to git", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("pathspec", StringComparison.OrdinalIgnoreCase))
        {
            return $"Git revision '{gitRef}' was not found in the repository.";
        }

        if (output.Contains("Could not resolve host", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("Failed to connect", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("Connection refused", StringComparison.OrdinalIgnoreCase))
        {
            return "Could not connect to the Git server. Verify the repository URL and network reachability.";
        }

        if (output.Contains("SSL certificate", StringComparison.OrdinalIgnoreCase) ||
            output.Contains("certificate verify failed", StringComparison.OrdinalIgnoreCase))
        {
            return "TLS certificate verification failed while connecting to the Git server.";
        }

        return "Git clone failed. Check the build logs for details.";
    }

    private readonly record struct GitProcessResult(int ExitCode, string StandardOutput, string CombinedOutput);
}
