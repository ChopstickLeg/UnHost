using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using Unhost.API.Mcp;
using Unhost.Application;
using Unhost.Application.Models.Database;
using Unhost.Application.Models.DTO.Response;
using Unhost.Database;

namespace Unhost.Tests.Integration;

[Trait("Category", "Integration")]
public sealed class McpApiTests
{
    private const string ImageRepository = "registry.example.com:5000/team/web";
    private const string ImageRef = ImageRepository + "@" + DockerApiTests.ImageDigest;

    [Fact]
    public async Task ApiKeys_AuthIsolationScopeEnforcementRevocationAndLockout()
    {
        await using var engine = await DockerApiTests.Engine.StartAsync("active", manager: true);
        using var factory = new ApiFactory { DockerSocketPath = engine.SocketPath, CaddyAdminSocketPath = engine.SocketPath };
        using var browserClient = factory.NewClient();
        await DockerApiTests.SignInAsync(browserClient);

        // 1. Unauthenticated /mcp returns 401 with Bearer challenge (not cookie redirect).
        using var unauthClient = factory.NewClient();
        using var noAuth = await PostMcpRawAsync(unauthClient, token: null, "tools/list", id: 1);
        Assert.Equal(HttpStatusCode.Unauthorized, noAuth.StatusCode);
        Assert.Contains("Bearer", noAuth.Headers.WwwAuthenticate.ToString(), StringComparison.OrdinalIgnoreCase);

        // 2. Cookie-authenticated browser client cannot authenticate /mcp.
        using var cookieOnly = await PostMcpRawAsync(browserClient, token: null, "tools/list", id: 2);
        Assert.Equal(HttpStatusCode.Unauthorized, cookieOnly.StatusCode);

        // 3. Create read-only and write API keys via cookie-authenticated /api/api-keys.
        var readCreated = await CreateApiKeyAsync(browserClient, "Codex Reader", "read", expiresInDays: null);
        var writeCreated = await CreateApiKeyAsync(browserClient, "Codex Operator", "write", expiresInDays: 30);
        Assert.StartsWith(OperatorApiKeys.TokenPrefix, readCreated.Token, StringComparison.Ordinal);
        Assert.StartsWith(OperatorApiKeys.TokenPrefix, writeCreated.Token, StringComparison.Ordinal);

        // Listing keys never returns plaintext tokens.
        var listedText = await browserClient.GetStringAsync("/api/api-keys");
        Assert.DoesNotContain(readCreated.Token, listedText, StringComparison.Ordinal);
        Assert.DoesNotContain(writeCreated.Token, listedText, StringComparison.Ordinal);

        // 4. API key cannot authenticate cookie-protected /api/api-keys or /api/auth/me.
        using var bearerClient = factory.NewClient();
        bearerClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", writeCreated.Token);
        using var apiKeysWithBearer = await bearerClient.GetAsync("/api/api-keys");
        Assert.Equal(HttpStatusCode.Unauthorized, apiKeysWithBearer.StatusCode);

        // 5. Invalid key returns 401.
        using var badKey = await PostMcpRawAsync(unauthClient, "unhost_invalid_token_value", "tools/list", id: 3);
        Assert.Equal(HttpStatusCode.Unauthorized, badKey.StatusCode);

        // 6. Read-only key only sees ReadOnlyToolNames and cannot invoke write tools.
        var readTools = await ListMcpToolNamesAsync(unauthClient, readCreated.Token);
        Assert.Equal(McpToolCatalog.ReadOnlyToolNames.OrderBy(x => x), readTools.OrderBy(x => x));
        foreach (var writeTool in McpToolCatalog.WriteToolNames)
        {
            Assert.DoesNotContain(writeTool, readTools);
        }

        var deniedWrite = await CallMcpRawJsonAsync(unauthClient, readCreated.Token, "scale_application", new { application = "web", replicas = 2 });
        Assert.True(
            deniedWrite.TryGetProperty("error", out _) ||
            (deniedWrite.TryGetProperty("result", out var res) && res.TryGetProperty("isError", out var isErr) && isErr.GetBoolean()),
            $"Expected read-only key to be denied calling write tool, got: {deniedWrite}");

        var deniedJoin = await CallMcpRawJsonAsync(unauthClient, readCreated.Token, "get_join_commands", new { });
        Assert.True(
            deniedJoin.TryGetProperty("error", out _) ||
            (deniedJoin.TryGetProperty("result", out var joinRes) && joinRes.TryGetProperty("isError", out var joinErr) && joinErr.GetBoolean()),
            $"Expected read-only key to be denied calling get_join_commands, got: {deniedJoin}");

        // 7. Write key sees ALL read + write tools.
        var writeTools = await ListMcpToolNamesAsync(unauthClient, writeCreated.Token);
        var expectedAll = McpToolCatalog.ReadOnlyToolNames.Concat(McpToolCatalog.WriteToolNames).OrderBy(x => x).ToArray();
        Assert.Equal(expectedAll, writeTools.OrderBy(x => x));

        // 8. Revoking a key immediately rejects it on /mcp.
        using var revokeResp = await browserClient.PostAsync($"/api/api-keys/{readCreated.Key.Id}/revoke", null);
        Assert.Equal(HttpStatusCode.OK, revokeResp.StatusCode);
        using var afterRevoke = await PostMcpRawAsync(unauthClient, readCreated.Token, "tools/list", id: 4);
        Assert.Equal(HttpStatusCode.Unauthorized, afterRevoke.StatusCode);

        // Active key cannot be deleted; revoked key can be deleted.
        using var deleteActive = await browserClient.DeleteAsync($"/api/api-keys/{writeCreated.Key.Id}");
        Assert.Equal(HttpStatusCode.Conflict, deleteActive.StatusCode);
        using var deleteRevoked = await browserClient.DeleteAsync($"/api/api-keys/{readCreated.Key.Id}");
        Assert.Equal(HttpStatusCode.NoContent, deleteRevoked.StatusCode);

        // 9. Locking out the operator immediately rejects their active API keys.
        using (var scope = factory.Services.CreateScope())
        {
            var userManager = scope.ServiceProvider.GetRequiredService<UserManager<OperatorUser>>();
            var user = await userManager.FindByEmailAsync("operator@example.com");
            Assert.NotNull(user);
            await userManager.SetLockoutEnabledAsync(user, true);
            await userManager.SetLockoutEndDateAsync(user, DateTimeOffset.UtcNow.AddHours(1));
        }

        using var afterLockout = await PostMcpRawAsync(unauthClient, writeCreated.Token, "tools/list", id: 5);
        Assert.Equal(HttpStatusCode.Unauthorized, afterLockout.StatusCode);
    }

