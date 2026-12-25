using System.Formats.Tar;
using System.Net;
using System.Text;
using Unhost.Application;
using Unhost.Docker;
using Unhost.Docker.Models;
using Unhost.Git;

namespace Unhost.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class GitBuildTests
{
    [Theory]
    [InlineData("https://github.com/org/app.git", "https://github.com/org/app.git", "https://github.com", false)]
    [InlineData("https://GIT.EXAMPLE.COM:8443/team/service/", "https://git.example.com:8443/team/service", "https://git.example.com:8443", false)]
    [InlineData("http://127.0.0.1:9000/repo.git", "http://127.0.0.1:9000/repo.git", "http://127.0.0.1:9000", true)]
    [InlineData("http://localhost:8080/org/app", "http://localhost:8080/org/app", "http://localhost:8080", true)]
    public void ValidateRepositoryUrl_AcceptsHttpsAndLoopbackHttp(
        string input, string expectedUrl, string expectedOrigin, bool expectedLoopback)
    {
        var result = GitBuildValidation.ValidateRepositoryUrl(input);
        Assert.Equal(expectedUrl, result.Url);
        Assert.Equal(expectedOrigin, result.Origin);
        Assert.Equal(expectedLoopback, result.IsLoopbackHttp);
    }

    [Theory]
    [InlineData("")]
    [InlineData("http://github.com/org/repo.git")]
    [InlineData("ssh://git@github.com/org/repo.git")]
    [InlineData("git://github.com/org/repo.git")]
    [InlineData("file:///etc/passwd")]
    [InlineData("https://user:secret@github.com/org/repo.git")]
    [InlineData("https://token@github.com/org/repo.git")]
    [InlineData("https://github.com/org/repo.git?token=abc")]
    [InlineData("https://github.com/org/repo.git#main")]
    [InlineData("https://github.com/")]
    [InlineData("https://github.com/org/../repo.git")]
    public void ValidateRepositoryUrl_RejectsUnsafeOrInvalidUrls(string input)
    {
        var ex = Assert.Throws<GitOperationException>(() => GitBuildValidation.ValidateRepositoryUrl(input));
        Assert.Equal(400, ex.StatusCode);
    }

    [Theory]
    [InlineData("main")]
    [InlineData("feature/9_git_builds")]
    [InlineData("v1.2.3")]
    [InlineData("a1b2c3d")]
    [InlineData("0123456789abcdef0123456789abcdef01234567")]
    public void ValidateGitRef_AcceptsValidRefs(string gitRef)
    {
        Assert.Equal(gitRef, GitBuildValidation.ValidateGitRef(gitRef));
    }

    [Theory]
    [InlineData("--upload-pack=evil")]
    [InlineData("-c")]
    [InlineData("main..other")]
    [InlineData("HEAD@{1}")]
    [InlineData("main~1")]
    [InlineData("main^")]
    [InlineData("refs/heads/main.lock")]
    [InlineData("branch with space")]
    [InlineData("main\ninjected")]
    public void ValidateGitRef_RejectsOptionInjectionAndInvalidSyntax(string gitRef)
    {
        var ex = Assert.Throws<GitOperationException>(() => GitBuildValidation.ValidateGitRef(gitRef));
        Assert.Equal(400, ex.StatusCode);
    }

    [Theory]
    [InlineData("Dockerfile", "Dockerfile")]
    [InlineData("./docker/Dockerfile.prod", "docker/Dockerfile.prod")]
    public void ValidateDockerfilePath_NormalizesRelativePaths(string input, string expected)
    {
        Assert.Equal(expected, GitBuildValidation.ValidateDockerfilePath(input));
    }

    [Theory]
    [InlineData("/etc/passwd")]
    [InlineData("../Dockerfile")]
    [InlineData("sub/../../Dockerfile")]
    [InlineData(@"docker\Dockerfile")]
    [InlineData(".")]
    public void ValidateDockerfilePath_RejectsTraversalAndAbsolutePaths(string input)
    {
        var ex = Assert.Throws<GitOperationException>(() => GitBuildValidation.ValidateDockerfilePath(input));
        Assert.Equal(400, ex.StatusCode);
    }

    [Theory]
    [InlineData("ghcr.io/org/my-app")]
    [InlineData("localhost:5000/my-app")]
    [InlineData("127.0.0.1:5000/team/service")]
    [InlineData("myorg/app")]
    public void ValidateTargetRepository_AcceptsTaglessRepositories(string repo)
    {
        Assert.Equal(repo, GitBuildValidation.ValidateTargetRepository(repo));
    }

