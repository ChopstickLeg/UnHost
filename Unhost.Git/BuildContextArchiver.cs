using System.Formats.Tar;
using System.Text.RegularExpressions;

namespace Unhost.Git;

public static class BuildContextArchiver
{
    public static async Task<string> CreateTarArchiveAsync(
        string repoRootDirectory,
        string buildContext,
        string dockerfilePath,
        string outputTarPath,
        CancellationToken cancellationToken)
    {
        var fullRepoRoot = EnsureTrailingSeparator(Path.GetFullPath(repoRootDirectory));
        var contextDir = buildContext == "."
            ? Path.GetFullPath(repoRootDirectory)
            : Path.GetFullPath(Path.Combine(repoRootDirectory, buildContext.Replace('/', Path.DirectorySeparatorChar)));

        if (!IsWithinRoot(contextDir, fullRepoRoot) || !Directory.Exists(contextDir))
            throw new GitOperationException(422, $"Build context directory '{buildContext}' was not found in the checked-out repository.");

        // Ensure buildContext itself is not a symlink escaping the repository.
        VerifyNoEscapingSymlink(repoRootDirectory, contextDir, fullRepoRoot, $"Build context '{buildContext}'");

        var fullContextRoot = EnsureTrailingSeparator(contextDir);
        var fullDockerfilePath = Path.GetFullPath(
            Path.Combine(contextDir, dockerfilePath.Replace('/', Path.DirectorySeparatorChar)));

        if (!IsWithinRoot(fullDockerfilePath, fullContextRoot) || !File.Exists(fullDockerfilePath))
            throw new GitOperationException(422, $"Dockerfile '{dockerfilePath}' was not found in build context '{buildContext}'.");

        VerifyNoEscapingSymlink(contextDir, fullDockerfilePath, fullContextRoot, $"Dockerfile '{dockerfilePath}'");

        var ignoreRules = LoadDockerIgnoreRules(contextDir, fullDockerfilePath);

        await using var fileStream = new FileStream(
            outputTarPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 64 * 1024,
            useAsync: true);
        await using var tarWriter = new TarWriter(fileStream, TarEntryFormat.Pax, leaveOpen: true);

        await WriteDirectoryEntriesAsync(
            tarWriter,
            contextDir,
            fullContextRoot,
            dockerfilePath,
            ignoreRules,
            cancellationToken);

        return outputTarPath;
    }

    private static async Task WriteDirectoryEntriesAsync(
        TarWriter tarWriter,
        string currentDir,
        string fullContextRoot,
        string dockerfilePath,
        IReadOnlyList<DockerIgnoreRule> ignoreRules,
        CancellationToken cancellationToken)
    {
        var entries = new DirectoryInfo(currentDir)
            .EnumerateFileSystemInfos()
            .OrderBy(e => e.Name, StringComparer.Ordinal);

        foreach (var entry in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var fullPath = entry.FullName;
            var relativePath = Path.GetRelativePath(fullContextRoot, fullPath).Replace('\\', '/');
            var isDirectory = (entry.Attributes & FileAttributes.Directory) != 0;
            var isSymlink = entry.LinkTarget is not null || (entry.Attributes & FileAttributes.ReparsePoint) != 0;

            var isDockerfileOrParent = !isSymlink && IsDockerfileOrAncestor(relativePath, dockerfilePath, isDirectory);
            var entryIgnored = !isDockerfileOrParent && IsIgnored(relativePath, ignoreRules);
            var traverseForNegations = isDirectory && !isSymlink && entryIgnored &&
                CanContainNegatedDescendant(relativePath, ignoreRules);
            if (entryIgnored && !traverseForNegations)
                continue;

            if (isSymlink)
            {
                // Always emit symlink metadata without dereferencing host filesystem targets.
                var linkTarget = entry.LinkTarget;
                if (string.IsNullOrEmpty(linkTarget))
                    continue;

                var symlinkEntry = new PaxTarEntry(TarEntryType.SymbolicLink, relativePath)
                {
                    LinkName = linkTarget
                };
                await tarWriter.WriteEntryAsync(symlinkEntry, cancellationToken);
                continue;
            }

            if (isDirectory)
            {
                if (!entryIgnored)
                {
                    var dirEntry = new PaxTarEntry(TarEntryType.Directory, relativePath + "/");
                    ApplyUnixMode(dirEntry, fullPath, isDirectory: true);
                    await tarWriter.WriteEntryAsync(dirEntry, cancellationToken);
                }

                await WriteDirectoryEntriesAsync(
                    tarWriter,
                    fullPath,
                    fullContextRoot,
                    dockerfilePath,
                    ignoreRules,
                    cancellationToken);
            }
            else
            {
                await using var dataStream = new FileStream(
                    fullPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.Read,
                    bufferSize: 64 * 1024,
                    useAsync: true);
                var fileEntry = new PaxTarEntry(TarEntryType.RegularFile, relativePath)
                {
                    DataStream = dataStream
                };
                ApplyUnixMode(fileEntry, fullPath, isDirectory: false);
                await tarWriter.WriteEntryAsync(fileEntry, cancellationToken);
            }
        }
    }