    [Fact]
    public async Task McpTools_EndToEndOperatorWorkflowAuditLoggingAndSecretRedaction()
    {
        await using var engine = await DockerApiTests.Engine.StartAsync("active", manager: true);
        var auditLogs = new CapturingLoggerProvider();

        using var baseFactory = new ApiFactory { DockerSocketPath = engine.SocketPath, CaddyAdminSocketPath = engine.SocketPath };
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureLogging(logging => logging.AddProvider(auditLogs)));

        using var browserClient = factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });
        await DockerApiTests.SignInAsync(browserClient);
        var writeKey = await CreateApiKeyAsync(browserClient, "Codex E2E", "write", expiresInDays: 7);
        var readKey = await CreateApiKeyAsync(browserClient, "Codex Viewer", "read", expiresInDays: 7);

        using var mcpClient = factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });
        mcpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Codex-Test/1.0");

        // Import local swarm via MCP write tool.
        var importResult = await CallMcpToolAsync(mcpClient, writeKey.Token, "import_local_swarm", new { });
        Assert.False(importResult.IsError, importResult.Text);
        Assert.Contains("swarm-test", importResult.Text, StringComparison.Ordinal);

        // List clusters via read-only key.
        var clusters = await CallMcpToolAsync(mcpClient, readKey.Token, "list_clusters", new { });
        Assert.False(clusters.IsError, clusters.Text);
        Assert.Contains("swarm-test", clusters.Text, StringComparison.Ordinal);

        // Deploy application with an env var via MCP write tool.
        var deploy = await CallMcpToolAsync(mcpClient, writeKey.Token, "deploy_application", new
        {
            name = "web",
            image = ImageRef,
            kind = "web",
            replicas = 1,
            environmentVariables = new[] { new { name = "APP_ENV", value = "production" } }
        });
        Assert.False(deploy.IsError, deploy.Text);

        // Inspect application via read-only key.
        var inspect = await CallMcpToolAsync(mcpClient, readKey.Token, "inspect_application", new { application = "web" });
        Assert.False(inspect.IsError, inspect.Text);
        Assert.Contains("APP_ENV", inspect.Text, StringComparison.Ordinal);

        // Scale and restart application via write key.
        var scaled = await CallMcpToolAsync(mcpClient, writeKey.Token, "scale_application", new { application = "web", replicas = 3 });
        Assert.False(scaled.IsError, scaled.Text);

        var restarted = await CallMcpToolAsync(mcpClient, writeKey.Token, "restart_application", new { application = "web" });
        Assert.False(restarted.IsError, restarted.Text);

        // Deployments history readable via read-only key.
        var deployments = await CallMcpToolAsync(mcpClient, readKey.Token, "list_deployments", new { application = "web" });
        Assert.False(deployments.IsError, deployments.Text);

        // Ingress route publish + status + remove via MCP.
        var setRoute = await CallMcpToolAsync(mcpClient, writeKey.Token, "set_ingress_route", new
        {
            name = "web",
            hostname = "app.example.com",
            port = 8080
        });
        Assert.False(setRoute.IsError, setRoute.Text);

        var routeStatus = await CallMcpToolAsync(mcpClient, readKey.Token, "get_ingress_route", new { name = "web" });
        Assert.False(routeStatus.IsError, routeStatus.Text);
        Assert.Contains("app.example.com", routeStatus.Text, StringComparison.Ordinal);

        var removeRoute = await CallMcpToolAsync(mcpClient, writeKey.Token, "remove_ingress_route", new { name = "web" });
        Assert.False(removeRoute.IsError, removeRoute.Text);

        // Unknown cluster returns clean actionable tool error (isError: true).
        var missingCluster = await CallMcpToolAsync(mcpClient, readKey.Token, "list_applications", new { clusterId = "does-not-exist" });
        Assert.True(missingCluster.IsError);
        Assert.Contains("list_clusters", missingCluster.Text, StringComparison.Ordinal);

        // Explicit whitespace clusterId must be rejected instead of falling back to local Docker.
        var blankCluster = await CallMcpToolAsync(mcpClient, writeKey.Token, "remove_application", new { application = "web", clusterId = "   " });
        Assert.True(blankCluster.IsError);
        Assert.Contains("empty or whitespace", blankCluster.Text, StringComparison.OrdinalIgnoreCase);

        // Malformed Git URL and scheme-relative credential-bearing targetRepository must not leak secrets into audit logs.
        const string embeddedGitSecret = "ghp_embedded_url_secret_999";
        const string queryTokenSecret = "query_token_secret_888";
        const string schemeRelativeSecret = "scheme_relative_registry_secret_777";
        var badGit = await CallMcpToolAsync(mcpClient, writeKey.Token, "configure_git_source", new
        {
            application = "web",
            repositoryUrl = $"https://alice:{embeddedGitSecret}@github.com/org/repo.git?token={queryTokenSecret}",
            targetRepository = $"//alice:{schemeRelativeSecret}@registry.example/org/repo"
        });
        Assert.True(badGit.IsError);

        // Remove application via write key.
        var removed = await CallMcpToolAsync(mcpClient, writeKey.Token, "remove_application", new { application = "web" });
        Assert.False(removed.IsError, removed.Text);

        // Verify LastUsedAt updated on write key.
        var keys = await browserClient.GetFromJsonAsync<OperatorApiKeyResponse[]>("/api/api-keys");
        Assert.NotNull(keys);
        var updatedWriteKey = Assert.Single(keys, k => k.Id == writeKey.Key.Id);
        Assert.NotNull(updatedWriteKey.LastUsedAt);

        // Verify structured audit logs captured client/key identity, kept valid OCI digests, and scrubbed URL/ref credentials.
        var auditMessages = auditLogs.Messages.Where(m => m.Category == "Unhost.API.Mcp.Audit").Select(m => m.Text).ToArray();
        Assert.Contains(auditMessages, m =>
            m.Contains("deploy_application", StringComparison.Ordinal) &&
            m.Contains(writeKey.Key.Id, StringComparison.Ordinal) &&
            m.Contains("Codex E2E", StringComparison.Ordinal) &&
            m.Contains("operator@example.com", StringComparison.Ordinal) &&
            m.Contains("client=Codex-Test/1.0", StringComparison.Ordinal) &&
            m.Contains($"image={ImageRef}", StringComparison.Ordinal));
        Assert.Contains(auditMessages, m => m.Contains("restart_application", StringComparison.Ordinal));
        Assert.Contains(auditMessages, m =>
            m.Contains("configure_git_source", StringComparison.Ordinal) &&
            m.Contains("repositoryUrl=https://github.com/org/repo.git", StringComparison.Ordinal) &&
            m.Contains("targetRepository=[redacted-ref]", StringComparison.Ordinal));
        Assert.DoesNotContain(auditMessages, m => m.Contains(embeddedGitSecret, StringComparison.Ordinal));
        Assert.DoesNotContain(auditMessages, m => m.Contains(queryTokenSecret, StringComparison.Ordinal));
        Assert.DoesNotContain(auditMessages, m => m.Contains(schemeRelativeSecret, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ApiKeys_ExpiredKeyRejectedAndDeletableWithoutRevoke_AndOfflineRemoteAndDisconnectedBuildWork()
    {
        using var factory = new ApiFactory
        {
            DockerSocketPath = Path.Combine(Path.GetTempPath(), $"missing-docker-{Guid.NewGuid():N}.sock")
        };
        using var browserClient = factory.NewClient();
        await DockerApiTests.SignInAsync(browserClient);

        var activeKey = await CreateApiKeyAsync(browserClient, "Active Key", "read", expiresInDays: 7);

        // Seed an expired key, a saved local Swarm with a Git build (having trailing newline logs), and an offline enrolled agent.
        string expiredToken = "unhost_ExpiredTestTokenValue1234567890abcdef";
        string expiredKeyId = Guid.CreateVersion7().ToString("N");
        const string localSwarmId = "swarm-offline-local";
        const string buildId = "build-offline-1";
        const string offlineClusterId = "cluster-offline-1";

        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<UnhostDbContext>();
            var user = await scope.ServiceProvider.GetRequiredService<UserManager<OperatorUser>>()
                .FindByEmailAsync("operator@example.com");
            Assert.NotNull(user);

            var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            db.OperatorUserApiKeys.Add(new OperatorUserApiKey
            {
                Id = expiredKeyId,
                UserId = user.Id,
                Name = "Expired Key",
                KeyPrefix = expiredToken[..15],
                KeyHash = OperatorApiKeys.HashToken(expiredToken),
                Scope = OperatorApiKeys.ReadScope,
                CreatedAt = nowMs - 86_400_000,
                ExpiresAt = nowMs - 1_000
            });
            db.LocalSwarms.Add(new LocalSwarm { Id = localSwarmId, IsRemote = false });
            db.GitBuilds.Add(new GitBuild
            {
                Id = buildId,
                SwarmId = localSwarmId,
                ApplicationName = "web",
                RepositoryUrl = "https://github.com/org/repo.git",
                RequestedRef = "main",
                DockerfilePath = "Dockerfile",
                BuildContext = ".",
                TargetRepository = "ghcr.io/org/repo",
                Status = "succeeded",
                CurrentStage = "completed",
                LogText = "line-1\nline-2\nfinal-line\n",
                CreatedAt = nowMs
            });
            db.RemoteAgents.Add(new RemoteAgent
            {
                ClusterId = offlineClusterId,
                SwarmId = "swarm-remote-1",
                Label = "Offline EU",
                Hostname = "eu-node-1",
                AgentVersion = "0.1.0",
                ImageDigest = "sha256:abc",
                CertificateSerial = "SERIAL-1",
                CertificateExpiresAt = nowMs + 86_400_000,
                EnrolledAt = nowMs
            });
            await db.SaveChangesAsync();
        }

        // 1. Expired key is rejected with 401, listed as expired, and deletable without revoking first.
        using var mcpClient = factory.NewClient();
        using var expiredMcp = await PostMcpRawAsync(mcpClient, expiredToken, "tools/list", id: 50);
        Assert.Equal(HttpStatusCode.Unauthorized, expiredMcp.StatusCode);

        var listedKeys = await browserClient.GetFromJsonAsync<OperatorApiKeyResponse[]>("/api/api-keys");
        Assert.NotNull(listedKeys);
        var expiredRecord = Assert.Single(listedKeys, k => k.Id == expiredKeyId);
        Assert.Equal("expired", expiredRecord.Status);

        using var deleteExpired = await browserClient.DeleteAsync($"/api/api-keys/{expiredKeyId}");
        Assert.Equal(HttpStatusCode.NoContent, deleteExpired.StatusCode);

        // 2. Disconnected local Docker: get_git_build still works and tailLines=1 returns the actual last line (ignoring trailing newline).
        var buildResult = await CallMcpToolAsync(mcpClient, activeKey.Token, "get_git_build", new { buildId, tailLines = 1 });
        Assert.False(buildResult.IsError, buildResult.Text);
        Assert.Contains("final-line", buildResult.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("line-2", buildResult.Text, StringComparison.Ordinal);

        // 3. Offline enrolled remote agent reports offline error cleanly.
        var offlineRemote = await CallMcpToolAsync(mcpClient, activeKey.Token, "list_applications", new { clusterId = offlineClusterId });
        Assert.True(offlineRemote.IsError);
        Assert.Contains("offline", offlineRemote.Text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CollectLogLines_AssemblesMultiChunkLinesSplitsRawStreamLinesAndEnforcesByteCap()
    {
        // 1. A single 6 KiB line split across two 4 KiB chunks with maxLines=1 is assembled intact.
        var part1 = new string('a', 4096);
        var part2 = new string('b', 2048) + "\n";
        var (singleLines, singleTruncated) = await McpClusterResolver.CollectLogLinesAsync(
            ToAsyncEnumerable(
                new Unhost.Docker.DockerLogEntry("stdout", part1),
                new Unhost.Docker.DockerLogEntry("stdout", part2)),
            maxLines: 1,
            maxBytes: 32 * 1024);
        Assert.False(singleTruncated);
        var assembled = Assert.Single(singleLines);
        Assert.Equal("stdout", assembled.Stream);
        Assert.Equal(4096 + 2048, assembled.Text.Length);

        // 2. A raw-stream chunk with multiple lines counts logical lines accurately and enforces maxLines.
        var (multiLines, multiTruncated) = await McpClusterResolver.CollectLogLinesAsync(
            ToAsyncEnumerable(new Unhost.Docker.DockerLogEntry("combined", "first\r\nsecond\nthird\n")),
            maxLines: 2,
            maxBytes: 32 * 1024);
        Assert.True(multiTruncated);
        Assert.Equal(2, multiLines.Length);
        Assert.Equal("first", multiLines[0].Text);
        Assert.Equal("second", multiLines[1].Text);

        // 3. A line exceeding the byte cap truncates cleanly without overflowing.
        var (cappedLines, capTruncated) = await McpClusterResolver.CollectLogLinesAsync(
            ToAsyncEnumerable(
                new Unhost.Docker.DockerLogEntry("stdout", "ok\n"),
                new Unhost.Docker.DockerLogEntry("stdout", new string('x', 200) + "\n")),
            maxLines: 10,
            maxBytes: 100);
        Assert.True(capTruncated);
        var kept = Assert.Single(cappedLines);
        Assert.Equal("ok", kept.Text);
    }

    private static async IAsyncEnumerable<Unhost.Docker.DockerLogEntry> ToAsyncEnumerable(
        params Unhost.Docker.DockerLogEntry[] items)
    {
        foreach (var item in items)
        {
            yield return item;
        }
        await Task.CompletedTask;
    }

    [Fact]
    public async Task McpTools_SecretsNeverLeakInResponsesOrAuditLogs()
    {
        const string initialSecret = "super-secret-db-password-never-leak";
        const string rotatedSecret = "rotated-super-secret-never-leak";

        await using var engine = await ApplicationSettingsApiTests.SettingsMockDockerEngine.StartAsync();
        var auditLogs = new CapturingLoggerProvider();

        using var baseFactory = new ApiFactory { DockerSocketPath = engine.SocketPath, CaddyAdminSocketPath = engine.SocketPath };
        using var factory = baseFactory.WithWebHostBuilder(builder =>
            builder.ConfigureLogging(logging => logging.AddProvider(auditLogs)));

        using var browserClient = factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });
        await DockerApiTests.SignInAsync(browserClient);
        var writeKey = await CreateApiKeyAsync(browserClient, "Codex Secrets", "write", expiresInDays: 7);
        var readKey = await CreateApiKeyAsync(browserClient, "Codex Reader", "read", expiresInDays: 7);

        using var mcpClient = factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });
        mcpClient.DefaultRequestHeaders.UserAgent.ParseAdd("Codex-Test/1.0");

        var importResult = await CallMcpToolAsync(mcpClient, writeKey.Token, "import_local_swarm", new { });
        Assert.False(importResult.IsError, importResult.Text);

        var deploy = await CallMcpToolAsync(mcpClient, writeKey.Token, "deploy_application", new
        {
            name = "secret-app",
            image = $"{ApplicationSettingsApiTests.ImageRepo}@{ApplicationSettingsApiTests.Digest}",
            kind = "web",
            replicas = 1,
            secrets = new[] { new { name = "db_password", value = initialSecret } }
        });
        Assert.False(deploy.IsError, deploy.Text);
        Assert.DoesNotContain(initialSecret, deploy.Text, StringComparison.Ordinal);

        var inspect = await CallMcpToolAsync(mcpClient, readKey.Token, "inspect_application", new { application = "secret-app" });
        Assert.False(inspect.IsError, inspect.Text);
        Assert.Contains("db_password", inspect.Text, StringComparison.Ordinal);
        Assert.DoesNotContain(initialSecret, inspect.Text, StringComparison.Ordinal);

        var rotated = await CallMcpToolAsync(mcpClient, writeKey.Token, "manage_application_secret", new
        {
            action = "rotate",
            application = "secret-app",
            secretName = "db_password",
            value = rotatedSecret
        });
        Assert.False(rotated.IsError, rotated.Text);
        Assert.DoesNotContain(rotatedSecret, rotated.Text, StringComparison.Ordinal);

        var removedSecret = await CallMcpToolAsync(mcpClient, writeKey.Token, "manage_application_secret", new
        {
            action = "remove",
            application = "secret-app",
            secretName = "db_password"
        });
        Assert.False(removedSecret.IsError, removedSecret.Text);

        var allLogs = auditLogs.Messages.Select(m => m.Text).ToArray();
        Assert.DoesNotContain(allLogs, m => m.Contains(initialSecret, StringComparison.Ordinal));
        Assert.DoesNotContain(allLogs, m => m.Contains(rotatedSecret, StringComparison.Ordinal));
        Assert.Contains(allLogs, m => m.Contains("manage_application_secret", StringComparison.Ordinal) && m.Contains("Codex Secrets", StringComparison.Ordinal));
    }

    [Fact]
    public async Task EndpointToToolMapping_CoversEveryApiRouteAndMatchesLiveMcpServer()
    {
        await using var engine = await DockerApiTests.Engine.StartAsync("active", manager: true);
        using var factory = new ApiFactory { DockerSocketPath = engine.SocketPath, CaddyAdminSocketPath = engine.SocketPath };
        using var browserClient = factory.NewClient();
        await DockerApiTests.SignInAsync(browserClient);
        var writeKey = await CreateApiKeyAsync(browserClient, "Catalog Verifier", "write", expiresInDays: 1);

        // 1. Collect every registered HTTP endpoint under /api/* (excluding fallback routes).
        var endpointDataSource = factory.Services.GetRequiredService<EndpointDataSource>();
        var liveApiRoutes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var endpoint in endpointDataSource.Endpoints.OfType<RouteEndpoint>())
        {
            var rawPattern = endpoint.RoutePattern.RawText ?? string.Empty;
            if (!rawPattern.StartsWith("/api/", StringComparison.OrdinalIgnoreCase) ||
                rawPattern.Contains("{**", StringComparison.Ordinal))
            {
                continue;
            }

            var normalizedPattern = NormalizeRoutePattern(rawPattern);
            var methods = endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? [];
            foreach (var method in methods)
            {
                if (string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(method, "OPTIONS", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                liveApiRoutes.Add($"{method.ToUpperInvariant()} {normalizedPattern}");
            }
        }

        Assert.NotEmpty(liveApiRoutes);

        var catalogRoutes = McpToolCatalog.EndpointMappings
            .Select(m => $"{m.HttpMethod.ToUpperInvariant()} {NormalizeRoutePattern(m.RoutePattern)}")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var unmapped = liveApiRoutes.Except(catalogRoutes, StringComparer.OrdinalIgnoreCase).OrderBy(x => x).ToArray();
        var stale = catalogRoutes.Except(liveApiRoutes, StringComparer.OrdinalIgnoreCase).OrderBy(x => x).ToArray();
        Assert.True(unmapped.Length == 0, $"Unmapped /api endpoints missing from McpToolCatalog: {string.Join(", ", unmapped)}");
        Assert.True(stale.Length == 0, $"Stale entries in McpToolCatalog not present in app routes: {string.Join(", ", stale)}");

        // 2. Verify every mapped MCP tool exists in live tools/list and matches declared scope.
        using var mcpClient = factory.NewClient();
        var liveWriteTools = (await ListMcpToolNamesAsync(mcpClient, writeKey.Token)).ToHashSet(StringComparer.Ordinal);
        var declaredTools = McpToolCatalog.ReadOnlyToolNames.Concat(McpToolCatalog.WriteToolNames).ToHashSet(StringComparer.Ordinal);
        Assert.Equal(declaredTools.OrderBy(x => x), liveWriteTools.OrderBy(x => x));

        foreach (var entry in McpToolCatalog.EndpointMappings.Where(m => m.McpToolName is not null))
        {
            Assert.Contains(entry.McpToolName!, liveWriteTools);
            if (entry.Scope == OperatorApiKeys.ReadScope)
                Assert.Contains(entry.McpToolName!, McpToolCatalog.ReadOnlyToolNames);
            else if (entry.Scope == OperatorApiKeys.WriteScope)
                Assert.Contains(entry.McpToolName!, McpToolCatalog.WriteToolNames);
            else
                Assert.Fail($"Unexpected scope '{entry.Scope}' for mapping {entry.HttpMethod} {entry.RoutePattern}.");
        }

        // 3. Verify [Authorize(Policy = McpPolicies.Write)] on tool methods matches McpToolCatalog.WriteToolNames 1:1.
        var toolTypes = new[]
        {
            typeof(ClusterMcpTools),
            typeof(ApplicationMcpTools),
            typeof(VolumeMcpTools),
            typeof(IngressMcpTools),
            typeof(GitBuildMcpTools),
            typeof(GitHubMcpTools),
            typeof(RegistryMcpTools),
            typeof(BackupMcpTools)
        };
        var reflectedWriteTools = new HashSet<string>(StringComparer.Ordinal);
        var reflectedReadTools = new HashSet<string>(StringComparer.Ordinal);
        foreach (var type in toolTypes)
        {
            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly))
            {
                var toolAttr = method.GetCustomAttribute<McpServerToolAttribute>();
                if (toolAttr?.Name is null) continue;
                var hasWritePolicy = method.GetCustomAttributes<AuthorizeAttribute>()
                    .Any(a => string.Equals(a.Policy, McpPolicies.Write, StringComparison.Ordinal));
                if (hasWritePolicy)
                    reflectedWriteTools.Add(toolAttr.Name);
                else
                    reflectedReadTools.Add(toolAttr.Name);
            }
        }
        Assert.Equal(McpToolCatalog.WriteToolNames.OrderBy(x => x), reflectedWriteTools.OrderBy(x => x));
        Assert.Equal(McpToolCatalog.ReadOnlyToolNames.OrderBy(x => x), reflectedReadTools.OrderBy(x => x));
    }

    private static string NormalizeRoutePattern(string pattern) =>
        pattern.Length > 1 ? pattern.TrimEnd('/') : pattern;

    private static async Task<CreateOperatorApiKeyResponse> CreateApiKeyAsync(
        HttpClient browserClient,
        string name,
        string scope,
        int? expiresInDays)
    {
        using var response = await browserClient.PostAsJsonAsync("/api/api-keys", new
        {
            name,
            scope,
            expiresInDays
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = await response.Content.ReadFromJsonAsync<CreateOperatorApiKeyResponse>();
        Assert.NotNull(created);
        return created;
    }

    private static async Task<HttpResponseMessage> PostMcpRawAsync(
        HttpClient client,
        string? token,
        string method,
        int id,
        object? parameters = null)
    {
        var payload = parameters is null
            ? JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method })
            : JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters });

        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (!string.IsNullOrEmpty(token))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return await client.SendAsync(request);
    }

    private static async Task<JsonElement> ReadMcpJsonPayloadAsync(HttpResponseMessage response)
    {
        var raw = await response.Content.ReadAsStringAsync();
        var contentType = response.Content.Headers.ContentType?.MediaType;
        if (string.Equals(contentType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var line in raw.Split('\n'))
            {
                if (line.StartsWith("data:", StringComparison.Ordinal))
                {
                    var data = line["data:".Length..].Trim();
                    if (data.StartsWith('{'))
                    {
                        using var sseDoc = JsonDocument.Parse(data);
                        return sseDoc.RootElement.Clone();
                    }
                }
            }

            throw new InvalidOperationException($"No JSON data event found in SSE response: {raw}");
        }

        using var doc = JsonDocument.Parse(raw);
        return doc.RootElement.Clone();
    }

    private static async Task<string[]> ListMcpToolNamesAsync(HttpClient client, string token)
    {
        using var response = await PostMcpRawAsync(client, token, "tools/list", id: 10);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var root = await ReadMcpJsonPayloadAsync(response);
        var tools = root.GetProperty("result").GetProperty("tools");
        return tools.EnumerateArray().Select(t => t.GetProperty("name").GetString()!).ToArray();
    }

    private static async Task<JsonElement> CallMcpRawJsonAsync(HttpClient client, string token, string toolName, object arguments)
    {
        using var response = await PostMcpRawAsync(client, token, "tools/call", id: 20, new { name = toolName, arguments });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await ReadMcpJsonPayloadAsync(response);
    }

    private static async Task<(bool IsError, string Text)> CallMcpToolAsync(HttpClient client, string token, string toolName, object arguments)
    {
        var root = await CallMcpRawJsonAsync(client, token, toolName, arguments);
        Assert.True(root.TryGetProperty("result", out var result), $"Expected MCP result, got: {root}");
        var isError = result.TryGetProperty("isError", out var errProp) && errProp.ValueKind == JsonValueKind.True;
        var text = result.GetProperty("content")[0].GetProperty("text").GetString() ?? string.Empty;
        return (isError, text);
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<(string Category, string Text)> Messages { get; } = new();

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, Messages);

        public void Dispose() { }

        private sealed class CapturingLogger(string categoryName, ConcurrentQueue<(string Category, string Text)> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                messages.Enqueue((categoryName, formatter(state, exception)));
            }
        }
    }
}