    [Theory]
    [InlineData("ghcr.io/org/my-app:latest")]
    [InlineData("localhost:5000/my-app:v1")]
    [InlineData("ghcr.io/org/my-app@sha256:1111111111111111111111111111111111111111111111111111111111111111")]
    [InlineData("ghcr.io/Org/MyApp")]
    [InlineData("")]
    public void ValidateTargetRepository_RejectsTagsDigestsAndInvalidNames(string repo)
    {
        var ex = Assert.Throws<GitOperationException>(() => GitBuildValidation.ValidateTargetRepository(repo));
        Assert.Equal(400, ex.StatusCode);
    }

    [Fact]
    public void SecretRedactor_ScrubsRawEncodedBasicAuthAndEmbeddedCredentials()
    {
        const string gitUser = "git-bot";
        const string gitToken = "ghp_SuperSecret+Token/123=";
        const string regUser = "reg-bot";
        const string regPass = "reg_Pass!Word#456";

        var redactor = new SecretRedactor();
        redactor.AddBasicCredentials(gitUser, gitToken);
        redactor.AddBasicCredentials(regUser, regPass);

        var basicGit = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{gitUser}:{gitToken}"));
        var basicReg = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{regUser}:{regPass}"));
        var urlEncodedToken = Uri.EscapeDataString(gitToken);

        var raw = $"Cloning https://other:inlinepass@example.com/r.git token={gitToken} enc={urlEncodedToken} " +
            $"Authorization: Basic {basicGit} X-Reg={basicReg} reg={regPass} Authorization: Bearer leaked.jwt.token";

        var redacted = redactor.Redact(raw);
        Assert.DoesNotContain(gitToken, redacted, StringComparison.Ordinal);
        Assert.DoesNotContain(urlEncodedToken, redacted, StringComparison.Ordinal);
        Assert.DoesNotContain(basicGit, redacted, StringComparison.Ordinal);
        Assert.DoesNotContain(regPass, redacted, StringComparison.Ordinal);
        Assert.DoesNotContain(basicReg, redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("inlinepass", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("leaked.jwt.token", redacted, StringComparison.Ordinal);
        Assert.Contains("[REDACTED]", redacted, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BuildContextArchiver_HonorsDockerIgnoreAndDoesNotDereferenceExternalSymlinks()
    {
        var root = Path.Combine(Path.GetTempPath(), "unhost-tar-test", Guid.NewGuid().ToString("N"));
        var outsideFile = Path.Combine(Path.GetTempPath(), $"unhost-outside-{Guid.NewGuid():N}.txt");
        try
        {
            Directory.CreateDirectory(Path.Combine(root, ".git"));
            Directory.CreateDirectory(Path.Combine(root, "ignored"));
            Directory.CreateDirectory(Path.Combine(root, "app"));
            await File.WriteAllTextAsync(outsideFile, "HOST-SECRET-DO-NOT-ARCHIVE");
            await File.WriteAllTextAsync(Path.Combine(root, ".git", "HEAD"), "ref: refs/heads/main");
            await File.WriteAllTextAsync(Path.Combine(root, ".dockerignore"), "ignored/\n*.tmp\n!ignored/keep.txt\nsecrets[0-9].json\nkeep[!0-9].txt\n");
            await File.WriteAllTextAsync(Path.Combine(root, "Dockerfile"), "FROM scratch\nCOPY . /\n");
            await File.WriteAllTextAsync(Path.Combine(root, "skip.tmp"), "ignore me");
            await File.WriteAllTextAsync(Path.Combine(root, "secrets1.json"), "ignore secret digit");
            await File.WriteAllTextAsync(Path.Combine(root, "secretsA.json"), "keep non-digit");
            await File.WriteAllTextAsync(Path.Combine(root, "keepX.txt"), "ignore non-digit");
            await File.WriteAllTextAsync(Path.Combine(root, "keep9.txt"), "keep digit");
            await File.WriteAllTextAsync(Path.Combine(root, "ignored", "drop.txt"), "drop");
            await File.WriteAllTextAsync(Path.Combine(root, "ignored", "keep.txt"), "keep");
            await File.WriteAllTextAsync(Path.Combine(root, "app", "hello.txt"), "hello");
            File.CreateSymbolicLink(Path.Combine(root, "app", "escape-link"), outsideFile);

            var tarPath = Path.Combine(root, "..", $"ctx-{Guid.NewGuid():N}.tar");
            try
            {
                await BuildContextArchiver.CreateTarArchiveAsync(root, ".", "Dockerfile", tarPath, CancellationToken.None);

                var entries = new Dictionary<string, (TarEntryType Type, string? Content, string? LinkName)>(StringComparer.Ordinal);
                await using (var fs = File.OpenRead(tarPath))
                using (var reader = new TarReader(fs))
                {
                    while (await reader.GetNextEntryAsync() is { } entry)
                    {
                        string? content = null;
                        if (entry.EntryType == TarEntryType.RegularFile && entry.DataStream is not null)
                        {
                            using var sr = new StreamReader(entry.DataStream, Encoding.UTF8, leaveOpen: true);
                            content = await sr.ReadToEndAsync();
                        }
                        entries[entry.Name] = (entry.EntryType, content, entry.LinkName);
                    }
                }

                Assert.Contains("Dockerfile", entries.Keys);
                Assert.Contains("app/hello.txt", entries.Keys);
                Assert.Contains("ignored/keep.txt", entries.Keys);
                Assert.Contains("secretsA.json", entries.Keys);
                Assert.Contains("keep9.txt", entries.Keys);
                Assert.DoesNotContain(".git/HEAD", entries.Keys);
                Assert.DoesNotContain("skip.tmp", entries.Keys);
                Assert.DoesNotContain("secrets1.json", entries.Keys);
                Assert.DoesNotContain("keepX.txt", entries.Keys);
                Assert.DoesNotContain("ignored/drop.txt", entries.Keys);

                // Symlink must be preserved as a SymbolicLink entry and never dereference the host file contents.
                Assert.True(entries.TryGetValue("app/escape-link", out var symlink));
                Assert.Equal(TarEntryType.SymbolicLink, symlink.Type);
                Assert.Null(symlink.Content);
                Assert.Equal(outsideFile, symlink.LinkName);
            }
            finally
            {
                if (File.Exists(tarPath)) File.Delete(tarPath);
            }
        }
        finally
        {
            if (File.Exists(outsideFile)) File.Delete(outsideFile);
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task BuildContextArchiver_RejectsSymlinkDockerfileEscapingContext()
    {
        var root = Path.Combine(Path.GetTempPath(), "unhost-tar-escape", Guid.NewGuid().ToString("N"));
        var outsideFile = Path.Combine(Path.GetTempPath(), $"unhost-outside-df-{Guid.NewGuid():N}");
        var tarPath = Path.Combine(Path.GetTempPath(), $"unhost-escape-{Guid.NewGuid():N}.tar");
        try
        {
            Directory.CreateDirectory(root);
            await File.WriteAllTextAsync(outsideFile, "FROM scratch\n");
            File.CreateSymbolicLink(Path.Combine(root, "Dockerfile"), outsideFile);

            var ex = await Assert.ThrowsAsync<GitOperationException>(() =>
                BuildContextArchiver.CreateTarArchiveAsync(root, ".", "Dockerfile", tarPath, CancellationToken.None));
            Assert.Equal(422, ex.StatusCode);
            Assert.Contains("symlink", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (File.Exists(outsideFile)) File.Delete(outsideFile);
            if (File.Exists(tarPath)) File.Delete(tarPath);
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task BuildContextArchiver_PreservesWildcardNegatedDescendantsAndFailsClosedOnInvalidDockerIgnore()
    {
        var root = Path.Combine(Path.GetTempPath(), "unhost-tar-neg", Guid.NewGuid().ToString("N"));
        var tarPath = Path.Combine(Path.GetTempPath(), $"unhost-neg-{Guid.NewGuid():N}.tar");
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "src"));
            Directory.CreateDirectory(Path.Combine(root, "other"));
            await File.WriteAllTextAsync(Path.Combine(root, "Dockerfile"), "FROM scratch\nCOPY . /\n");
            await File.WriteAllTextAsync(Path.Combine(root, ".dockerignore"), "*\n!*/keep.txt\n");
            await File.WriteAllTextAsync(Path.Combine(root, "src", "keep.txt"), "keep-me");
            await File.WriteAllTextAsync(Path.Combine(root, "src", "drop.txt"), "drop-me");
            await File.WriteAllTextAsync(Path.Combine(root, "other", "secret.env"), "drop-me-too");

            await BuildContextArchiver.CreateTarArchiveAsync(root, ".", "Dockerfile", tarPath, CancellationToken.None);

            var names = new HashSet<string>(StringComparer.Ordinal);
            await using (var fs = File.OpenRead(tarPath))
            using (var reader = new TarReader(fs))
            {
                while (await reader.GetNextEntryAsync() is { } entry)
                    names.Add(entry.Name);
            }

            Assert.Contains("Dockerfile", names);
            Assert.Contains("src/keep.txt", names);
            Assert.DoesNotContain("src/drop.txt", names);
            Assert.DoesNotContain("other/secret.env", names);

            // Oversized .dockerignore fails closed rather than silently dropping exclusions.
            await File.WriteAllTextAsync(Path.Combine(root, ".dockerignore"), new string('a', 260 * 1024));
            var oversized = await Assert.ThrowsAsync<GitOperationException>(() =>
                BuildContextArchiver.CreateTarArchiveAsync(root, ".", "Dockerfile", tarPath, CancellationToken.None));
            Assert.Equal(422, oversized.StatusCode);

            // Symlinked .dockerignore fails closed.
            File.Delete(Path.Combine(root, ".dockerignore"));
            File.CreateSymbolicLink(Path.Combine(root, ".dockerignore"), Path.Combine(root, "Dockerfile"));
            var symlinked = await Assert.ThrowsAsync<GitOperationException>(() =>
                BuildContextArchiver.CreateTarArchiveAsync(root, ".", "Dockerfile", tarPath, CancellationToken.None));
            Assert.Equal(422, symlinked.StatusCode);

            // Dockerfile-specific ignore file takes precedence over root .dockerignore.
            File.Delete(Path.Combine(root, ".dockerignore"));
            Directory.CreateDirectory(Path.Combine(root, "docker"));
            Directory.CreateDirectory(Path.Combine(root, "dist"));
            await File.WriteAllTextAsync(Path.Combine(root, ".dockerignore"), "dist/\n");
            await File.WriteAllTextAsync(Path.Combine(root, "docker", "app.Dockerfile"), "FROM scratch\nCOPY dist /dist\n");
            await File.WriteAllTextAsync(Path.Combine(root, "docker", "app.Dockerfile.dockerignore"), "other/\n");
            await File.WriteAllTextAsync(Path.Combine(root, "dist", "bundle.js"), "console.log('ok')");

            await BuildContextArchiver.CreateTarArchiveAsync(root, ".", "docker/app.Dockerfile", tarPath, CancellationToken.None);
            var specificNames = new HashSet<string>(StringComparer.Ordinal);
            await using (var fs = File.OpenRead(tarPath))
            using (var reader = new TarReader(fs))
            {
                while (await reader.GetNextEntryAsync() is { } entry)
                    specificNames.Add(entry.Name);
            }

            Assert.Contains("dist/bundle.js", specificNames);
            Assert.DoesNotContain("other/secret.env", specificNames);
        }
        finally
        {
            if (File.Exists(tarPath)) File.Delete(tarPath);
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DockerBuilderClient_StreamsBuildLogsExtractsPushDigestAndDetectsStreamErrors()
    {
        const string expectedDigest = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        string? seenRegistryConfig = null;
        string? seenPushAuth = null;

        var handler = new StubHttpHandler(async request =>
        {
            var path = request.RequestUri!.PathAndQuery;
            if (path == "/version")
            {
                return JsonResponse("""{"Version":"28.5.0","ApiVersion":"1.48","MinAPIVersion":"1.40"}""");
            }
            if (path.StartsWith("/v1.48/build?", StringComparison.Ordinal))
            {
                seenRegistryConfig = request.Headers.TryGetValues("X-Registry-Config", out var vals) ? vals.First() : null;
                var ndjson = """
                    {"stream":"Step 1/2 : FROM alpine:3.20\n"}
                    {"stream":"Step 2/2 : COPY . /app\n"}
                    {"stream":"Successfully built 123456\n"}
                    """;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(ndjson, Encoding.UTF8, "application/json") };
            }
            if (path.StartsWith("/v1.48/images/", StringComparison.Ordinal) && path.Contains("/push?", StringComparison.Ordinal))
            {
                seenPushAuth = request.Headers.TryGetValues("X-Registry-Auth", out var vals) ? vals.First() : null;
                if (path.Contains("fail-push", StringComparison.Ordinal))
                {
                    var errStream = """
                        {"status":"The push refers to repository [localhost:5000/fail-push]"}
                        {"errorDetail":{"message":"denied: requested access to the resource is denied"},"error":"denied: requested access to the resource is denied"}
                        """;
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(errStream, Encoding.UTF8, "application/json") };
                }

                var pushStream = $$$"""
                    {"status":"The push refers to repository [localhost:5000/app]"}
                    {"status":"Pushed","id":"layer1"}
                    {"aux":{"Tag":"unhost-1","Digest":"{{{expectedDigest}}}","Size":512}}
                    """;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(pushStream, Encoding.UTF8, "application/json") };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var client = new DockerBuilderClient(handler);
        var buildLogs = new List<string>();
        using var tar = new MemoryStream([1, 2, 3]);
        await client.BuildImageAsync(tar, "Dockerfile", "localhost:5000/app:unhost-1", null, "Y2Zn", line =>
        {
            buildLogs.Add(line);
            return Task.CompletedTask;
        }, CancellationToken.None);

        Assert.Equal("Y2Zn", seenRegistryConfig);
        Assert.Contains(buildLogs, l => l.Contains("Step 1/2", StringComparison.Ordinal));

        var pushLogs = new List<string>();
        var digest = await client.PushImageAsync("localhost:5000/app", "unhost-1", null, line =>
        {
            pushLogs.Add(line);
            return Task.CompletedTask;
        }, CancellationToken.None);

        Assert.Equal(expectedDigest, digest);
        Assert.Equal(DockerRegistryAuthConfig.EmptyHeader, seenPushAuth);

        var pushError = await Assert.ThrowsAsync<DockerOperationException>(() =>
            client.PushImageAsync("localhost:5000/fail-push", "unhost-1", "auth-hdr", _ => Task.CompletedTask, CancellationToken.None));
        Assert.Contains("denied", pushError.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void DockerRegistryAuthConfig_EncodeRegistryConfigHeader_UsesBase64UrlEncoding()
    {
        // Craft values whose UTF-8 JSON produces '+' and '/' in standard Base64.
        var config = new Dictionary<string, DockerRegistryAuthConfig>(StringComparer.Ordinal)
        {
            ["ghcr.io"] = new DockerRegistryAuthConfig("user??>>", "pass??>>///+++", "ghcr.io")
        };

        var encoded = DockerRegistryAuthConfig.EncodeRegistryConfigHeader(config);
        Assert.DoesNotContain("+", encoded, StringComparison.Ordinal);
        Assert.DoesNotContain("/", encoded, StringComparison.Ordinal);

        // Decode back via Base64URL to verify valid JSON payload.
        var stdBase64 = encoded.Replace('-', '+').Replace('_', '/');
        var json = Encoding.UTF8.GetString(Convert.FromBase64String(stdBase64));
        var parsed = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, DockerRegistryAuthConfig>>(json)!;
        Assert.Equal("pass??>>///+++", parsed["ghcr.io"].Password);
    }

    [Fact]
    public void DockerBuilderClient_RejectsNonLoopbackHttpEndpoints()
    {
        Assert.Throws<ArgumentException>(() =>
            new DockerBuilderClient(new DockerBuilderEndpointOptions("http://builder.internal:2375")));
        Assert.Throws<ArgumentException>(() =>
            new DockerBuilderClient(new DockerBuilderEndpointOptions("http://10.0.0.5:2375")));

        // Loopback HTTP and HTTPS remain permitted.
        using var loopback = new DockerBuilderClient(new DockerBuilderEndpointOptions("http://127.0.0.1:2375"));
        using var https = new DockerBuilderClient(new DockerBuilderEndpointOptions("https://builder.internal:2376"));
        Assert.NotNull(loopback);
        Assert.NotNull(https);
    }

    [Fact]
    public async Task TryDeleteDirectorySafely_DoesNotFollowDirectorySymlinksOrModifyExternalReadOnlyFiles()
    {
        var workspace = Path.Combine(Path.GetTempPath(), "unhost-clean-ws", Guid.NewGuid().ToString("N"));
        var outsideDir = Path.Combine(Path.GetTempPath(), "unhost-clean-outside", Guid.NewGuid().ToString("N"));
        var outsideFile = Path.Combine(outsideDir, "keep.txt");
        try
        {
            Directory.CreateDirectory(workspace);
            Directory.CreateDirectory(outsideDir);
            await File.WriteAllTextAsync(outsideFile, "precious");
            File.SetAttributes(outsideFile, File.GetAttributes(outsideFile) | FileAttributes.ReadOnly);

            Directory.CreateSymbolicLink(Path.Combine(workspace, "linked-outside"), outsideDir);
            GitBuildCoordinator.TryDeleteDirectorySafely(workspace);

            Assert.False(Directory.Exists(workspace));
            Assert.True(File.Exists(outsideFile));
            Assert.True((File.GetAttributes(outsideFile) & FileAttributes.ReadOnly) != 0);
        }
        finally
        {
            if (File.Exists(outsideFile))
            {
                File.SetAttributes(outsideFile, File.GetAttributes(outsideFile) & ~FileAttributes.ReadOnly);
                File.Delete(outsideFile);
            }
            if (Directory.Exists(outsideDir)) Directory.Delete(outsideDir, recursive: true);
            if (Directory.Exists(workspace)) Directory.Delete(workspace, recursive: true);
        }
    }

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class StubHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            responder(request);
    }
}
