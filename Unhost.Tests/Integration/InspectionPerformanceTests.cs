extern alias AgentApp;

using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using AgentApp::Unhost.Agent;
using Unhost.API.Agents;
using Unhost.Application;
using Unhost.Application.Models.DTO.Response;
using Unhost.Caddy;
using Unhost.Docker;

namespace Unhost.Tests.Integration;

[Trait("Category", "Integration")]
public sealed class InspectionPerformanceTests
{
    private const string SwarmId = "swarm-perf-1";
    private const string ImageDigest = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task LocalInspect_SkipsInfoCachesImmutableSecretMetadataAndNodeHostnames_AndReflectsFreshRotationAndRollout()
    {
        await using var engine = await CountingDockerEngine.StartAsync(SwarmId);
        using var factory = new ApiFactory { DockerSocketPath = engine.SocketPath };
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });
        await DockerApiTests.SignInAsync(client);

        using var import = await client.PostAsync("/api/docker/import", null);
        Assert.True(import.StatusCode == HttpStatusCode.NoContent, $"{import.StatusCode}: {await import.Content.ReadAsStringAsync()}");

        using var create = await client.PostAsJsonAsync($"/api/docker/service?swarmId={SwarmId}", new
        {
            name = "perf-worker",
            kind = "worker",
            image = $"nginx:alpine@{ImageDigest}",
            environmentVariables = new[] { new { name = "APP_ENV", value = "v1" } },
            secrets = new[] { new { name = "db_password", value = "super-secret-value-v1" } }
        });
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        var created = await create.Content.ReadFromJsonAsync<CreateServiceResponse>(JsonOptions);
        Assert.NotNull(created);

        // First inspect promotes the initial deployment from 'deploying' to 'succeeded' (which
        // re-reads live Docker state under swarmGate) and warms the node hostname cache.
        var first = await client.GetFromJsonAsync<ServiceListItemResponse>(
            $"/api/docker/service/{created!.Id}?swarmId={SwarmId}", JsonOptions);
        Assert.NotNull(first);
        Assert.Equal("manager-host", Assert.Single(first!.Tasks!).NodeHostname);
        Assert.True(first.Settings!.InSync);
        Assert.Equal(1, Assert.Single(first.Settings.Secrets).Version);
        Assert.Equal(1, Assert.Single(first.Settings.Secrets).ActiveVersion);
        Assert.True(Assert.Single(first.Settings.Secrets).ActiveOnRunningTasks);

        // Steady-state repeat inspect avoids /info, /nodes, and /secrets completely.
        engine.ResetCounts();
        var second = await client.GetFromJsonAsync<ServiceListItemResponse>(
            $"/api/docker/service/{created.Id}?swarmId={SwarmId}", JsonOptions);
        Assert.NotNull(second);
        Assert.Equal(0, engine.InfoCalls);
        Assert.Equal(1, engine.SwarmCalls);
        Assert.Equal(1, engine.ServiceInspectCalls);
        Assert.Equal(1, engine.TasksCalls);
        Assert.Equal(0, engine.NodesCalls);
        Assert.Equal(0, engine.SecretsCalls);
        Assert.Equal("manager-host", Assert.Single(second!.Tasks!).NodeHostname);

        // Rotate secret: service moves to v2 while running task is still on v1 (rolling out).
        engine.FreezeRunningTaskSpec = true;
        using var rotate = await client.PostAsJsonAsync(
            $"/api/docker/service/{created.Id}/secrets/db_password/rotate?swarmId={SwarmId}&version={second.Version}",
            new { value = "super-secret-value-v2" });
        Assert.Equal(HttpStatusCode.OK, rotate.StatusCode);

        var duringRollout = await client.GetFromJsonAsync<ServiceListItemResponse>(
            $"/api/docker/service/{created.Id}?swarmId={SwarmId}", JsonOptions);
        Assert.NotNull(duringRollout);
        Assert.False(duringRollout!.Settings!.InSync);
        var rollingSecret = Assert.Single(duringRollout.Settings.Secrets);
        Assert.Equal(2, rollingSecret.Version);
        Assert.Equal(1, rollingSecret.ActiveVersion);
        Assert.False(rollingSecret.ActiveOnRunningTasks);

        // Complete rollout on task and confirm fresh converged status immediately.
        engine.FreezeRunningTaskSpec = false;
        engine.SyncRunningTaskToCurrentSpec();

        var afterRollout = await client.GetFromJsonAsync<ServiceListItemResponse>(
            $"/api/docker/service/{created.Id}?swarmId={SwarmId}", JsonOptions);
        Assert.NotNull(afterRollout);
        Assert.True(afterRollout!.Settings!.InSync);
        var convergedSecret = Assert.Single(afterRollout.Settings.Secrets);
        Assert.Equal(2, convergedSecret.Version);
        Assert.Equal(2, convergedSecret.ActiveVersion);
        Assert.True(convergedSecret.ActiveOnRunningTasks);

        // Simulate an out-of-band secret rotation directly in Docker (unseen SecretID -> must miss cache and fetch /secrets).
        engine.SimulateOutOfBandSecretRotation("db_password", newVersion: 3);
        engine.ResetCounts();
        var afterOutOfBand = await client.GetFromJsonAsync<ServiceListItemResponse>(
            $"/api/docker/service/{created.Id}?swarmId={SwarmId}", JsonOptions);
        Assert.NotNull(afterOutOfBand);
        Assert.Equal(1, engine.SecretsCalls);
        var v3Secret = Assert.Single(afterOutOfBand!.Settings!.Secrets);
        Assert.Equal(3, v3Secret.Version);
        Assert.Equal(3, v3Secret.ActiveVersion);
        Assert.True(v3Secret.ActiveOnRunningTasks);
    }

    [Fact]
    public async Task LocalInspect_RejectsManagerLossAndClusterMismatchImmediatelyWithoutStaleCache()
    {
        await using var engine = await CountingDockerEngine.StartAsync(SwarmId);
        using var factory = new ApiFactory { DockerSocketPath = engine.SocketPath };
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });
        await DockerApiTests.SignInAsync(client);

        using var import = await client.PostAsync("/api/docker/import", null);
        Assert.True(import.StatusCode == HttpStatusCode.NoContent, $"{import.StatusCode}: {await import.Content.ReadAsStringAsync()}");

        using var create = await client.PostAsJsonAsync($"/api/docker/service?swarmId={SwarmId}", new
        {
            name = "loss-check",
            kind = "worker",
            image = $"nginx:alpine@{ImageDigest}",
            secrets = new[] { new { name = "api_key", value = "initial-key-value" } }
        });
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        var created = await create.Content.ReadFromJsonAsync<CreateServiceResponse>(JsonOptions);

        // Warm caches with a successful inspect.
        using var ok = await client.GetAsync($"/api/docker/service/{created!.Id}?swarmId={SwarmId}");
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);

        // 1. Manager demotion / Swarm loss -> immediate 409.
        engine.IsActiveManager = false;
        using var lostManager = await client.GetAsync($"/api/docker/service/{created.Id}?swarmId={SwarmId}");
        Assert.Equal(HttpStatusCode.Conflict, lostManager.StatusCode);

        // 2. Locked Swarm manager -> immediate 409.
        engine.IsLocked = true;
        using var locked = await client.GetAsync($"/api/docker/service/{created.Id}?swarmId={SwarmId}");
        Assert.Equal(HttpStatusCode.Conflict, locked.StatusCode);

        // 3. Connected Swarm ID switches to a different cluster -> immediate 409 and caches cleared.
        engine.IsLocked = false;
        engine.IsActiveManager = true;
        engine.CurrentSwarmId = "swarm-different-2";
        using var mismatch = await client.GetAsync($"/api/docker/service/{created.Id}?swarmId={SwarmId}");
        Assert.Equal(HttpStatusCode.Conflict, mismatch.StatusCode);

        // 4. Returning to original cluster works and re-fetches cleared caches cleanly.
        engine.CurrentSwarmId = SwarmId;
        engine.ResetCounts();
        using var recovered = await client.GetAsync($"/api/docker/service/{created.Id}?swarmId={SwarmId}");
        Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
        Assert.Equal(1, engine.NodesCalls);
        Assert.Equal(1, engine.SecretsCalls);
    }

    [Fact]
    public async Task LocalInspect_CoalescesConcurrentReadsIntoSingleUpstreamWave()
    {
        await using var engine = await CountingDockerEngine.StartAsync(SwarmId);
        using var factory = new ApiFactory { DockerSocketPath = engine.SocketPath };
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });
        await DockerApiTests.SignInAsync(client);

        using var import = await client.PostAsync("/api/docker/import", null);
        Assert.True(import.StatusCode == HttpStatusCode.NoContent, $"{import.StatusCode}: {await import.Content.ReadAsStringAsync()}");

        using var create = await client.PostAsJsonAsync($"/api/docker/service?swarmId={SwarmId}", new
        {
            name = "coalesce-worker",
            kind = "worker",
            image = $"nginx:alpine@{ImageDigest}"
        });
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        var created = await create.Content.ReadFromJsonAsync<CreateServiceResponse>(JsonOptions);

        // Warm node cache first so concurrent wave exercises /swarm + /services/{id} + /tasks.
        using var warmup = await client.GetAsync($"/api/docker/service/{created!.Id}?swarmId={SwarmId}");
        Assert.Equal(HttpStatusCode.OK, warmup.StatusCode);

        engine.ResetCounts();
        engine.SwarmDelayMs = 150;
        engine.ServiceInspectDelayMs = 150;
        engine.TasksDelayMs = 150;

        var requests = Enumerable.Range(0, 8)
            .Select(_ => client.GetAsync($"/api/docker/service/{created.Id}?swarmId={SwarmId}"))
            .ToArray();
        var responses = await Task.WhenAll(requests);
        foreach (var response in responses)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            response.Dispose();
        }

        // Coalescing should collapse concurrent callers dramatically below 8 upstream calls.
        Assert.Equal(0, engine.InfoCalls);
        Assert.InRange(engine.SwarmCalls, 1, 2);
        Assert.InRange(engine.ServiceInspectCalls, 1, 2);
        Assert.InRange(engine.TasksCalls, 1, 2);
    }

    [Fact]
    public async Task RemoteInspect_ValidatesManagerOnceCachesReadMetadata_AndDetectsRemoteManagerLossAndMismatch()
    {
        await using var engine = await CountingDockerEngine.StartAsync(SwarmId);
        await using var server = await AgentGrpcTests.TestGrpcControlPlane.StartAsync();
        using var agentDir = new TempDirectory();
        using var docker = new DockerService(engine.SocketPath);
        using var caddy = CaddyService.ConnectToSocket(engine.SocketPath);
        var token = await server.CreateTokenAsync();
        var runner = AgentGrpcTests.CreateRunner(server, agentDir.Path, token.Token,
            new AgentCommandHandler(docker, caddy));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var running = runner.RunAsync(ct: cts.Token);
        try
        {
            while (!server.Sessions.TryGet(token.ClusterId, out _))
                await Task.Delay(50, cts.Token);

            using var factory = new ApiFactory { DeploymentPollIntervalMs = 60_000 };
            using var api = factory.WithWebHostBuilder(builder =>
                builder.ConfigureServices(services => services.AddSingleton(server.Sessions)));
            using (var seedScope = api.Services.CreateScope())
            {
                var enrollmentStore = seedScope.ServiceProvider.GetRequiredService<IAgentEnrollmentStore>();
                await enrollmentStore.RecordEnrollmentAsync(
                    token.ClusterId, "remote-perf", "0.1.0-test", "PERF-SERIAL", DateTimeOffset.UtcNow.AddDays(90));
            }

            using var client = api.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
            await DockerApiTests.SignInAsync(client);

            var basePath = $"/api/agents/{token.ClusterId}/docker";
            using var create = await client.PostAsJsonAsync($"{basePath}/service?swarmId={SwarmId}", new
            {
                name = "remote-worker",
                kind = "worker",
                image = $"nginx:alpine@{ImageDigest}",
                secrets = new[] { new { name = "remote_secret", value = "remote-secret-val-1" } }
            });
            Assert.Equal(HttpStatusCode.OK, create.StatusCode);
            var created = await create.Content.ReadFromJsonAsync<CreateServiceResponse>(JsonOptions);

            // Warm node cache.
            using var warm = await client.GetAsync($"{basePath}/service/{created!.Id}?swarmId={SwarmId}");
            Assert.Equal(HttpStatusCode.OK, warm.StatusCode);

            // Steady-state remote inspect: single /swarm check (no double check!), 0 /info, 0 /nodes, 0 /secrets.
            engine.ResetCounts();
            var inspect = await client.GetFromJsonAsync<ServiceListItemResponse>(
                $"{basePath}/service/{created.Id}?swarmId={SwarmId}", JsonOptions);
            Assert.NotNull(inspect);
            Assert.Equal(0, engine.InfoCalls);
            Assert.Equal(1, engine.SwarmCalls);
            Assert.Equal(1, engine.ServiceInspectCalls);
            Assert.Equal(1, engine.TasksCalls);
            Assert.Equal(0, engine.NodesCalls);
            Assert.Equal(0, engine.SecretsCalls);
            Assert.Equal("manager-host", Assert.Single(inspect!.Tasks!).NodeHostname);
            Assert.Equal(1, Assert.Single(inspect.Settings!.Secrets).ActiveVersion);

            // Remote manager loss -> immediate 409.
            engine.IsActiveManager = false;
            using var lost = await client.GetAsync($"{basePath}/service/{created.Id}?swarmId={SwarmId}");
            Assert.Equal(HttpStatusCode.Conflict, lost.StatusCode);

            // Remote cluster mismatch -> immediate 409.
            engine.IsActiveManager = true;
            engine.CurrentSwarmId = "swarm-other-remote";
            using var mismatch = await client.GetAsync($"{basePath}/service/{created.Id}?swarmId={SwarmId}");
            Assert.Equal(HttpStatusCode.Conflict, mismatch.StatusCode);
        }
        finally
        {
            cts.Cancel();
            await running;
        }
    }

    [Fact]
    public async Task RoutineInspection_SuppressesEfCommandInfoLogs_WhileKeepingWarningsAndSecretRedaction()
    {
        await using var engine = await CountingDockerEngine.StartAsync(SwarmId);
        var loggerProvider = new FilteredCapturingLoggerProvider();
        using var baseFactory = new ApiFactory { DockerSocketPath = engine.SocketPath };
        using var factory = baseFactory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureLogging((context, logging) =>
            {
                logging.ClearProviders();
                logging.AddConfiguration(context.Configuration.GetSection("Logging"));
                logging.AddProvider(loggerProvider);
            });
        });

        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false
        });
        await DockerApiTests.SignInAsync(client);

        using var import = await client.PostAsync("/api/docker/import", null);
        Assert.True(import.StatusCode == HttpStatusCode.NoContent, $"{import.StatusCode}: {await import.Content.ReadAsStringAsync()}");

        const string secretSentinel = "unhost-secret-redaction-sentinel-98765";
        using var create = await client.PostAsJsonAsync($"/api/docker/service?swarmId={SwarmId}", new
        {
            name = "log-check-worker",
            kind = "worker",
            image = $"nginx:alpine@{ImageDigest}",
            secrets = new[] { new { name = "sentinel", value = secretSentinel } }
        });
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        var created = await create.Content.ReadFromJsonAsync<CreateServiceResponse>(JsonOptions);

        // Verify secret values never leaked during secret creation or setup.
        Assert.DoesNotContain(loggerProvider.Entries, entry =>
            entry.Message.Contains(secretSentinel, StringComparison.Ordinal));

        loggerProvider.Entries.Clear();
        for (var i = 0; i < 3; i++)
        {
            using var inspect = await client.GetAsync($"/api/docker/service/{created!.Id}?swarmId={SwarmId}");
            Assert.Equal(HttpStatusCode.OK, inspect.StatusCode);
        }

        // Verify routine EF Core SQL command Information logs are suppressed.
        Assert.DoesNotContain(loggerProvider.Entries, entry =>
            entry.Category.StartsWith("Microsoft.EntityFrameworkCore.Database.Command", StringComparison.Ordinal) &&
            entry.Level <= LogLevel.Information);

        // Verify Warning+ EF diagnostics remain enabled by configuration.
        var efLogger = factory.Services.GetRequiredService<ILoggerFactory>()
            .CreateLogger("Microsoft.EntityFrameworkCore.Database.Command");
        Assert.False(efLogger.IsEnabled(LogLevel.Information));
        Assert.True(efLogger.IsEnabled(LogLevel.Warning));
        Assert.True(efLogger.IsEnabled(LogLevel.Error));

        // Verify secret values never leaked into captured logs.
        Assert.DoesNotContain(loggerProvider.Entries, entry =>
            entry.Message.Contains(secretSentinel, StringComparison.Ordinal));
    }

    [Fact]
    public async Task DockerReadCache_StalledResponseBodyTimesOutWithoutWedgingSubsequentReads_AndBadRequestRenegotiatesApiPrefix()
    {
        var versionCalls = 0;
        var swarmCalls = 0;
        var stallNextSwarmBody = true;
        var rejectNextWith400 = false;

        using var handler = new DelegateHttpMessageHandler(async (request, ct) =>
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (path == "/version")
            {
                Interlocked.Increment(ref versionCalls);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"Version":"29.10.1","ApiVersion":"1.47","MinAPIVersion":"1.42"}""", System.Text.Encoding.UTF8, "application/json")
                };
            }

            if (path.EndsWith("/swarm", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref swarmCalls);
                if (rejectNextWith400)
                {
                    rejectNextWith400 = false;
                    return new HttpResponseMessage(HttpStatusCode.BadRequest)
                    {
                        Content = new StringContent("""{"message":"client version 1.47 is too new"}""", System.Text.Encoding.UTF8, "application/json")
                    };
                }

                if (stallNextSwarmBody)
                {
                    stallNextSwarmBody = false;
                    // Return headers immediately, then stall the body stream until cancelled.
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StallingStreamContent()
                    };
                }

                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"ID":"swarm-timeout-test","JoinTokens":{"Worker":"w","Manager":"m"}}""", System.Text.Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var docker = new DockerService(handler);

        // 1. Stalled response body under ResponseHeadersRead + singleflight must cancel on timeout
        //    and unregister from _inFlight so subsequent reads succeed immediately.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            docker.ReadCache.CoalesceAsync(
                "swarm",
                ct => docker.GetSwarmAsync(ct),
                CancellationToken.None,
                upstreamTimeout: TimeSpan.FromMilliseconds(200)));

        var recovered = await docker.GetSwarmCoalescedAsync(CancellationToken.None);
        Assert.Equal("swarm-timeout-test", recovered.Id);
        Assert.Equal(2, Volatile.Read(ref swarmCalls));

        // 2. HTTP 400 (e.g. daemon replacement rejecting cached API version) must clear _apiPrefix
        //    so the next call renegotiates /version.
        var versionsBefore400 = Volatile.Read(ref versionCalls);
        rejectNextWith400 = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => docker.GetSwarmAsync(CancellationToken.None));

        var afterRenegotiation = await docker.GetSwarmAsync(CancellationToken.None);
        Assert.Equal("swarm-timeout-test", afterRenegotiation.Id);
        Assert.True(Volatile.Read(ref versionCalls) > versionsBefore400);
    }

    [Fact]
    public void DockerReadCache_ReplaceApplicationSecretsIsAuthoritativeAndEnforcesCapacity()
    {
        var cache = new DockerReadCache();
        var s1 = new Unhost.Docker.Models.DockerSecret("sec-1", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
            new Unhost.Docker.Models.DockerSecretSpec("name-1", null));
        var s2 = new Unhost.Docker.Models.DockerSecret("sec-2", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
            new Unhost.Docker.Models.DockerSecretSpec("name-2", null));

        cache.ReplaceApplicationSecrets("sw", "app", "intent", new Dictionary<string, Unhost.Docker.Models.DockerSecret>
        {
            ["sec-1"] = s1,
            ["sec-2"] = s2
        });
        Assert.True(cache.TryGetManagedSecrets("sw", "app", "intent", ["sec-1", "sec-2"], out _));

        // Authoritative replacement omitting sec-2 must evict sec-2.
        cache.ReplaceApplicationSecrets("sw", "app", "intent", new Dictionary<string, Unhost.Docker.Models.DockerSecret>
        {
            ["sec-1"] = s1
        });
        Assert.True(cache.TryGetManagedSecrets("sw", "app", "intent", ["sec-1"], out _));
        Assert.False(cache.TryGetManagedSecrets("sw", "app", "intent", ["sec-2"], out _));

        // Oversized batch (> 4096) is skipped instead of exceeding capacity.
        var oversized = new Dictionary<string, Unhost.Docker.Models.DockerSecret>(4100);
        for (var i = 0; i < 4100; i++)
        {
            var id = $"sec-big-{i}";
            oversized[id] = new Unhost.Docker.Models.DockerSecret(id, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
                new Unhost.Docker.Models.DockerSecretSpec(id, null));
        }
        cache.ReplaceApplicationSecrets("sw", "big-app", "intent-big", oversized);
        Assert.False(cache.TryGetManagedSecrets("sw", "big-app", "intent-big", ["sec-big-0"], out _));
    }

    [Fact]
    public void DockerReadCache_RejectsOutOfOrderSecretPublicationAfterEvictionOrNewerReplacement()
    {
        var cache = new DockerReadCache();
        var oldSecret = new Unhost.Docker.Models.DockerSecret("sec-old", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
            new Unhost.Docker.Models.DockerSecretSpec("old-name", new Dictionary<string, string> { ["unhost.secret.version"] = "1" }));
        var newSecret = new Unhost.Docker.Models.DockerSecret("sec-new", null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
            new Unhost.Docker.Models.DockerSecretSpec("new-name", new Dictionary<string, string> { ["unhost.secret.version"] = "2" }));

        // Capture revision before an older fetch starts.
        var staleRevision = cache.CaptureSecretRevision();

        // While the older fetch is in flight, a newer replacement publishes sec-new (or deletes sec-old).
        Assert.True(cache.ReplaceApplicationSecrets(
            "sw", "app", "intent",
            new Dictionary<string, Unhost.Docker.Models.DockerSecret> { ["sec-new"] = newSecret },
            expectedRevision: staleRevision));

        // The older listing finishes late and attempts to publish sec-old with its pre-fetch revision -> must be rejected.
        Assert.False(cache.ReplaceApplicationSecrets(
            "sw", "app", "intent",
            new Dictionary<string, Unhost.Docker.Models.DockerSecret> { ["sec-old"] = oldSecret },
            expectedRevision: staleRevision));

        // sec-new remains cached and sec-old was not resurrected.
        Assert.True(cache.TryGetManagedSecrets("sw", "app", "intent", ["sec-new"], out _));
        Assert.False(cache.TryGetManagedSecrets("sw", "app", "intent", ["sec-old"], out _));

        // Similarly, an eviction while a fetch is in flight prevents the stale fetch from repopulating deleted secrets.
        var preDeleteRevision = cache.CaptureSecretRevision();
        cache.EvictSecret("sec-new");
        Assert.False(cache.ReplaceApplicationSecrets(
            "sw", "app", "intent",
            new Dictionary<string, Unhost.Docker.Models.DockerSecret> { ["sec-new"] = newSecret },
            expectedRevision: preDeleteRevision));
        Assert.False(cache.TryGetManagedSecrets("sw", "app", "intent", ["sec-new"], out _));
    }

    [Fact]
    public async Task DockerService_OpenServiceLogsRenegotiatesApiPrefixOnBadRequest()
    {
        var versionCalls = 0;
        var logRequestPaths = new ConcurrentQueue<string>();
        var currentApiVersion = "1.47";
        var rejectOldPrefixWith400 = false;

        using var handler = new DelegateHttpMessageHandler((request, _) =>
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (path == "/version")
            {
                Interlocked.Increment(ref versionCalls);
                var versionJson = $$"""{"Version":"29.10.1","ApiVersion":"{{currentApiVersion}}","MinAPIVersion":"1.42"}""";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(versionJson, System.Text.Encoding.UTF8, "application/json")
                });
            }

            if (path.Contains("/logs", StringComparison.Ordinal))
            {
                logRequestPaths.Enqueue(path);
                if (rejectOldPrefixWith400 && path.StartsWith("/v1.47/", StringComparison.Ordinal))
                {
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest)
                    {
                        Content = new StringContent("""{"message":"client version 1.47 is too new"}""", System.Text.Encoding.UTF8, "application/json")
                    });
                }

                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent([])
                });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        using var docker = new DockerService(handler);

        // Warm prefix to /v1.47.
        using (var initial = await docker.OpenServiceLogsAsync("svc-1", 10, CancellationToken.None, follow: false))
        {
            Assert.Equal(HttpStatusCode.OK, initial.StatusCode);
        }
        Assert.Equal(1, Volatile.Read(ref versionCalls));

        // Simulate daemon downgrade to 1.45 where /v1.47 returns HTTP 400.
        currentApiVersion = "1.45";
        rejectOldPrefixWith400 = true;
        using (var failed = await docker.OpenServiceLogsAsync("svc-1", 10, CancellationToken.None, follow: false))
        {
            Assert.Equal(HttpStatusCode.BadRequest, failed.StatusCode);
        }

        // Subsequent OpenServiceLogsAsync must renegotiate /version -> /v1.45 and succeed.
        using (var recovered = await docker.OpenServiceLogsAsync("svc-1", 10, CancellationToken.None, follow: false))
        {
            Assert.Equal(HttpStatusCode.OK, recovered.StatusCode);
        }
        Assert.Equal(2, Volatile.Read(ref versionCalls));
        Assert.Contains(logRequestPaths, p => p.StartsWith("/v1.45/services/svc-1/logs", StringComparison.Ordinal));
    }

    private sealed class DelegateHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private sealed class StallingStreamContent : HttpContent
    {
        public StallingStreamContent()
        {
            Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            Task.CompletedTask;

        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken) =>
            Task.FromResult<Stream>(new StallingReadStream());

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        private sealed class StallingReadStream : Stream
        {
            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return 0;
            }
            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
                ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }

    private sealed class FilteredCapturingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<(string Category, LogLevel Level, string Message)> Entries { get; } = new();
        public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, Entries);
        public void Dispose() { }

        private sealed class CapturingLogger(
            string category,
            ConcurrentQueue<(string Category, LogLevel Level, string Message)> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                var msg = formatter(state, exception);
                if (exception is not null)
                    msg += "\n" + exception;
                entries.Enqueue((category, logLevel, msg));
            }
        }
    }

    private sealed class TempDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "unhost-perf-tests", Guid.NewGuid().ToString("N"));
        public TempDirectory() => Directory.CreateDirectory(Path);
        public void Dispose() { try { Directory.Delete(Path, recursive: true); } catch { } }
    }

    private sealed record StoredSecret(string Id, string Name, Dictionary<string, string> Labels, DateTimeOffset CreatedAt);

    private sealed class CountingDockerEngine(WebApplication app, string dir, string socketPath) : IAsyncDisposable
    {
        private static readonly JsonSerializerOptions PascalJson = new();
        private readonly ConcurrentDictionary<string, StoredSecret> _secrets = new(StringComparer.Ordinal);
        private JsonElement? _ingressSpec;
        private JsonElement? _currentSpec;
        private JsonElement? _previousSpec;
        private JsonElement? _runningTaskSpec;
        private ulong _serviceVersion = 1;
        private int _secretCounter;

        private int _infoCalls;
        private int _swarmCalls;
        private int _serviceInspectCalls;
        private int _tasksCalls;
        private int _nodesCalls;
        private int _secretsCalls;

        public string SocketPath { get; } = socketPath;
        public string CurrentSwarmId { get; set; } = SwarmId;
        public bool IsActiveManager { get; set; } = true;
        public bool IsLocked { get; set; }
        public bool FreezeRunningTaskSpec { get; set; }
        public int SwarmDelayMs { get; set; }
        public int ServiceInspectDelayMs { get; set; }
        public int TasksDelayMs { get; set; }

        public int InfoCalls => Volatile.Read(ref _infoCalls);
        public int SwarmCalls => Volatile.Read(ref _swarmCalls);
        public int ServiceInspectCalls => Volatile.Read(ref _serviceInspectCalls);
        public int TasksCalls => Volatile.Read(ref _tasksCalls);
        public int NodesCalls => Volatile.Read(ref _nodesCalls);
        public int SecretsCalls => Volatile.Read(ref _secretsCalls);

        public void ResetCounts()
        {
            Interlocked.Exchange(ref _infoCalls, 0);
            Interlocked.Exchange(ref _swarmCalls, 0);
            Interlocked.Exchange(ref _serviceInspectCalls, 0);
            Interlocked.Exchange(ref _tasksCalls, 0);
            Interlocked.Exchange(ref _nodesCalls, 0);
            Interlocked.Exchange(ref _secretsCalls, 0);
        }

        public void SyncRunningTaskToCurrentSpec()
        {
            if (_currentSpec is { } spec && spec.TryGetProperty("TaskTemplate", out var tt))
                _runningTaskSpec = tt.Clone();
        }

        public void SimulateOutOfBandSecretRotation(string logicalName, int newVersion)
        {
            if (_currentSpec is not { } spec)
                return;

            var labels = spec.GetProperty("Labels");
            var appName = labels.GetProperty("unhost.application").GetString()!;
            var intentId = labels.GetProperty("unhost.intent").GetString()!;
            var newId = $"sec-oob-{Interlocked.Increment(ref _secretCounter)}";
            var dockerName = $"uh-oob-{logicalName}-v{newVersion}";
            var secretLabels = ApplicationSettings.BuildSecretLabels(
                CurrentSwarmId, appName, intentId, logicalName, logicalName, newVersion,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                "unhost.swarm", "unhost.application", "unhost.intent");
            _secrets[newId] = new StoredSecret(newId, dockerName, secretLabels, DateTimeOffset.UtcNow);

            var specDict = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(spec.GetRawText())!;
            var taskDict = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(specDict["TaskTemplate"].GetRawText())!;
            var containerDict = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(taskDict["ContainerSpec"].GetRawText())!;
            var updatedRefs = new[]
            {
                new
                {
                    SecretID = newId,
                    SecretName = dockerName,
                    File = new { Name = logicalName, UID = "0", GID = "0", Mode = 292U }
                }
            };
            containerDict["Secrets"] = JsonSerializer.SerializeToElement(updatedRefs);
            taskDict["ContainerSpec"] = JsonSerializer.SerializeToElement(containerDict);
            specDict["TaskTemplate"] = JsonSerializer.SerializeToElement(taskDict);

            _previousSpec = _currentSpec;
            _currentSpec = JsonSerializer.SerializeToElement(specDict);
            _runningTaskSpec = _currentSpec.Value.GetProperty("TaskTemplate").Clone();
            _serviceVersion++;
        }

        public static async Task<CountingDockerEngine> StartAsync(string swarmId)
        {
            var dir = Path.Combine(Path.GetTempPath(), $"unhost-perf-docker-{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            var socketPath = Path.Combine(dir, "docker.sock");

            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.Services.ConfigureHttpJsonOptions(options =>
            {
                options.SerializerOptions.PropertyNamingPolicy = null;
            });
            builder.WebHost.ConfigureKestrel(k => k.ListenUnixSocket(socketPath));
            var app = builder.Build();
            var engine = new CountingDockerEngine(app, dir, socketPath) { CurrentSwarmId = swarmId };

            app.MapGet("/version", () => new { Version = "29.10.1", ApiVersion = "1.47", MinAPIVersion = "1.42" });

            var api = app.MapGroup("/v1.47");
            api.MapGet("/info", () =>
            {
                Interlocked.Increment(ref engine._infoCalls);
                var state = engine.IsLocked ? "locked" : engine.IsActiveManager ? "active" : "inactive";
                return Results.Json(new
                {
                    ServerVersion = "29.10.1",
                    Swarm = new { LocalNodeState = state, ControlAvailable = engine.IsActiveManager && !engine.IsLocked, NodeID = "node-mgr-1" }
                });
            });

            api.MapGet("/swarm", async () =>
            {
                Interlocked.Increment(ref engine._swarmCalls);
                if (engine.SwarmDelayMs > 0)
                    await Task.Delay(engine.SwarmDelayMs);

                if (engine.IsLocked)
                {
                    return Results.Json(
                        new { message = "Swarm is encrypted and needs to be unlocked before it can be used." },
                        statusCode: StatusCodes.Status503ServiceUnavailable);
                }
                if (!engine.IsActiveManager)
                {
                    return Results.Json(
                        new { message = "This node is not a swarm manager. Use \"docker swarm init\" or \"docker swarm join\" to connect this node to swarm and try again." },
                        statusCode: StatusCodes.Status503ServiceUnavailable);
                }

                return Results.Json(new
                {
                    ID = engine.CurrentSwarmId,
                    JoinTokens = new { Worker = "SWMTKN-1-worker-test", Manager = "SWMTKN-1-manager-test" }
                });
            });

            api.MapGet("/nodes", () =>
            {
                Interlocked.Increment(ref engine._nodesCalls);
                return Results.Json(new[]
                {
                    new
                    {
                        ID = "node-mgr-1",
                        Spec = new { Role = "manager", Availability = "active" },
                        Description = new { Hostname = "manager-host" },
                        Status = new { State = "ready" },
                        ManagerStatus = new { Addr = "127.0.0.1:2377" }
                    }
                });
            });

            api.MapGet("/networks/unhost-ingress", () => Results.Json(new
            {
                Id = "net-ingress-1",
                Name = "unhost-ingress",
                Driver = "overlay",
                Scope = "swarm",
                Labels = new Dictionary<string, string> { ["unhost.ingress.swarm"] = engine.CurrentSwarmId }
            }));
            api.MapPost("/networks/create", () => Results.Json(new { Id = "net-ingress-1" }, statusCode: 201));
            api.MapGet("/distribution/{**path}", () => Results.Json(new
            {
                Descriptor = new { digest = ImageDigest, mediaType = "application/vnd.oci.image.index.v1+json", size = 1024 }
            }));
            api.MapGet("/volumes/{name}", (string name) => Results.Json(new
            {
                Name = name,
                Driver = "local",
                Labels = new Dictionary<string, string>
                {
                    ["unhost.ingress.swarm"] = engine.CurrentSwarmId,
                    ["unhost.ingress.admin"] = "true"
                }
            }));
            api.MapPost("/volumes/create", () => Results.Json(new { Name = "vol", Driver = "local" }, statusCode: 201));

            api.MapGet("/services", (HttpRequest request) =>
            {
                var list = new List<object>();
                if (engine._ingressSpec is { } ingressSpec)
                {
                    list.Add(new
                    {
                        ID = "ingress-service-1",
                        Version = new { Index = 1UL },
                        Spec = ingressSpec,
                        ServiceStatus = new { RunningTasks = 1UL, DesiredTasks = 1UL }
                    });
                }

                if (engine._currentSpec is { } spec)
                {
                    var nameFilter = request.Query["filters"].ToString();
                    var appName = spec.GetProperty("Name").GetString()!;
                    if (string.IsNullOrEmpty(nameFilter) || nameFilter.Contains(appName, StringComparison.Ordinal))
                    {
                        list.Add(BuildServicePayload(engine));
                    }
                }
                return Results.Json(list);
            });

            api.MapPost("/services/create", async (HttpRequest request) =>
            {
                using var doc = await JsonDocument.ParseAsync(request.Body);
                var spec = doc.RootElement.Clone();
                var name = spec.GetProperty("Name").GetString();
                if (name == SwarmIngress.IngressName)
                {
                    engine._ingressSpec = spec;
                    return Results.Json(new { ID = "ingress-service-1" }, statusCode: 201);
                }

                engine._currentSpec = spec;
                engine._previousSpec = null;
                engine._runningTaskSpec = spec.GetProperty("TaskTemplate").Clone();
                engine._serviceVersion = 1;
                return Results.Json(new { ID = "svc-perf-0000000000000001" }, statusCode: 201);
            });

            api.MapGet("/services/{id}", async (string id) =>
            {
                if (id == SwarmIngress.IngressName || id == "ingress-service-1")
                {
                    if (engine._ingressSpec is not { } ingressSpec)
                        return Results.NotFound(new { message = "ingress not found" });

                    return Results.Json(new
                    {
                        ID = "ingress-service-1",
                        Version = new { Index = 1UL },
                        Spec = ingressSpec,
                        ServiceStatus = new { RunningTasks = 1UL, DesiredTasks = 1UL }
                    });
                }

                Interlocked.Increment(ref engine._serviceInspectCalls);
                if (engine.ServiceInspectDelayMs > 0)
                    await Task.Delay(engine.ServiceInspectDelayMs);

                if (engine._currentSpec is null || id != "svc-perf-0000000000000001")
                    return Results.NotFound(new { message = "service not found" });

                return Results.Json(BuildServicePayload(engine));
            });

            api.MapPost("/services/{id}/update", async (string id, HttpRequest request) =>
            {
                using var doc = await JsonDocument.ParseAsync(request.Body);
                engine._previousSpec = engine._currentSpec;
                engine._currentSpec = doc.RootElement.Clone();
                if (!engine.FreezeRunningTaskSpec)
                    engine._runningTaskSpec = engine._currentSpec.Value.GetProperty("TaskTemplate").Clone();
                engine._serviceVersion++;
                return Results.Json(new { Warnings = (string[]?)null });
            });

            api.MapGet("/tasks", async (HttpRequest request) =>
            {
                var filters = request.Query["filters"].ToString();
                if (filters.Contains("ingress-service-1", StringComparison.Ordinal))
                {
                    var ingressNow = DateTimeOffset.UtcNow;
                    return Results.Json(new[]
                    {
                        new
                        {
                            ID = "task-ingress-1",
                            ServiceID = "ingress-service-1",
                            NodeID = "node-mgr-1",
                            DesiredState = "running",
                            Slot = 1UL,
                            CreatedAt = ingressNow,
                            UpdatedAt = ingressNow,
                            Status = new { State = "running", Message = "started", Timestamp = ingressNow },
                            Spec = engine._ingressSpec?.GetProperty("TaskTemplate")
                        }
                    });
                }

                Interlocked.Increment(ref engine._tasksCalls);
                if (engine.TasksDelayMs > 0)
                    await Task.Delay(engine.TasksDelayMs);
                if (engine._currentSpec is null)
                    return Results.Json(Array.Empty<object>());

                var now = DateTimeOffset.UtcNow;
                return Results.Json(new[]
                {
                    new
                    {
                        ID = "task-perf-1",
                        ServiceID = "svc-perf-0000000000000001",
                        NodeID = "node-mgr-1",
                        DesiredState = "running",
                        Slot = 1UL,
                        CreatedAt = now,
                        UpdatedAt = now,
                        Status = new { State = "running", Message = "started", Timestamp = now },
                        Spec = engine._runningTaskSpec
                    }
                });
            });

            api.MapPost("/secrets/create", async (HttpRequest request) =>
            {
                using var doc = await JsonDocument.ParseAsync(request.Body);
                var name = doc.RootElement.GetProperty("Name").GetString()!;
                var labels = doc.RootElement.TryGetProperty("Labels", out var l)
                    ? l.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString() ?? "", StringComparer.Ordinal)
                    : new Dictionary<string, string>(StringComparer.Ordinal);
                var id = $"sec-perf-{Interlocked.Increment(ref engine._secretCounter)}";
                engine._secrets[id] = new StoredSecret(id, name, labels, DateTimeOffset.UtcNow);
                return Results.Json(new { ID = id }, statusCode: 201);
            });

            api.MapGet("/secrets", () =>
            {
                Interlocked.Increment(ref engine._secretsCalls);
                var payload = engine._secrets.Values.Select(s => new
                {
                    ID = s.Id,
                    CreatedAt = s.CreatedAt,
                    UpdatedAt = s.CreatedAt,
                    Spec = new { Name = s.Name, Labels = s.Labels }
                }).ToArray();
                return Results.Json(payload);
            });

            api.MapDelete("/secrets/{id}", (string id) =>
            {
                engine._secrets.TryRemove(id, out _);
                return Results.NoContent();
            });

            app.MapGet("/config", (HttpResponse response) =>
            {
                response.Headers.ETag = "\"/config/ test\"";
                return Results.Json(new
                {
                    apps = new { http = new { servers = new { unhost = new { listen = new[] { ":443" }, routes = Array.Empty<object>() } } } }
                });
            });

            await app.StartAsync();
            return engine;
        }

        private static object BuildServicePayload(CountingDockerEngine engine) => new
        {
            ID = "svc-perf-0000000000000001",
            Version = new { Index = engine._serviceVersion },
            Spec = engine._currentSpec,
            PreviousSpec = engine._previousSpec,
            ServiceStatus = new { RunningTasks = 1UL, DesiredTasks = 1UL },
            UpdateStatus = engine.FreezeRunningTaskSpec
                ? new { State = "updating", Message = "update in progress", StartedAt = DateTimeOffset.UtcNow.AddSeconds(-5) }
                : new { State = "completed", Message = "update completed", StartedAt = DateTimeOffset.UtcNow.AddMinutes(-2) }
        };

        public async ValueTask DisposeAsync()
        {
            await app.StopAsync();
            await app.DisposeAsync();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
