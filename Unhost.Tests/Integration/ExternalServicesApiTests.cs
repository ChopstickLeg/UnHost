extern alias AgentApp;

using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentApp::Unhost.Agent;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Unhost.Agent.V1;
using Unhost.API.Agents;
using Unhost.Application;
using Unhost.Application.Models.DTO.Response;
using Unhost.Caddy;
using Unhost.Database;
using Unhost.Docker;

namespace Unhost.Tests.Integration;

public sealed class ExternalServicesApiTests
{
    private const string SwarmId = "swarm-ext";
    private const string Scope = "?swarmId=" + SwarmId;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task ClusterImport_PreservesExistingExternalServices_AndExposesStatusTasksAndLogs()
    {
        await using var engine = await ExternalSwarmEngine.StartAsync(SwarmId);
        engine.SeedDefaultExternalServices();
        var originalSnapshot = engine.SnapshotExternalServices();

        using var factory = new ApiFactory
        {
            DockerSocketPath = engine.SocketPath,
            CaddyAdminSocketPath = engine.CaddySocketPath,
            DeploymentPollIntervalMs = 60_000
        };
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        await DockerApiTests.SignInAsync(client);

        using var import = await client.PostAsync("/api/docker/import", null);
        Assert.Equal(HttpStatusCode.NoContent, import.StatusCode);

        // Cluster import must never mutate or remove pre-existing external services.
        Assert.Equal(0, engine.ExternalUpdateCount);
        Assert.Equal(0, engine.ExternalRemoveCount);
        Assert.Equal(originalSnapshot, engine.SnapshotExternalServices());

        // List discovers all external services, distinguishes them from UnHost apps, and omits Caddy ingress + task list.
        var listed = await client.GetFromJsonAsync<ServiceListItemResponse[]>("/api/docker/services" + Scope, JsonOptions);
        Assert.NotNull(listed);
        Assert.Equal(4, listed.Length);
        Assert.All(listed, item =>
        {
            Assert.False(item.Managed);
            Assert.Null(item.Kind);
            Assert.Null(item.Settings);
            Assert.Null(item.Tasks);
        });

        var replicated = Assert.Single(listed, item => item.Id == "ext-web");
        Assert.Equal("replicated", replicated.ServiceMode);
        Assert.True(replicated.CanScale);
        Assert.True(replicated.CanRestart);
        Assert.Equal("payments", replicated.StackName);
        Assert.Equal("json-file", replicated.LogDriver);
        Assert.Equal(2UL, replicated.DesiredReplicas);
        Assert.Equal(2UL, replicated.RunningReplicas);
        Assert.Equal("ready", replicated.RolloutStatus);

        var global = Assert.Single(listed, item => item.Id == "ext-agent");
        Assert.Equal("global", global.ServiceMode);
        Assert.False(global.CanScale);
        Assert.True(global.CanRestart);
        Assert.Equal("none", global.LogDriver);

        var replicatedJob = Assert.Single(listed, item => item.Id == "ext-job");
        Assert.Equal("replicated-job", replicatedJob.ServiceMode);
        Assert.False(replicatedJob.CanScale);
        Assert.False(replicatedJob.CanRestart);
        Assert.Equal(3UL, replicatedJob.DesiredReplicas);
        Assert.Equal(1UL, replicatedJob.CompletedTasks);
        Assert.Equal(0UL, replicatedJob.RunningReplicas);
        Assert.Equal("running", replicatedJob.RolloutStatus);

        var globalJob = Assert.Single(listed, item => item.Id == "ext-global-job");
        Assert.Equal("global-job", globalJob.ServiceMode);
        Assert.False(globalJob.CanScale);
        Assert.False(globalJob.CanRestart);
        Assert.Equal(2UL, globalJob.DesiredReplicas);
        Assert.Equal(2UL, globalJob.CompletedTasks);
        Assert.Equal(0UL, globalJob.RunningReplicas);
        Assert.Equal("completed", globalJob.RolloutStatus);

        // Single-service inspect of a rerun job filters out completed tasks from earlier JobIterations.
        var inspectedJob = await client.GetFromJsonAsync<ServiceListItemResponse>("/api/docker/service/ext-job" + Scope, JsonOptions);
        Assert.NotNull(inspectedJob);
        Assert.Equal(3UL, inspectedJob.DesiredReplicas);
        Assert.Equal(1UL, inspectedJob.CompletedTasks);
        Assert.Equal("running", inspectedJob.RolloutStatus);

        var inspectedGlobalJob = await client.GetFromJsonAsync<ServiceListItemResponse>("/api/docker/service/ext-global-job" + Scope, JsonOptions);
        Assert.NotNull(inspectedGlobalJob);
        Assert.Equal(2UL, inspectedGlobalJob.DesiredReplicas);
        Assert.Equal(2UL, inspectedGlobalJob.CompletedTasks);
        Assert.Equal("completed", inspectedGlobalJob.RolloutStatus);

        // Global job with pending tasks whose DesiredState is "complete" (SwarmKit convention) must NOT report completed.
        engine.SetPendingGlobalJobIteration("ext-global-job", iteration: 2);
        var pendingGlobalJob = await client.GetFromJsonAsync<ServiceListItemResponse>("/api/docker/service/ext-global-job" + Scope, JsonOptions);
        Assert.NotNull(pendingGlobalJob);
        Assert.Equal(2UL, pendingGlobalJob.DesiredReplicas);
        Assert.Equal(1UL, pendingGlobalJob.CompletedTasks);
        Assert.Equal("running", pendingGlobalJob.RolloutStatus);

        // Single-service inspect returns tasks with resolved node hostnames and never leaks external env/secrets.
        var inspectedJson = await client.GetStringAsync("/api/docker/service/ext-web" + Scope);
        Assert.DoesNotContain("EXTERNAL_DB_PASSWORD", inspectedJson, StringComparison.Ordinal);
        var inspected = JsonSerializer.Deserialize<ServiceListItemResponse>(inspectedJson, JsonOptions)!;
        Assert.False(inspected.Managed);
        Assert.Equal("replicated", inspected.ServiceMode);
        Assert.True(inspected.CanScale);
        Assert.True(inspected.CanRestart);
        Assert.Equal("payments", inspected.StackName);
        Assert.NotNull(inspected.Tasks);
        Assert.Equal(2, inspected.Tasks.Length);
        Assert.Contains(inspected.Tasks, t => t.TaskId == "task-web-1" && t.Slot == 1 && t.NodeHostname == "manager-1" && t.State == "running");
        Assert.Contains(inspected.Tasks, t => t.TaskId == "task-web-2" && t.Slot == 2 && t.NodeHostname == "worker-1" && t.State == "running");

        // Supported logs stream works; unsupported logging driver returns 501.
        using (var logs = await client.GetAsync("/api/docker/service/ext-web/logs" + Scope + "&tail=10", HttpCompletionOption.ResponseHeadersRead))
        {
            Assert.Equal(HttpStatusCode.OK, logs.StatusCode);
            using var reader = new StreamReader(await logs.Content.ReadAsStreamAsync());
            var text = await reader.ReadToEndAsync();
            Assert.Contains("external service ready", text);
        }

        using var unsupportedLogs = await client.GetAsync("/api/docker/service/ext-agent/logs" + Scope + "&tail=10");
        Assert.Equal(HttpStatusCode.NotImplemented, unsupportedLogs.StatusCode);
        Assert.Contains("logging driver", await unsupportedLogs.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task ExternalScaleAndRestart_UpdateOnlyRelevantFields_EnforceModesAndProtectOwnership()
    {
        await using var engine = await ExternalSwarmEngine.StartAsync(SwarmId);
        engine.SeedDefaultExternalServices();

        using var factory = new ApiFactory
        {
            DockerSocketPath = engine.SocketPath,
            CaddyAdminSocketPath = engine.CaddySocketPath,
            DeploymentPollIntervalMs = 60_000
        };
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        await DockerApiTests.SignInAsync(client);
        using (var import = await client.PostAsync("/api/docker/import", null))
            Assert.Equal(HttpStatusCode.NoContent, import.StatusCode);

        var originalWebSpec = engine.GetRawSpec("ext-web");

        // Missing version on external service is rejected with 400 (including on incompatible modes).
        using (var missingScaleVer = await client.PostAsJsonAsync("/api/docker/service/ext-web/scale" + Scope, new { replicas = 4 }))
            Assert.Equal(HttpStatusCode.BadRequest, missingScaleVer.StatusCode);
        using (var missingRestartVer = await RestartAsync(client, "ext-web", "key-no-ver", version: null))
            Assert.Equal(HttpStatusCode.BadRequest, missingRestartVer.StatusCode);
        using (var missingGlobalScaleVer = await client.PostAsJsonAsync("/api/docker/service/ext-agent/scale" + Scope, new { replicas = 2 }))
            Assert.Equal(HttpStatusCode.BadRequest, missingGlobalScaleVer.StatusCode);
        using (var missingJobRestartVer = await RestartAsync(client, "ext-job", "key-job-no-ver", version: null))
            Assert.Equal(HttpStatusCode.BadRequest, missingJobRestartVer.StatusCode);

        // Using service name instead of immutable ID is rejected with 403.
        using (var byNameScale = await client.PostAsJsonAsync("/api/docker/service/payments_web/scale" + Scope + "&version=10", new { replicas = 4 }))
            Assert.Equal(HttpStatusCode.Forbidden, byNameScale.StatusCode);

        // UnHost ingress service cannot be scaled or restarted via external service controls.
        using (var caddyScale = await client.PostAsJsonAsync("/api/docker/service/ingress-caddy/scale" + Scope + "&version=1", new { replicas = 2 }))
            Assert.Equal(HttpStatusCode.Forbidden, caddyScale.StatusCode);
        using (var caddyRestart = await RestartAsync(client, "ingress-caddy", "key-caddy", version: 1))
            Assert.Equal(HttpStatusCode.Forbidden, caddyRestart.StatusCode);

        // Non-operational mutations remain 403 Forbidden for external services.
        using (var updateSpec = await client.PostAsJsonAsync("/api/docker/service/ext-web/update" + Scope + "&version=10", new { }))
            Assert.Equal(HttpStatusCode.Forbidden, updateSpec.StatusCode);
        using (var updateEnv = await client.PutAsJsonAsync("/api/docker/service/ext-web/env" + Scope + "&version=10", new { variables = Array.Empty<object>() }))
            Assert.Equal(HttpStatusCode.Forbidden, updateEnv.StatusCode);
        using (var removeSvc = await client.DeleteAsync("/api/docker/service/ext-web" + Scope))
            Assert.Equal(HttpStatusCode.Forbidden, removeSvc.StatusCode);

        // Scale replicated external service: updates ONLY Mode.Replicated.Replicas and preserves unmodeled fields verbatim.
        using (var scale = await client.PostAsJsonAsync("/api/docker/service/ext-web/scale" + Scope + "&version=10", new { replicas = 4 }))
            Assert.Equal(HttpStatusCode.NoContent, scale.StatusCode);

        Assert.Equal("spec", engine.LastRegistryAuthFrom);
        var scaledWebSpec = engine.GetRawSpec("ext-web");
        Assert.Equal(4UL, scaledWebSpec["Mode"]!["Replicated"]!["Replicas"]!.GetValue<ulong>());
        var expectedScaled = JsonNode.Parse(originalWebSpec.ToJsonString())!.AsObject();
        expectedScaled["Mode"]!["Replicated"]!["Replicas"] = 4UL;
        Assert.True(JsonNode.DeepEquals(expectedScaled, scaledWebSpec),
            $"Scale modified fields other than Replicas.\nExpected: {expectedScaled}\nActual: {scaledWebSpec}");

        // Rolling restart replicated external service: updates ONLY TaskTemplate.ForceUpdate.
        using (var restart = await RestartAsync(client, "ext-web", "restart-web-1", version: 11))
            Assert.Equal(HttpStatusCode.NoContent, restart.StatusCode);

        Assert.Equal("spec", engine.LastRegistryAuthFrom);
        var restartedWebSpec = engine.GetRawSpec("ext-web");
        Assert.Equal(4UL, restartedWebSpec["TaskTemplate"]!["ForceUpdate"]!.GetValue<ulong>());
        var expectedRestarted = JsonNode.Parse(scaledWebSpec.ToJsonString())!.AsObject();
        expectedRestarted["TaskTemplate"]!["ForceUpdate"] = 4UL;
        Assert.True(JsonNode.DeepEquals(expectedRestarted, restartedWebSpec),
            $"Restart modified fields other than ForceUpdate.\nExpected: {expectedRestarted}\nActual: {restartedWebSpec}");

        // Global external service: scale rejected (409), rolling restart succeeds and updates ONLY ForceUpdate.
        var originalGlobalSpec = engine.GetRawSpec("ext-agent");
        using (var scaleGlobal = await client.PostAsJsonAsync("/api/docker/service/ext-agent/scale" + Scope + "&version=20", new { replicas = 2 }))
            Assert.Equal(HttpStatusCode.Conflict, scaleGlobal.StatusCode);
        using (var restartGlobal = await RestartAsync(client, "ext-agent", "restart-global-1", version: 20))
            Assert.Equal(HttpStatusCode.NoContent, restartGlobal.StatusCode);

        var restartedGlobalSpec = engine.GetRawSpec("ext-agent");
        Assert.Equal(1UL, restartedGlobalSpec["TaskTemplate"]!["ForceUpdate"]!.GetValue<ulong>());
        var expectedGlobal = JsonNode.Parse(originalGlobalSpec.ToJsonString())!.AsObject();
        expectedGlobal["TaskTemplate"]!["ForceUpdate"] = 1UL;
        Assert.True(JsonNode.DeepEquals(expectedGlobal, restartedGlobalSpec));

        // Replicated-job and global-job reject both scale and rolling restart with 409.
        foreach (var jobId in new[] { "ext-job", "ext-global-job" })
        {
            using var jobScale = await client.PostAsJsonAsync($"/api/docker/service/{jobId}/scale{Scope}&version=30", new { replicas = 2 });
            using var jobRestart = await RestartAsync(client, jobId, $"restart-{jobId}", version: 30);
            Assert.Equal(HttpStatusCode.Conflict, jobScale.StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, jobRestart.StatusCode);
        }
    }

    [Fact]
    public async Task ExternalOperations_SurfaceVersionConflictsOutOfSequenceRaces_AndKeepRestartRetriesIdempotent()
    {
        await using var engine = await ExternalSwarmEngine.StartAsync(SwarmId);
        engine.SeedDefaultExternalServices();

        using var factory = new ApiFactory
        {
            DockerSocketPath = engine.SocketPath,
            CaddyAdminSocketPath = engine.CaddySocketPath,
            DeploymentPollIntervalMs = 60_000
        };
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        await DockerApiTests.SignInAsync(client);
        using (var import = await client.PostAsync("/api/docker/import", null))
            Assert.Equal(HttpStatusCode.NoContent, import.StatusCode);

        // External tool updates the service version from 10 -> 11 out-of-band.
        engine.BumpExternalVersion("ext-web");

        // Stale version 10 must return 409 Conflict (even when scaling to the current replica count).
        using (var staleScale = await client.PostAsJsonAsync("/api/docker/service/ext-web/scale" + Scope + "&version=10", new { replicas = 2 }))
            Assert.Equal(HttpStatusCode.Conflict, staleScale.StatusCode);
        using (var staleRestart = await RestartAsync(client, "ext-web", "stale-restart", version: 10))
            Assert.Equal(HttpStatusCode.Conflict, staleRestart.StatusCode);
        Assert.Equal(0, engine.ExternalUpdateCount);

        // Concurrent Docker race returning HTTP 500 "update out of sequence" must be surfaced as 409 Conflict.
        engine.SimulateOutOfSequenceNextUpdate = true;
        using (var raceScale = await client.PostAsJsonAsync("/api/docker/service/ext-web/scale" + Scope + "&version=11", new { replicas = 3 }))
        {
            Assert.Equal(HttpStatusCode.Conflict, raceScale.StatusCode);
            Assert.Contains("concurrently", await raceScale.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        }

        engine.SimulateOutOfSequenceNextUpdate = true;
        using (var raceRestart = await RestartAsync(client, "ext-web", "race-restart", version: 11))
        {
            Assert.Equal(HttpStatusCode.Conflict, raceRestart.StatusCode);
            Assert.Contains("concurrently", await raceRestart.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        }

        // After conflict cleanup, a fresh restart with the current version succeeds (ForceUpdate 3 -> 4, not skipped to 5).
        using (var retryAfterRace = await RestartAsync(client, "ext-web", "fresh-restart", version: 11))
            Assert.Equal(HttpStatusCode.NoContent, retryAfterRace.StatusCode);
        Assert.Equal(4UL, engine.GetRawSpec("ext-web")["TaskTemplate"]!["ForceUpdate"]!.GetValue<ulong>());

        // Idempotent retry with the same key after commit succeeds (204) even though Docker is now at version 12.
        var updatesBeforeReplay = engine.ExternalUpdateCount;
        using (var idempotentReplay = await RestartAsync(client, "ext-web", "fresh-restart", version: 11))
            Assert.Equal(HttpStatusCode.NoContent, idempotentReplay.StatusCode);
        Assert.Equal(updatesBeforeReplay, engine.ExternalUpdateCount);
    }

    [Fact]
    public async Task RemoteSwarm_InspectsScalesAndRestartsExternalServices_WhilePreservingSpecsOnSetup()
    {
        await using var engine = await ExternalSwarmEngine.StartAsync(SwarmId);
        engine.SeedDefaultExternalServices();
        var originalSnapshot = engine.SnapshotExternalServices();

        await using var controlPlane = await RemoteTestControlPlane.StartAsync();
        using var agentDir = new TempDirectory();
        using var docker = new DockerService(engine.SocketPath);
        using var caddy = CaddyService.ConnectToSocket(engine.CaddySocketPath);
        var token = await controlPlane.CreateTokenAsync();

        var runner = new AgentRunner(
            new AgentOptions(
                ControlPlaneUrl: controlPlane.Address,
                DataDirectory: agentDir.Path,
                JoinToken: token.Token,
                CaFingerprintSha256: controlPlane.Ca.CaFingerprintSha256,
                DockerSocketPath: engine.SocketPath,
                CaddyAdminSocketPath: engine.CaddySocketPath,
                AgentVersion: "0.1.0-test",
                CaCertificateBase64: Convert.ToBase64String(controlPlane.Ca.CaCertificate.RawData)),
            new AgentCommandHandler(docker, caddy));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var running = runner.RunAsync(ct: cts.Token);
        try
        {
            while (!controlPlane.Sessions.TryGet(token.ClusterId, out _))
                await Task.Delay(50, cts.Token);

            using var factory = new ApiFactory { DeploymentPollIntervalMs = 60_000 };
            using var api = factory.WithWebHostBuilder(builder =>
                builder.ConfigureServices(services => services.AddSingleton(controlPlane.Sessions)));
            using (var seedScope = api.Services.CreateScope())
            {
                var store = seedScope.ServiceProvider.GetRequiredService<IAgentEnrollmentStore>();
                await store.RecordEnrollmentAsync(token.ClusterId, "remote-ext", "0.1.0-test", "TESTSERIAL2", DateTimeOffset.UtcNow.AddDays(90));
            }

            using var client = api.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
            await DockerApiTests.SignInAsync(client);
            var prefix = $"/api/agents/{token.ClusterId}";

            // Remote ingress setup preserves all pre-existing external services.
            using (var setup = await client.PostAsync(prefix + "/ingress/setup", null))
                Assert.True(setup.IsSuccessStatusCode, await setup.Content.ReadAsStringAsync());
            Assert.Equal(0, engine.ExternalUpdateCount);
            Assert.Equal(originalSnapshot, engine.SnapshotExternalServices());

            // Inspect external service via remote agent.
            var inspected = await client.GetFromJsonAsync<ServiceListItemResponse>(prefix + "/docker/service/ext-web" + Scope, JsonOptions);
            Assert.NotNull(inspected);
            Assert.False(inspected.Managed);
            Assert.Equal("replicated", inspected.ServiceMode);
            Assert.Equal(2, inspected.Tasks?.Length);

            // Scale and restart via remote agent with optimistic version check.
            using (var scale = await client.PostAsJsonAsync(prefix + "/docker/service/ext-web/scale" + Scope + "&version=10", new { replicas = 3 }))
                Assert.Equal(HttpStatusCode.NoContent, scale.StatusCode);
            Assert.Equal(3UL, engine.GetRawSpec("ext-web")["Mode"]!["Replicated"]!["Replicas"]!.GetValue<ulong>());

            using (var stale = await client.PostAsJsonAsync(prefix + "/docker/service/ext-web/scale" + Scope + "&version=10", new { replicas = 5 }))
                Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);

            using var restartReq = new HttpRequestMessage(HttpMethod.Post, prefix + "/docker/service/ext-agent/restart" + Scope + "&version=20");
            restartReq.Headers.Add("Idempotency-Key", "remote-global-restart");
            using (var restart = await client.SendAsync(restartReq))
                Assert.Equal(HttpStatusCode.NoContent, restart.StatusCode);
            Assert.Equal(1UL, engine.GetRawSpec("ext-agent")["TaskTemplate"]!["ForceUpdate"]!.GetValue<ulong>());

            // Remote logs: supported driver streams logs, unsupported driver returns 501.
            using (var remoteLogs = await client.GetAsync(prefix + "/docker/service/ext-web/logs" + Scope + "&tail=10", HttpCompletionOption.ResponseHeadersRead))
            {
                Assert.Equal(HttpStatusCode.OK, remoteLogs.StatusCode);
                using var reader = new StreamReader(await remoteLogs.Content.ReadAsStreamAsync());
                var text = await reader.ReadToEndAsync();
                Assert.Contains("external service ready", text);
            }

            using (var remoteUnsupported = await client.GetAsync(prefix + "/docker/service/ext-agent/logs" + Scope + "&tail=10"))
                Assert.Equal(HttpStatusCode.NotImplemented, remoteUnsupported.StatusCode);
        }
        finally
        {
            cts.Cancel();
            await running;
        }
    }

    private static Task<HttpResponseMessage> RestartAsync(HttpClient client, string id, string key, ulong? version)
    {
        var path = $"/api/docker/service/{id}/restart{Scope}" + (version is { } v ? $"&version={v}" : "");
        var request = new HttpRequestMessage(HttpMethod.Post, path);
        request.Headers.Add("Idempotency-Key", key);
        return client.SendAsync(request);
    }

    private sealed class ExternalSwarmEngine : IAsyncDisposable
    {
        private sealed class StoredService
        {
            public required string Id { get; init; }
            public ulong Version { get; set; }
            public required JsonObject Spec { get; set; }
            public ulong? RunningTasks { get; set; }
            public ulong? DesiredTasks { get; set; }
            public ulong? CompletedTasks { get; set; }
            public ulong? JobIteration { get; set; }
            public bool IsIngress { get; init; }
        }

        private readonly WebApplication _app;
        private readonly ConcurrentDictionary<string, StoredService> _services = new(StringComparer.Ordinal);
        private readonly List<JsonObject> _tasks = [];
        private readonly HashSet<string> _networks = new(StringComparer.Ordinal);
        private readonly HashSet<string> _volumes = new(StringComparer.Ordinal);

        public string SocketPath { get; }
        public string CaddySocketPath => SocketPath;
        public int ExternalUpdateCount { get; private set; }
        public int ExternalRemoveCount { get; private set; }
        public string? LastRegistryAuthFrom { get; private set; }
        public bool SimulateOutOfSequenceNextUpdate { get; set; }

        private ExternalSwarmEngine(WebApplication app, string socketPath)
        {
            _app = app;
            SocketPath = socketPath;
        }

        public void SeedDefaultExternalServices()
        {
            var webSpec = JsonNode.Parse("""
            {
              "Name": "payments_web",
              "Labels": {
                "com.docker.stack.namespace": "payments",
                "custom.owner": "terraform"
              },
              "CustomExtraTopLevel": { "preserved": true, "revision": 7 },
              "Mode": { "Replicated": { "Replicas": 2 } },
              "TaskTemplate": {
                "ForceUpdate": 3,
                "ExtraTaskMetadata": "keep-me",
                "LogDriver": { "Name": "json-file", "Options": { "max-size": "10m" } },
                "ContainerSpec": {
                  "Image": "ghcr.io/example/payments:1.4.2@sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
                  "Env": ["EXTERNAL_DB_PASSWORD=super-secret", "APP_ENV=prod"],
                  "ExtraContainerOption": ["alpha", "beta"]
                },
                "Placement": { "Constraints": ["node.role==worker"] }
              },
              "UpdateConfig": { "Parallelism": 1, "Order": "start-first" },
              "EndpointSpec": { "Ports": [{ "Protocol": "tcp", "TargetPort": 8080, "PublishedPort": 8081 }] }
            }
            """)!.AsObject();
            _services["ext-web"] = new StoredService
            {
                Id = "ext-web",
                Version = 10,
                Spec = webSpec,
                RunningTasks = 2,
                DesiredTasks = 2
            };

            var globalSpec = JsonNode.Parse("""
            {
              "Name": "node_exporter",
              "Labels": { "com.docker.stack.namespace": "monitoring" },
              "Mode": { "Global": {} },
              "TaskTemplate": {
                "LogDriver": { "Name": "none" },
                "ContainerSpec": { "Image": "prom/node-exporter:v1.8.0" },
                "ExtraGlobalFlag": true
              }
            }
            """)!.AsObject();
            _services["ext-agent"] = new StoredService
            {
                Id = "ext-agent",
                Version = 20,
                Spec = globalSpec,
                RunningTasks = 2,
                DesiredTasks = 2
            };

            var repJobSpec = JsonNode.Parse("""
            {
              "Name": "db_migrate",
              "Mode": { "ReplicatedJob": { "MaxConcurrent": 1, "TotalCompletions": 3 } },
              "TaskTemplate": {
                "ContainerSpec": { "Image": "ghcr.io/example/migrate:2.0" }
              }
            }
            """)!.AsObject();
            // SwarmKit counter semantics: for replicated-job, ServiceStatus.DesiredTasks is max concurrency (1),
            // while Spec.Mode.ReplicatedJob.TotalCompletions is 3. Iteration 2 has 1 completed task; iteration 1
            // left 3 historical completed tasks that must NOT make iteration 2 look completed.
            _services["ext-job"] = new StoredService
            {
                Id = "ext-job",
                Version = 30,
                Spec = repJobSpec,
                RunningTasks = 0,
                DesiredTasks = 1,
                CompletedTasks = 1,
                JobIteration = 2
            };

            var globalJobSpec = JsonNode.Parse("""
            {
              "Name": "cache_warmup",
              "Mode": { "GlobalJob": {} },
              "TaskTemplate": {
                "ContainerSpec": { "Image": "ghcr.io/example/warmup:1.0" }
              }
            }
            """)!.AsObject();
            // SwarmKit counter semantics: for a completed global-job across 2 nodes,
            // DesiredTasks (outstanding) = 0, RunningTasks = 0, CompletedTasks = 2.
            _services["ext-global-job"] = new StoredService
            {
                Id = "ext-global-job",
                Version = 30,
                Spec = globalJobSpec,
                RunningTasks = 0,
                DesiredTasks = 0,
                CompletedTasks = 2,
                JobIteration = 1
            };

            // Historical iteration 1 completed tasks for ext-job (must be ignored by iteration 2 status).
            for (var i = 1; i <= 3; i++)
            {
                _tasks.Add(JsonNode.Parse($$"""
                {
                  "ID": "task-job-iter1-{{i}}",
                  "ServiceID": "ext-job",
                  "NodeID": "node-1",
                  "Slot": {{i}},
                  "DesiredState": "complete",
                  "JobIteration": { "Index": 1 },
                  "CreatedAt": "2026-12-26T01:00:0{{i}}Z",
                  "UpdatedAt": "2026-12-26T01:01:0{{i}}Z",
                  "Status": { "State": "complete", "Message": "finished" },
                  "Spec": { "ContainerSpec": { "Image": "ghcr.io/example/migrate:2.0" } }
                }
                """)!.AsObject());
            }
            // Current iteration 2: only 1 of 3 tasks completed so far.
            _tasks.Add(JsonNode.Parse("""
            {
              "ID": "task-job-iter2-1",
              "ServiceID": "ext-job",
              "NodeID": "node-1",
              "Slot": 1,
              "DesiredState": "complete",
              "JobIteration": { "Index": 2 },
              "CreatedAt": "2026-12-27T01:00:00Z",
              "UpdatedAt": "2026-12-27T01:01:00Z",
              "Status": { "State": "complete", "Message": "finished" },
              "Spec": { "ContainerSpec": { "Image": "ghcr.io/example/migrate:2.0" } }
            }
            """)!.AsObject());
            // Completed global-job tasks on both nodes for iteration 1.
            _tasks.Add(JsonNode.Parse("""
            {
              "ID": "task-gjob-1",
              "ServiceID": "ext-global-job",
              "NodeID": "node-1",
              "Slot": 0,
              "DesiredState": "complete",
              "JobIteration": { "Index": 1 },
              "Status": { "State": "complete", "Message": "done" },
              "Spec": { "ContainerSpec": { "Image": "ghcr.io/example/warmup:1.0" } }
            }
            """)!.AsObject());
            _tasks.Add(JsonNode.Parse("""
            {
              "ID": "task-gjob-2",
              "ServiceID": "ext-global-job",
              "NodeID": "node-2",
              "Slot": 0,
              "DesiredState": "complete",
              "JobIteration": { "Index": 1 },
              "Status": { "State": "complete", "Message": "done" },
              "Spec": { "ContainerSpec": { "Image": "ghcr.io/example/warmup:1.0" } }
            }
            """)!.AsObject());

            _tasks.Add(JsonNode.Parse("""
            {
              "ID": "task-web-1",
              "ServiceID": "ext-web",
              "NodeID": "node-1",
              "Slot": 1,
              "DesiredState": "running",
              "CreatedAt": "2026-12-27T01:00:00Z",
              "UpdatedAt": "2026-12-27T01:01:00Z",
              "Status": { "State": "running", "Message": "started" },
              "Spec": { "ForceUpdate": 3, "ContainerSpec": { "Image": "ghcr.io/example/payments:1.4.2@sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef" } }
            }
            """)!.AsObject());
            _tasks.Add(JsonNode.Parse("""
            {
              "ID": "task-web-2",
              "ServiceID": "ext-web",
              "NodeID": "node-2",
              "Slot": 2,
              "DesiredState": "running",
              "CreatedAt": "2026-12-27T01:00:05Z",
              "UpdatedAt": "2026-12-27T01:01:05Z",
              "Status": { "State": "running", "Message": "started" },
              "Spec": { "ForceUpdate": 3, "ContainerSpec": { "Image": "ghcr.io/example/payments:1.4.2@sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef" } }
            }
            """)!.AsObject());
        }

        public Dictionary<string, (ulong Version, string SpecJson)> SnapshotExternalServices() =>
            _services.Values
                .Where(s => !s.IsIngress)
                .ToDictionary(s => s.Id, s => (s.Version, s.Spec.ToJsonString()), StringComparer.Ordinal);

        public JsonObject GetRawSpec(string id) =>
            JsonNode.Parse(_services[id].Spec.ToJsonString())!.AsObject();

        public void BumpExternalVersion(string id) => _services[id].Version++;

        public void SetPendingGlobalJobIteration(string id, ulong iteration)
        {
            var svc = _services[id];
            svc.JobIteration = iteration;
            svc.RunningTasks = 0;
            svc.DesiredTasks = 1;
            svc.CompletedTasks = 1;
            _tasks.Add(JsonNode.Parse($$"""
            {
              "ID": "task-gjob-iter{{iteration}}-1",
              "ServiceID": "{{id}}",
              "NodeID": "node-1",
              "Slot": 0,
              "DesiredState": "complete",
              "JobIteration": { "Index": {{iteration}} },
              "Status": { "State": "complete", "Message": "done" },
              "Spec": { "ContainerSpec": { "Image": "ghcr.io/example/warmup:1.0" } }
            }
            """)!.AsObject());
            _tasks.Add(JsonNode.Parse($$"""
            {
              "ID": "task-gjob-iter{{iteration}}-2",
              "ServiceID": "{{id}}",
              "NodeID": "node-2",
              "Slot": 0,
              "DesiredState": "complete",
              "JobIteration": { "Index": {{iteration}} },
              "Status": { "State": "preparing", "Message": "preparing" },
              "Spec": { "ContainerSpec": { "Image": "ghcr.io/example/warmup:1.0" } }
            }
            """)!.AsObject());
        }

        public static async Task<ExternalSwarmEngine> StartAsync(string swarmId)
        {
            var socketPath = Path.Combine(Path.GetTempPath(), $"unhost-ext-{Guid.NewGuid():N}.sock");
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.ConfigureKestrel(options => options.ListenUnixSocket(socketPath));
            builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.PropertyNamingPolicy = null);
            var app = builder.Build();
            var engine = new ExternalSwarmEngine(app, socketPath);
            var api = app.MapGroup("/v1.57");

            app.MapGet("/config", (HttpResponse response) =>
            {
                response.Headers.ETag = "\"/config/ ext\"";
                return Results.Json(new { apps = new { http = new { servers = new { unhost = new { listen = new[] { ":443" }, routes = Array.Empty<object>() } } } } });
            });

            app.MapGet("/version", () => new { Version = "29.10.0", ApiVersion = "1.57", MinAPIVersion = "1.40" });
            api.MapGet("/info", () => new
            {
                ServerVersion = "29.10.0",
                Swarm = new { LocalNodeState = "active", ControlAvailable = true, NodeID = "node-1" }
            });
            api.MapGet("/swarm", () => new
            {
                ID = swarmId,
                JoinTokens = new { Worker = "SWMTKN-1-worker-test", Manager = "SWMTKN-1-manager-test" }
            });
            api.MapGet("/nodes", () => new object[]
            {
                new { ID = "node-1", Description = new { Hostname = "manager-1" }, Spec = new { Role = "manager", Availability = "active" }, Status = new { State = "ready" }, ManagerStatus = new { Addr = "10.0.0.1:2377" } },
                new { ID = "node-2", Description = new { Hostname = "worker-1" }, Spec = new { Role = "worker", Availability = "active" }, Status = new { State = "ready" } }
            });

            api.MapGet("/networks/{name}", (string name) =>
                engine._networks.Contains(name)
                    ? Results.Json(new { Id = "net-ingress", Name = name, Driver = "overlay", Scope = "swarm", Labels = new Dictionary<string, string> { ["unhost.ingress.swarm"] = swarmId } })
                    : Results.NotFound());
            api.MapPost("/networks/create", async (HttpRequest request) =>
            {
                var body = await JsonNode.ParseAsync(request.Body);
                var name = body?["Name"]?.GetValue<string>() ?? "unhost-ingress";
                engine._networks.Add(name);
                return Results.Json(new { Id = "net-ingress" });
            });

            api.MapGet("/volumes/{name}", (string name) =>
            {
                if (!engine._volumes.Contains(name)) return Results.NotFound();
                var labels = name == "unhost-caddy-admin"
                    ? new Dictionary<string, string> { ["unhost.ingress.admin"] = "true" }
                    : new Dictionary<string, string> { ["unhost.ingress.swarm"] = swarmId };
                return Results.Json(new { Name = name, Driver = "local", Labels = labels });
            });
            api.MapPost("/volumes/create", async (HttpRequest request) =>
            {
                var body = await JsonNode.ParseAsync(request.Body);
                var name = body?["Name"]?.GetValue<string>()!;
                engine._volumes.Add(name);
                var labels = name == "unhost-caddy-admin"
                    ? new Dictionary<string, string> { ["unhost.ingress.admin"] = "true" }
                    : new Dictionary<string, string> { ["unhost.ingress.swarm"] = swarmId };
                return Results.Json(new { Name = name, Driver = "local", Labels = labels });
            });

            api.MapGet("/services", (bool? status) =>
            {
                var array = new JsonArray();
                foreach (var svc in engine._services.Values)
                    array.Add(BuildServiceJson(svc, status == true));
                return Results.Text(array.ToJsonString(), "application/json");
            });

            api.MapGet("/services/{id}", (string id) =>
            {
                var svc = engine.FindService(id);
                return svc is null
                    ? Results.NotFound(new { message = $"service {id} not found" })
                    : Results.Text(BuildServiceJson(svc, includeStatus: false).ToJsonString(), "application/json");
            });

            api.MapPost("/services/create", async (HttpRequest request) =>
            {
                var spec = (await JsonNode.ParseAsync(request.Body))!.AsObject();
                var name = spec["Name"]!.GetValue<string>();
                var isIngress = name == SwarmIngress.IngressName;
                var id = isIngress ? "ingress-caddy" : $"svc-{Guid.NewGuid():N}";
                engine._services[id] = new StoredService
                {
                    Id = id,
                    Version = 1,
                    Spec = spec,
                    RunningTasks = 1,
                    DesiredTasks = 1,
                    IsIngress = isIngress
                };
                if (isIngress)
                {
                    engine._tasks.Add(JsonNode.Parse("""
                    {
                      "ID": "task-caddy-1",
                      "ServiceID": "ingress-caddy",
                      "NodeID": "node-1",
                      "Slot": 1,
                      "DesiredState": "running",
                      "Status": { "State": "running", "Message": "started" }
                    }
                    """)!.AsObject());
                }
                return Results.Json(new { ID = id, Warnings = (string[]?)null });
            });

            api.MapPost("/services/{id}/update", async (string id, ulong version, string? registryAuthFrom, HttpRequest request) =>
            {
                var svc = engine.FindService(id);
                if (svc is null) return Results.NotFound(new { message = "not found" });
                if (engine.SimulateOutOfSequenceNextUpdate)
                {
                    engine.SimulateOutOfSequenceNextUpdate = false;
                    return Results.Json(new { message = "rpc error: code = Unknown desc = update out of sequence" }, statusCode: 500);
                }
                if (svc.Version != version)
                    return Results.Json(new { message = "rpc error: code = Unknown desc = update out of sequence" }, statusCode: 500);

                var updatedSpec = (await JsonNode.ParseAsync(request.Body))!.AsObject();
                engine.LastRegistryAuthFrom = registryAuthFrom;
                svc.Spec = updatedSpec;
                svc.Version++;
                if (!svc.IsIngress)
                    engine.ExternalUpdateCount++;
                return Results.Json(new { Warnings = (string[]?)null });
            });

            api.MapDelete("/services/{id}", (string id) =>
            {
                var svc = engine.FindService(id);
                if (svc is null) return Results.NotFound();
                if (!svc.IsIngress) engine.ExternalRemoveCount++;
                engine._services.TryRemove(svc.Id, out _);
                return Results.Ok();
            });

            api.MapGet("/tasks", (string? filters) =>
            {
                string? serviceFilter = null;
                if (!string.IsNullOrWhiteSpace(filters))
                {
                    var parsed = JsonNode.Parse(filters)?.AsObject();
                    serviceFilter = parsed?["service"]?.AsArray().FirstOrDefault()?.GetValue<string>();
                }

                var result = new JsonArray();
                foreach (var task in engine._tasks)
                {
                    if (serviceFilter is null || task["ServiceID"]?.GetValue<string>() == serviceFilter)
                        result.Add(JsonNode.Parse(task.ToJsonString()));
                }
                return Results.Text(result.ToJsonString(), "application/json");
            });

            api.MapGet("/services/{id}/logs", async (string id, HttpContext context) =>
            {
                var svc = engine.FindService(id);
                if (svc is null)
                {
                    context.Response.StatusCode = 404;
                    return;
                }

                var driver = svc.Spec["TaskTemplate"]?["LogDriver"]?["Name"]?.GetValue<string>();
                if (driver == "none")
                {
                    context.Response.StatusCode = 500;
                    context.Response.ContentType = "application/json";
                    await context.Response.WriteAsync("""{"message":"configured logging driver does not support reading"}""");
                    return;
                }

                context.Response.ContentType = "application/vnd.docker.raw-stream";
                await context.Response.WriteAsync("external service ready\n");
            });

            await app.StartAsync();
            return engine;
        }

        private StoredService? FindService(string idOrName) =>
            _services.TryGetValue(idOrName, out var byId)
                ? byId
                : _services.Values.FirstOrDefault(s => s.Spec["Name"]?.GetValue<string>() == idOrName);

        private static JsonObject BuildServiceJson(StoredService svc, bool includeStatus)
        {
            var obj = new JsonObject
            {
                ["ID"] = svc.Id,
                ["Version"] = new JsonObject { ["Index"] = svc.Version },
                ["Spec"] = JsonNode.Parse(svc.Spec.ToJsonString())
            };
            if (svc.JobIteration is { } iteration)
            {
                obj["JobStatus"] = new JsonObject
                {
                    ["JobIteration"] = new JsonObject { ["Index"] = iteration }
                };
            }
            if (includeStatus && svc.DesiredTasks is { } desired)
            {
                var status = new JsonObject
                {
                    ["RunningTasks"] = svc.RunningTasks ?? 0UL,
                    ["DesiredTasks"] = desired
                };
                if (svc.CompletedTasks is { } completed)
                    status["CompletedTasks"] = completed;
                obj["ServiceStatus"] = status;
            }
            return obj;
        }

        public async ValueTask DisposeAsync()
        {
            await _app.DisposeAsync();
            try { File.Delete(SocketPath); } catch { }
        }
    }

    private sealed class RemoteTestControlPlane : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly TempDirectory _dir;
        private readonly AgentCertificateAuthority _ca;

        public string Address { get; }
        public AgentCertificateAuthority Ca => _ca;
        public AgentSessionRegistry Sessions { get; }

        private RemoteTestControlPlane(WebApplication app, TempDirectory dir, AgentCertificateAuthority ca,
            AgentSessionRegistry sessions, string address)
        {
            _app = app;
            _dir = dir;
            _ca = ca;
            Sessions = sessions;
            Address = address;
        }

        public async Task<IssuedJoinToken> CreateTokenAsync()
        {
            using var scope = _app.Services.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<IAgentEnrollmentStore>();
            return await store.CreateTokenAsync("remote-ext-test", cancellationToken: CancellationToken.None);
        }

        public static async Task<RemoteTestControlPlane> StartAsync()
        {
            var dir = new TempDirectory();
            var ca = new AgentCertificateAuthority(dir.Path);
            var sessions = new AgentSessionRegistry();

            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            var connectionString = builder.Services.AddUnhostDatabase(dir.Path);
            builder.Services.AddGrpc();
            builder.Services.AddSingleton(ca);
            builder.Services.AddSingleton(sessions);
            builder.WebHost.ConfigureKestrel(kestrel =>
            {
                kestrel.Listen(IPAddress.Loopback, 0, listen =>
                {
                    listen.Protocols = HttpProtocols.Http2;
                    listen.UseHttps(https =>
                    {
                        https.ServerCertificate = ca.ServerCertificate;
                        https.ClientCertificateMode = ClientCertificateMode.AllowCertificate;
                        https.ClientCertificateValidation = (_, _, _) => true;
                    });
                });
            });

            var app = builder.Build();
            SqliteMigrations.Apply(connectionString);
            app.MapGrpcService<AgentControlGrpcService>();
            await app.StartAsync();
            var address = app.Urls.First();
            return new RemoteTestControlPlane(app, dir, ca, sessions, address);
        }

        public async ValueTask DisposeAsync()
        {
            await _app.DisposeAsync();
            _ca.Dispose();
            _dir.Dispose();
        }
    }

    private sealed class TempDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"unhost-ext-dir-{Guid.NewGuid():N}");
        public TempDirectory() => Directory.CreateDirectory(Path);
        public void Dispose() { try { Directory.Delete(Path, recursive: true); } catch { } }
    }
}