    private static void ApplyUnixMode(TarEntry entry, string path, bool isDirectory)
    {
        if (OperatingSystem.IsWindows())
            return;

        try
        {
            entry.Mode = File.GetUnixFileMode(path);
        }
        catch
        {
            entry.Mode = isDirectory
                ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                  UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                  UnixFileMode.OtherRead | UnixFileMode.OtherExecute
                : UnixFileMode.UserRead | UnixFileMode.UserWrite |
                  UnixFileMode.GroupRead | UnixFileMode.OtherRead;
        }
    }

    private static void VerifyNoEscapingSymlink(string baseDir, string targetPath, string rootWithSeparator, string label)
    {
        var relative = Path.GetRelativePath(baseDir, targetPath);
        if (relative == ".")
            return;

        var segments = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        var probe = baseDir;
        foreach (var segment in segments)
        {
            probe = Path.Combine(probe, segment);
            FileSystemInfo? info = Directory.Exists(probe)
                ? new DirectoryInfo(probe)
                : File.Exists(probe)
                    ? new FileInfo(probe)
                    : null;
            if (info is null)
                break;

            if (info.LinkTarget is not null)
            {
                var resolved = info.ResolveLinkTarget(returnFinalTarget: true);
                if (resolved is null || !IsWithinRoot(Path.GetFullPath(resolved.FullName), rootWithSeparator))
                    throw new GitOperationException(422, $"{label} resolves to a symlink outside the repository.");
            }
        }
    }

    private static bool IsWithinRoot(string fullPath, string rootWithSeparator)
    {
        var normalized = Path.GetFullPath(fullPath);
        var rootWithoutSeparator = rootWithSeparator.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return string.Equals(normalized, rootWithoutSeparator, StringComparison.Ordinal) ||
               normalized.StartsWith(rootWithSeparator, StringComparison.Ordinal);
    }

    private static string EnsureTrailingSeparator(string path) =>
        path.EndsWith(Path.DirectorySeparatorChar) ? path : path + Path.DirectorySeparatorChar;

    private static bool IsDockerfileOrAncestor(string relativePath, string dockerfilePath, bool isDirectory)
    {
        if (string.Equals(relativePath, dockerfilePath, StringComparison.Ordinal))
            return true;
        if (isDirectory && dockerfilePath.StartsWith(relativePath + "/", StringComparison.Ordinal))
            return true;
        return false;
    }

    private static IReadOnlyList<DockerIgnoreRule> LoadDockerIgnoreRules(string contextDir, string fullDockerfilePath)
    {
        var dockerfileSpecificIgnore = fullDockerfilePath + ".dockerignore";
        var rootIgnore = Path.Combine(contextDir, ".dockerignore");
        var ignoreFile = PathExistsOrSymlink(dockerfileSpecificIgnore)
            ? dockerfileSpecificIgnore
            : rootIgnore;

        var rules = new List<DockerIgnoreRule>
        {
            // Exclude .git metadata by default to keep build contexts lean and fast.
            CompileRule(".git", negated: false)
        };

        if (!PathExistsOrSymlink(ignoreFile))
            return rules;

        var info = new FileInfo(ignoreFile);
        if (info.LinkTarget is not null || (info.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new GitOperationException(422, $"{Path.GetFileName(ignoreFile)} cannot be a symlink.");

        if (info.Length > 256 * 1024)
            throw new GitOperationException(422, $"{Path.GetFileName(ignoreFile)} exceeds the 256 KiB size limit.");

        foreach (var rawLine in File.ReadLines(ignoreFile))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;

            var negated = line.StartsWith('!');
            if (negated)
                line = line[1..].Trim();
            if (line.Length == 0)
                continue;

            line = line.Replace('\\', '/').TrimStart('/');
            if (line.StartsWith("./", StringComparison.Ordinal))
                line = line[2..];
            line = line.TrimEnd('/');
            if (line.Length == 0)
                continue;

            rules.Add(CompileRule(line, negated));
        }

        return rules;
    }

    private static bool PathExistsOrSymlink(string path) =>
        File.Exists(path) || new FileInfo(path).LinkTarget is not null;

    private static bool IsIgnored(string relativePath, IReadOnlyList<DockerIgnoreRule> rules)
    {
        var ignored = false;
        foreach (var rule in rules)
        {
            if (rule.Matches(relativePath))
                ignored = !rule.Negated;
        }

        return ignored;
    }

    private static bool CanContainNegatedDescendant(string dirRelativePath, IReadOnlyList<DockerIgnoreRule> rules)
    {
        foreach (var rule in rules)
        {
            if (rule.Negated && rule.MatchesAncestorDirectory(dirRelativePath))
                return true;
        }

        return false;
    }

    private static DockerIgnoreRule CompileRule(string pattern, bool negated)
    {
        var matcher = CompileGlobRegex(pattern, matchDescendants: true);
        Regex[]? ancestorMatchers = null;
        if (negated)
        {
            var segments = pattern.Split('/');
            var list = new List<Regex>();
            for (var i = 0; i < segments.Length; i++)
            {
                if (segments[i] == "**")
                {
                    if (i == 0)
                    {
                        list.Add(new Regex("^.*$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking));
                    }
                    else
                    {
                        var prefixBeforeDoubleStar = string.Join('/', segments[..i]);
                        list.Add(CompileGlobRegex(prefixBeforeDoubleStar, matchDescendants: true));
                    }
                    break;
                }

                if (i < segments.Length - 1)
                {
                    var prefix = string.Join('/', segments[..(i + 1)]);
                    list.Add(CompileGlobRegex(prefix, matchDescendants: false));
                }
            }

            if (list.Count > 0)
                ancestorMatchers = list.ToArray();
        }

        return new DockerIgnoreRule(pattern, negated, matcher, ancestorMatchers);
    }

    private static Regex CompileGlobRegex(string pattern, bool matchDescendants)
    {
        var sb = new System.Text.StringBuilder("^");
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            if (c == '*')
            {
                if (i + 1 < pattern.Length && pattern[i + 1] == '*')
                {
                    i++;
                    if (i + 1 < pattern.Length && pattern[i + 1] == '/')
                    {
                        i++;
                        sb.Append("(?:.*/)?");
                    }
                    else
                    {
                        sb.Append(".*");
                    }
                }
                else
                {
                    sb.Append("[^/]*");
                }
            }
            else if (c == '?')
            {
                sb.Append("[^/]");
            }
            else if (c == '[')
            {
                var closeIdx = FindClosingBracket(pattern, i + 1);
                if (closeIdx < 0)
                {
                    sb.Append(@"\[");
                }
                else
                {
                    var classBody = pattern[(i + 1)..closeIdx];
                    sb.Append('[');
                    var start = 0;
                    if (classBody.Length > 0 && classBody[0] is '^' or '!')
                    {
                        sb.Append('^');
                        start = 1;
                    }
                    for (var j = start; j < classBody.Length; j++)
                    {
                        var ch = classBody[j];
                        if (ch == '\\' && j + 1 < classBody.Length)
                        {
                            sb.Append(Regex.Escape(classBody[++j].ToString()));
                        }
                        else if (ch is '\\' or '[')
                        {
                            sb.Append('\\').Append(ch);
                        }
                        else if (ch == ']' && j == start)
                        {
                            sb.Append(@"\]");
                        }
                        else
                        {
                            sb.Append(ch);
                        }
                    }
                    sb.Append(']');
                    i = closeIdx;
                }
            }
            else
            {
                sb.Append(Regex.Escape(c.ToString()));
            }
        }

        sb.Append(matchDescendants ? "(?:/.*)?$" : "$");
        return new Regex(sb.ToString(), RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    }

    private static int FindClosingBracket(string pattern, int startIndex)
    {
        var i = startIndex;
        if (i < pattern.Length && pattern[i] is '^' or '!')
            i++;
        if (i < pattern.Length && pattern[i] == ']')
            i++;
        for (; i < pattern.Length; i++)
        {
            if (pattern[i] == '\\' && i + 1 < pattern.Length)
            {
                i++;
                continue;
            }
            if (pattern[i] == ']')
                return i;
        }
        return -1;
    }

    private sealed record DockerIgnoreRule(string Pattern, bool Negated, Regex Matcher, Regex[]? AncestorMatchers)
    {
        public bool Matches(string relativePath) => Matcher.IsMatch(relativePath);

        public bool MatchesAncestorDirectory(string dirRelativePath)
        {
            if (AncestorMatchers is null)
                return false;
            foreach (var ancestor in AncestorMatchers)
            {
                if (ancestor.IsMatch(dirRelativePath))
                    return true;
            }
            return false;
        }
    }
}
