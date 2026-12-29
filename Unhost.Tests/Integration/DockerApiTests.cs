using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Unhost.Docker.Models;
using Unhost.Application.Models.DTO.Response;
using Unhost.Docker;
using Microsoft.Data.Sqlite;

namespace Unhost.Tests.Integration;

[Trait("Category", "Integration")]
public sealed class DockerApiTests
{
    private const string ClusterUrl = "/api/docker/cluster";
    private const string InitUrl = "/api/docker/init";
    private const string ImportUrl = "/api/docker/import";
    private const string JoinUrl = "/api/docker/join-commands";
    private const string Scope = "?swarmId=swarm-test";
    private const string ServicesUrl = "/api/docker/services" + Scope;
    private const string CreateUrl = "/api/docker/service" + Scope;
    private const string ServiceUrl = "/api/docker/service/service-test";
    private const string ImageRepository = "registry.example.com:5000/team/web";
    internal const string ImageDigest = "sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    [Fact]
    public async Task Ingress_PublishesOwnedWebServiceAndRemovesItsRouteWithTheService()
    {
        await using var engine = await Engine.StartAsync("active", manager: true);
        using var factory = new ApiFactory { DockerSocketPath = engine.SocketPath, CaddyAdminSocketPath = engine.SocketPath };
        using var client = factory.NewClient();
        await SignInAsync(client);
        await ImportAsync(client);

        const string routeUrl = "/api/caddy" + Scope;
        using var external = await client.PostAsJsonAsync(routeUrl, new { name = "external", port = 8080, hostname = "app.example.com" });
        Assert.Equal(HttpStatusCode.Forbidden, external.StatusCode);
        using var create = await client.PostAsJsonAsync(CreateUrl, new { name = "web", image = $"{ImageRepository}@{ImageDigest}" });
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        using var publish = await client.PostAsJsonAsync(routeUrl, new { name = "web", port = 8080, hostname = "APP.example.com." });
        Assert.Equal(HttpStatusCode.NoContent, publish.StatusCode);

        var route = engine.IngressRoute!.Value;
        var id = route.GetProperty("@id").GetString();
        Assert.Equal("app.example.com", route.GetProperty("match")[0].GetProperty("host")[0].GetString());
        Assert.Equal($"{id}:8080", route.GetProperty("handle")[0].GetProperty("upstreams")[0].GetProperty("dial").GetString());
        var attachment = engine.UpdatedSpec.GetProperty("TaskTemplate").GetProperty("Networks")[0];
        Assert.Equal("ingress-network", attachment.GetProperty("Target").GetString());
        Assert.Equal(id, attachment.GetProperty("Aliases")[0].GetString());

        // Rollback restoring pre-publication spec must re-attach ingress automatically,
        // even when SwarmKit transiently returns "update out of sequence" on the first post-rollback update.
        engine.OutOfSequenceCount = 1;
        using var rolledBack = await client.PostAsJsonAsync(ServiceUrl + "/update" + Scope + "&version=43&rollback=previous", new { });
        Assert.Equal(HttpStatusCode.OK, rolledBack.StatusCode);
        Assert.Equal(0, engine.OutOfSequenceCount);
        var restoredAttachment = engine.UpdatedSpec.GetProperty("TaskTemplate").GetProperty("Networks")[0];
        Assert.Equal("ingress-network", restoredAttachment.GetProperty("Target").GetString());
        Assert.Equal(id, restoredAttachment.GetProperty("Aliases")[0].GetString());

        // Explicit route removal deletes the route and detaches the ingress alias.
        using var unpublish = await client.DeleteAsync(routeUrl.Replace("?", "/web?"));
        Assert.Equal(HttpStatusCode.NoContent, unpublish.StatusCode);
        Assert.Null(engine.IngressRoute);
        Assert.False(engine.UpdatedSpec.GetProperty("TaskTemplate").TryGetProperty("Networks", out _));

        using var removed = await client.DeleteAsync(ServiceUrl + Scope);
        Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        Assert.Null(engine.IngressRoute);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ingress_DoesNotRepairOrDetachAfterOwnershipChanges(bool rollback)
    {
        await using var engine = await Engine.StartAsync("active", manager: true);
        using var factory = new ApiFactory { DockerSocketPath = engine.SocketPath, CaddyAdminSocketPath = engine.SocketPath };
        using var client = factory.NewClient();
        await SignInAsync(client);
        await ImportAsync(client);
        using var create = await client.PostAsJsonAsync(CreateUrl, new { name = "web", image = $"{ImageRepository}@{ImageDigest}" });
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        using var publish = await client.PostAsJsonAsync("/api/caddy" + Scope, new { name = "web", port = 8080, hostname = "app.example.com" });
        Assert.Equal(HttpStatusCode.NoContent, publish.StatusCode);
        var before = engine.UpdateCount;

        // Another tool takes ownership after the initial check but before network cleanup.
        if (rollback)
            engine.AfterRollback = engine.ChangeOwnershipOutOfBand;
        else
            engine.AfterRouteDelete = engine.ChangeOwnershipOutOfBand;
        using var result = rollback
            ? await client.PostAsJsonAsync(ServiceUrl + "/update" + Scope + "&version=43&rollback=previous", new { })
            : await client.DeleteAsync("/api/caddy/web" + Scope);
        Assert.Equal(HttpStatusCode.Conflict, result.StatusCode);
        Assert.Equal(before + (rollback ? 1 : 0), engine.UpdateCount);
    }

    [Fact]
    public async Task Ingress_RejectsConflictingHostnameWithoutMutatingServiceAndCleansUpMissingServiceRoute()
    {
        await using var engine = await Engine.StartAsync("active", manager: true);
        using var factory = new ApiFactory { DockerSocketPath = engine.SocketPath, CaddyAdminSocketPath = engine.SocketPath };
        using var client = factory.NewClient();
        await SignInAsync(client);
        await ImportAsync(client);

        using var create = await client.PostAsJsonAsync(CreateUrl, new { name = "web", image = $"{ImageRepository}@{ImageDigest}" });
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);

        // Pre-occupy the hostname with another Caddy route.
        engine.ExtraRoutes.Add(JsonDocument.Parse(
            """{"@id":"other-route","match":[{"host":["taken.example.com"]}],"handle":[{"handler":"static_response"}]}""").RootElement.Clone());
        const string routeUrl = "/api/caddy" + Scope;
        using var conflict = await client.PostAsJsonAsync(routeUrl, new { name = "web", port = 8080, hostname = "taken.example.com" });
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal(0, engine.UpdateCount);

        // Stale serviceId must be rejected with 409.
        using var stalePublish = await client.PostAsJsonAsync(routeUrl,
            new { name = "web", port = 8080, hostname = "free.example.com", serviceId = "old-service-id" });
        Assert.Equal(HttpStatusCode.Conflict, stalePublish.StatusCode);

        // Pre-occupy with a catch-all route and confirm conflict without mutating Docker.
        engine.ExtraRoutes.Add(JsonDocument.Parse(
            """{"@id":"catch-all","handle":[{"handler":"static_response"}]}""").RootElement.Clone());
        using var catchAllConflict = await client.PostAsJsonAsync(routeUrl, new { name = "web", port = 8080, hostname = "free.example.com" });
        Assert.Equal(HttpStatusCode.Conflict, catchAllConflict.StatusCode);
        Assert.Equal(0, engine.UpdateCount);
        engine.ExtraRoutes.Clear();

        // Publish a valid route, then remove the Docker service directly (out-of-band).
        using var publish = await client.PostAsJsonAsync(routeUrl, new { name = "web", port = 8080, hostname = "free.example.com" });
        Assert.Equal(HttpStatusCode.NoContent, publish.StatusCode);
        Assert.True(engine.IngressRoute.HasValue);

        engine.DropServiceOutOfBand();
        using var removeMissing = await client.DeleteAsync(ServiceUrl + Scope);
        Assert.Equal(HttpStatusCode.NoContent, removeMissing.StatusCode);
        Assert.Null(engine.IngressRoute);
    }

    [Fact]
    public async Task Import_RejectsDrainedManagerConflictingVolumeAndFailedIngressTask()
    {
        await using var engine = await Engine.StartAsync("active", manager: true);
        using var factory = new ApiFactory { DockerSocketPath = engine.SocketPath, CaddyAdminSocketPath = engine.SocketPath };
        using var client = factory.NewClient();
        await SignInAsync(client);

        engine.ManagerAvailability = "drain";
        using var drained = await client.PostAsync("/api/docker/import", null);
        Assert.Equal(HttpStatusCode.Conflict, drained.StatusCode);
        Assert.Equal(0, engine.CaddyCreateCount);

        engine.ManagerAvailability = "active";
        engine.Volumes["unhost-caddy-data-swarm-test"] = new() { ["unhost.ingress.swarm"] = "other-swarm" };
        using var badVolume = await client.PostAsync("/api/docker/import", null);
        Assert.Equal(HttpStatusCode.Conflict, badVolume.StatusCode);
        Assert.Equal(0, engine.CaddyCreateCount);

        engine.Volumes.Remove("unhost-caddy-data-swarm-test");
        engine.Volumes["unhost-caddy-admin"] = new() { ["com.docker.compose.volume"] = "unhost-caddy-admin" };
        using var badAdminVolume = await client.PostAsync("/api/docker/import", null);
        Assert.Equal(HttpStatusCode.Conflict, badAdminVolume.StatusCode);
        Assert.Equal(0, engine.CaddyCreateCount);
        engine.Volumes.Remove("unhost-caddy-admin");

        engine.IngressTaskState = "rejected";
        engine.IngressTaskErr = "port '443' is already in use";
        using var rejected = await client.PostAsync("/api/docker/import", null);
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        Assert.Contains("port '443' is already in use", await rejected.Content.ReadAsStringAsync());

        // Once healthy, re-importing succeeds and reconciles the existing service.
        engine.IngressTaskState = "running";
        engine.IngressTaskErr = null;
        using var ok = await client.PostAsync("/api/docker/import", null);
        Assert.Equal(HttpStatusCode.NoContent, ok.StatusCode);

        // Route lookup by service ID prefix must not match the application.
        using var prefixLookup = await client.PostAsJsonAsync("/api/caddy" + Scope,
            new { name = "service-t", port = 8080, hostname = "prefix.example.com" });
        Assert.Equal(HttpStatusCode.NotFound, prefixLookup.StatusCode);

        // Re-importing from a different manager rejects moving pinned ingress state.
        engine.ConnectedNodeId = "other-manager";
        using var wrongManager = await client.PostAsync("/api/docker/import", null);
        Assert.Equal(HttpStatusCode.Conflict, wrongManager.StatusCode);
        Assert.Contains("manager-node", await wrongManager.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Import_RepairPreservesUnrelatedPortsAndWorkerRemovalIgnoresCaddyOutage()
    {
        await using var engine = await Engine.StartAsync("active", manager: true);
        using var factory = new ApiFactory { DockerSocketPath = engine.SocketPath, CaddyAdminSocketPath = engine.SocketPath };
        using var client = factory.NewClient();
        await SignInAsync(client);
        await ImportAsync(client);

        // Simulate missing port 443 and an extra operator-configured port 8443 on unhost-caddy.
        engine.CaddySpec = JsonDocument.Parse("""
            {
              "Name": "unhost-caddy",
              "Labels": { "unhost.ingress.swarm": "swarm-test" },
              "Mode": { "Replicated": { "Replicas": 1 } },
              "UpdateConfig": { "Order": "stop-first" },
              "TaskTemplate": {
                "Placement": { "Constraints": ["node.id==manager-node"] },
                "Networks": [{ "Target": "ingress-network" }],
                "ContainerSpec": {
                  "Image": "caddy:2-alpine",
                  "Args": ["caddy", "run", "--resume"],
                  "Env": ["CADDY_ADMIN=unix//run/unhost-caddy/admin.sock|0666"],
                  "Mounts": [
                    { "Type": "volume", "Source": "unhost-caddy-data-swarm-test", "Target": "/data" },
                    { "Type": "volume", "Source": "unhost-caddy-config-swarm-test", "Target": "/config" },
                    { "Type": "volume", "Source": "unhost-caddy-admin", "Target": "/run/unhost-caddy" }
                  ]
                }
              },
              "EndpointSpec": {
                "Ports": [
                  { "Protocol": "tcp", "PublishedPort": 80, "TargetPort": 80 },
                  { "Protocol": "tcp", "PublishedPort": 8443, "TargetPort": 8443 }
                ]
              }
            }
            """).RootElement.Clone();

        var beforeRepair = await client.GetFromJsonAsync<LocalClusterResponse>("/api/docker/cluster");
        Assert.False(beforeRepair!.IngressReady);
        Assert.Contains("ports", beforeRepair.IngressError!, StringComparison.OrdinalIgnoreCase);

        using var repaired = await client.PostAsync("/api/docker/import", null);
        Assert.Equal(HttpStatusCode.NoContent, repaired.StatusCode);
        var ports = engine.CaddySpec!.Value.GetProperty("EndpointSpec").GetProperty("Ports").EnumerateArray()
            .Select(p => (p.GetProperty("Protocol").GetString(), p.GetProperty("PublishedPort").GetInt32(), p.GetProperty("TargetPort").GetInt32()))
            .ToArray();
        Assert.Contains(("tcp", 8443, 8443), ports);
        Assert.Contains(("tcp", 443, 443), ports);
        Assert.Contains(("udp", 443, 443), ports);

        // Worker removal must succeed even when Caddy is unreachable.
        using var createWorker = await client.PostAsJsonAsync(CreateUrl,
            new { name = "web", kind = "worker", image = $"{ImageRepository}@{ImageDigest}" });
        Assert.Equal(HttpStatusCode.OK, createWorker.StatusCode);
        engine.FailCaddy = true;
        using var removeWorker = await client.DeleteAsync(ServiceUrl + Scope);
        Assert.Equal(HttpStatusCode.NoContent, removeWorker.StatusCode);

        // Unpublished web application removal must also succeed when Caddy is unreachable.
        using var createWeb = await client.PostAsJsonAsync(CreateUrl,
            new { name = "web", kind = "web", image = $"{ImageRepository}@{ImageDigest}" });
        Assert.Equal(HttpStatusCode.OK, createWeb.StatusCode);
        using var removeWeb = await client.DeleteAsync(ServiceUrl + Scope);
        Assert.Equal(HttpStatusCode.NoContent, removeWeb.StatusCode);
    }

    [Fact]
    public async Task RouteStatus_ReportsCaddyIssuanceErrorAndIgnoresSupersededErrors()
    {
        await using var engine = await Engine.StartAsync("active", manager: true);
        using var factory = new ApiFactory { DockerSocketPath = engine.SocketPath, CaddyAdminSocketPath = engine.SocketPath };
        using var client = factory.NewClient();
        await SignInAsync(client);
        await ImportAsync(client);

        using var create = await client.PostAsJsonAsync(CreateUrl, new { name = "web", image = $"{ImageRepository}@{ImageDigest}" });
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        using var publish = await client.PostAsJsonAsync("/api/caddy" + Scope,
            new { name = "web", port = 8080, hostname = "fail.example.invalid" });
        Assert.Equal(HttpStatusCode.NoContent, publish.StatusCode);

        engine.CaddyLogs =
            """{"level":"error","logger":"tls.obtain","identifier":"fail.example.invalid","error":"acme: NXDOMAIN looking up A"}""" + "\n";
        using var failedStatus = await client.GetAsync("/api/caddy/web" + Scope);
        Assert.Equal(HttpStatusCode.OK, failedStatus.StatusCode);
        using var failedDoc = await JsonDocument.ParseAsync(await failedStatus.Content.ReadAsStreamAsync());
        Assert.True(failedDoc.RootElement.GetProperty("configured").GetBoolean());
        Assert.Equal("fail.example.invalid", failedDoc.RootElement.GetProperty("hostname").GetString());
        Assert.Equal(8080, failedDoc.RootElement.GetProperty("port").GetInt32());
        Assert.Equal("acme: NXDOMAIN looking up A", failedDoc.RootElement.GetProperty("certificateError").GetString());

        // A newer successful obtain log supersedes the older issuance error.
        engine.CaddyLogs +=
            """{"level":"info","logger":"tls.obtain","identifier":"fail.example.invalid","msg":"certificate obtained successfully"}""" + "\n";
        using var clearedStatus = await client.GetAsync("/api/caddy/web" + Scope);
        Assert.Equal(HttpStatusCode.OK, clearedStatus.StatusCode);
        using var clearedDoc = await JsonDocument.ParseAsync(await clearedStatus.Content.ReadAsStreamAsync());
        Assert.NotEqual("acme: NXDOMAIN looking up A", clearedDoc.RootElement.GetProperty("certificateError").GetString());
    }

    [Fact]
    public async Task Import_RejectsDockerSocketMountOnExistingIngressAndRecoversPausedUpdatePreservingConstraints()
    {
        await using var engine = await Engine.StartAsync("active", manager: true);
        using var factory = new ApiFactory { DockerSocketPath = engine.SocketPath, CaddyAdminSocketPath = engine.SocketPath };
        using var client = factory.NewClient();
        await SignInAsync(client);
        await ImportAsync(client);

        // Existing unhost-caddy with a Docker socket mount must be rejected by both cluster status and import.
        engine.CaddySpec = JsonDocument.Parse("""
            {
              "Name": "unhost-caddy",
              "Labels": { "unhost.ingress.swarm": "swarm-test" },
              "Mode": { "Replicated": { "Replicas": 1 } },
              "UpdateConfig": { "Order": "stop-first", "FailureAction": "pause" },
              "TaskTemplate": {
                "Placement": { "Constraints": ["node.role==manager", "node.id==manager-node"] },
                "Networks": [{ "Target": "ingress-network" }],
                "ContainerSpec": {
                  "Image": "caddy:2-alpine",
                  "Args": ["caddy", "run", "--resume"],
                  "Env": ["CADDY_ADMIN=unix//run/unhost-caddy/admin.sock|0666"],
                  "Mounts": [
                    { "Type": "volume", "Source": "unhost-caddy-data-swarm-test", "Target": "/data" },
                    { "Type": "volume", "Source": "unhost-caddy-config-swarm-test", "Target": "/config" },
                    { "Type": "volume", "Source": "unhost-caddy-admin", "Target": "/run/unhost-caddy" },
                    { "Type": "bind", "Source": "/var/run/docker.sock", "Target": "/var/run/docker.sock" }
                  ]
                }
              },
              "EndpointSpec": {
                "Ports": [
                  { "Protocol": "tcp", "PublishedPort": 80, "TargetPort": 80, "PublishMode": "host" },
                  { "Protocol": "tcp", "PublishedPort": 443, "TargetPort": 443, "PublishMode": "host" },
                  { "Protocol": "udp", "PublishedPort": 443, "TargetPort": 443, "PublishMode": "host" }
                ]
              }
            }
            """).RootElement.Clone();
        var withSocket = await client.GetFromJsonAsync<LocalClusterResponse>("/api/docker/cluster");
        Assert.False(withSocket!.IngressReady);
        Assert.Contains("Docker socket", withSocket.IngressError!, StringComparison.OrdinalIgnoreCase);
        using var socketImport = await client.PostAsync("/api/docker/import", null);
        Assert.Equal(HttpStatusCode.Conflict, socketImport.StatusCode);

        // Paused update on valid spec must trigger ForceUpdate recovery while preserving extra constraints and UpdateConfig.
        engine.CaddySpec = JsonDocument.Parse("""
            {
              "Name": "unhost-caddy",
              "Labels": { "unhost.ingress.swarm": "swarm-test" },
              "Mode": { "Replicated": { "Replicas": 1 } },
              "UpdateConfig": { "Order": "stop-first", "FailureAction": "pause" },
              "TaskTemplate": {
                "ForceUpdate": 2,
                "Placement": { "Constraints": ["node.role==manager", "node.id==manager-node"] },
                "Networks": [{ "Target": "ingress-network" }],
                "ContainerSpec": {
                  "Image": "caddy:2-alpine",
                  "Args": ["caddy", "run", "--resume"],
                  "Env": ["CADDY_ADMIN=unix//run/unhost-caddy/admin.sock|0666"],
                  "Mounts": [
                    { "Type": "volume", "Source": "unhost-caddy-data-swarm-test", "Target": "/data" },
                    { "Type": "volume", "Source": "unhost-caddy-config-swarm-test", "Target": "/config" },
                    { "Type": "volume", "Source": "unhost-caddy-admin", "Target": "/run/unhost-caddy" }
                  ]
                }
              },
              "EndpointSpec": {
                "Ports": [
                  { "Protocol": "tcp", "PublishedPort": 80, "TargetPort": 80, "PublishMode": "host" },
                  { "Protocol": "tcp", "PublishedPort": 443, "TargetPort": 443, "PublishMode": "host" },
                  { "Protocol": "udp", "PublishedPort": 443, "TargetPort": 443, "PublishMode": "host" }
                ]
              }
            }
            """).RootElement.Clone();
        engine.IngressUpdateState = "paused";
        using var recovered = await client.PostAsync("/api/docker/import", null);
        Assert.Equal(HttpStatusCode.NoContent, recovered.StatusCode);
        Assert.Equal(3UL, engine.CaddySpec!.Value.GetProperty("TaskTemplate").GetProperty("ForceUpdate").GetUInt64());
        Assert.Equal("pause", engine.CaddySpec!.Value.GetProperty("UpdateConfig").GetProperty("FailureAction").GetString());
        var constraints = engine.CaddySpec!.Value.GetProperty("TaskTemplate").GetProperty("Placement").GetProperty("Constraints")
            .EnumerateArray().Select(c => c.GetString()).ToArray();
        Assert.Contains("node.role==manager", constraints);
        Assert.Contains("node.id==manager-node", constraints);
    }

    [Fact]
    public async Task ListServices_RequiresAuthenticationAndReturnsServiceDetails()
    {
        await using var engine = await Engine.StartAsync("active", manager: true);
        using var factory = new ApiFactory { DockerSocketPath = engine.SocketPath };
        using var client = factory.NewClient();

        using var unauthorized = await client.GetAsync(ServicesUrl);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);

        await SignInAsync(client);
        using var beforeImport = await client.GetAsync(ServicesUrl);
        Assert.Equal(HttpStatusCode.Conflict, beforeImport.StatusCode);
        await ImportAsync(client);
        using var wrongCluster = await client.GetAsync("/api/docker/services?swarmId=other");
        Assert.Equal(HttpStatusCode.Conflict, wrongCluster.StatusCode);

        using var crossSite = new HttpRequestMessage(HttpMethod.Post, CreateUrl)
        {
            Content = JsonContent.Create(new { name = "web", image = $"{ImageRepository}:stable" })
        };
        crossSite.Headers.Add("Origin", "https://untrusted.example");
        crossSite.Headers.Add("Sec-Fetch-Site", "cross-site");
        using var forbidden = await client.SendAsync(crossSite);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        using var wrongClusterCreate = await client.PostAsJsonAsync("/api/docker/service?swarmId=other",
            new { name = "web", image = $"{ImageRepository}:stable" });
        Assert.Equal(HttpStatusCode.Conflict, wrongClusterCreate.StatusCode);
        Assert.Equal(0, engine.CreateCount);

        var services = await client.GetFromJsonAsync<ServiceListItemResponse[]>(ServicesUrl);
        var external = Assert.Single(services!);
        Assert.Equal("external-test", external.Id);
        Assert.False(external.Managed);
        using var inspectMissing = await client.GetAsync(ServiceUrl + Scope);
        Assert.Equal(HttpStatusCode.NotFound, inspectMissing.StatusCode);

        using var scaleExternal = await client.PostAsJsonAsync("/api/docker/service/external-test/scale" + Scope, new { replicas = 3 });
        using var removeExternal = await client.DeleteAsync("/api/docker/service/external-test" + Scope);
        using var updateExternal = await client.PostAsJsonAsync("/api/docker/service/external-test/update" + Scope + "&version=42", new { });
        using var restartExternal = await RestartAsync(client, "external-test", "first");
        Assert.All(new[] { scaleExternal, removeExternal, updateExternal, restartExternal },
            response => Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode));
        Assert.Equal(0, engine.UpdateCount);
        Assert.Equal(0, engine.RemoveCount);
    }

    [Fact]
    public async Task Engine_ResolvesImageAndCreatesServiceWithPinnedDigest()
    {
        await using var engine = await Engine.StartAsync("active", manager: true);
        using var docker = new DockerService(engine.SocketPath);

        engine.DistributionDelay = TimeSpan.FromSeconds(11);
        var image = await docker.InspectDistributionAsync($"{ImageRepository}:stable");
        Assert.Equal(ImageDigest, image.Descriptor.Digest);
        var platform = Assert.Single(image.Platforms!);
        Assert.Equal("arm64", platform.Architecture);
        Assert.Equal("linux", platform.Os);

        var service = await docker.CreateServiceAsync(new DockerServiceSpec
        {
            Name = "web",
            TaskTemplate = new() { ContainerSpec = new() { Image = $"{ImageRepository}@{image.Descriptor.Digest}" } },
            Mode = new() { Replicated = new() { Replicas = 2 } },
            Labels = new() { ["unhost.application"] = "web" },
        });

        Assert.Equal("service-test", service.Id);
        Assert.Equal("example warning", Assert.Single(service.Warnings!));
    }

    [Fact]
    public async Task ServiceMutations_ForwardNestedSpecAndUpdateOptions()
    {
        await using var engine = await Engine.StartAsync("active", manager: true);
        using var factory = new ApiFactory { DockerSocketPath = engine.SocketPath };
        using var client = factory.NewClient();
        await SignInAsync(client);
        await ImportAsync(client);
        client.DefaultRequestHeaders.Add("X-Registry-Auth", "e30=");

        var spec = new DockerServiceSpec
        {
            Name = "web",
            TaskTemplate = new()
            {
                ContainerSpec = new()
                {
                    Image = $"{ImageRepository}@{ImageDigest}",
                    ReadOnly = false,
                    Mounts = [new() { Type = "tmpfs", Target = "/cache", TmpfsOptions = new() { Options = [["noexec"]] } }],
                },
                Resources = new() { MemorySwappiness = 0 },
            },
            Mode = new() { Replicated = new() { Replicas = 2 } },
            Labels = new() { ["unhost.application"] = "web" },
            UpdateConfig = new() { Order = "start-first" },
        };
        using var create = await client.PostAsJsonAsync(CreateUrl, spec);
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);

        const string updateUrl = ServiceUrl + "/update" + Scope + "&version=42&registryAuthFrom=spec&rollback=none";
        using var update = await client.PostAsJsonAsync(updateUrl, spec);
        Assert.Equal(HttpStatusCode.OK, update.StatusCode);
        var result = await update.Content.ReadFromJsonAsync<UpdateServiceResponse>();
        Assert.Equal("update warning", Assert.Single(Assert.IsType<string[]>(result?.Warnings)));

        Assert.Equal("e30=", engine.CreateRegistryAuth);
        Assert.Equal("e30=", engine.UpdateRegistryAuth);
        Assert.Equal("spec", engine.UpdateRegistryAuthFrom);
        Assert.Equal("none", engine.UpdateRollback);
        foreach (var forwarded in new[] { engine.CreatedSpec, engine.UpdatedSpec })
        {
            var task = forwarded.GetProperty("TaskTemplate");
            var container = task.GetProperty("ContainerSpec");
            Assert.False(container.GetProperty("ReadOnly").GetBoolean());
            Assert.False(container.TryGetProperty("Secrets", out _));
            Assert.Equal("noexec", container.GetProperty("Mounts")[0].GetProperty("TmpfsOptions").GetProperty("Options")[0][0].GetString());
            Assert.Equal(0, task.GetProperty("Resources").GetProperty("MemorySwappiness").GetInt32());
            Assert.Equal("start-first", forwarded.GetProperty("UpdateConfig").GetProperty("Order").GetString());
        }
    }

    [Fact]
    public async Task Init_AppliedBeforeDockerError_RegistersSameSwarmOnConcurrentRetries()
    {
        await using var engine = await Engine.StartAsync("inactive");
        using var factory = new ApiFactory { DockerSocketPath = engine.SocketPath };
        using var client = factory.NewClient();
        await SignInAsync(client);
        Assert.Equal("standalone", (await ReadClusterAsync(client)).State);

        using var rejected = await client.PostAsJsonAsync(InitUrl, new { advertiseAddress = "bad-address" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        Assert.Equal("standalone", (await ReadClusterAsync(client)).State);

        var responses = await Task.WhenAll(
            client.PostAsJsonAsync(InitUrl, new { advertiseAddress = " eth0 " }),
            client.PostAsJsonAsync(InitUrl, new { advertiseAddress = " eth0 " }));
        foreach (var response in responses)
        {
            using (response) Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        }

        using var import = await client.PostAsync(ImportUrl, null);
        Assert.Equal(HttpStatusCode.NoContent, import.StatusCode);
        var cluster = await ReadClusterAsync(client);
        Assert.Equal("swarm-test", cluster.SwarmId);
        Assert.True(cluster.Imported);
        Assert.Equal(2, engine.InitCount);
        Assert.Equal(1, engine.CaddyCreateCount);
        var spec = engine.CaddySpec!.Value;
        var task = spec.GetProperty("TaskTemplate");
        var container = task.GetProperty("ContainerSpec");
        Assert.Equal("caddy:2-alpine", container.GetProperty("Image").GetString());
        Assert.Equal("node.id==manager-node",
            Assert.Single(task.GetProperty("Placement").GetProperty("Constraints").EnumerateArray()).GetString());
        Assert.Equal(new[] { "caddy", "run", "--resume" },
            container.GetProperty("Args").EnumerateArray().Select(arg => arg.GetString()));
        Assert.Equal(new (string?, string?, string?)[]
            {
                ("volume", "unhost-caddy-data-swarm-test", "/data"), ("volume", "unhost-caddy-config-swarm-test", "/config"),
                ("volume", "unhost-caddy-admin", "/run/unhost-caddy")
            },
            container.GetProperty("Mounts").EnumerateArray().Select(mount =>
                (mount.GetProperty("Type").GetString(), mount.GetProperty("Source").GetString(), mount.GetProperty("Target").GetString())));
        Assert.Equal(new (string?, int, int, string?)[]
            {
                ("tcp", 80, 80, "host"), ("tcp", 443, 443, "host"), ("udp", 443, 443, "host")
            },
            spec.GetProperty("EndpointSpec").GetProperty("Ports").EnumerateArray().Select(port =>
                (port.GetProperty("Protocol").GetString(), port.GetProperty("PublishedPort").GetInt32(),
                    port.GetProperty("TargetPort").GetInt32(), port.GetProperty("PublishMode").GetString())));
        Assert.Equal("eth0", engine.AdvertiseAddress);
        Assert.True(engine.VersionRequests > 1);
    }

    [Theory]
    [InlineData("active", "1.40", "1.44", "worker")]
    [InlineData("locked", "1.40", "1.57", "unavailable")]
    [InlineData("inactive", "1.58", "1.58", "incompatible")]
    public async Task Cluster_IdentifiesEngineWithNoManagerAccess(
        string nodeState, string minimumApi, string apiVersion, string expected)
    {
        await using var engine = await Engine.StartAsync(nodeState, minimumApi, apiVersion: apiVersion);
        using var factory = new ApiFactory { DockerSocketPath = engine.SocketPath };
        using var client = factory.NewClient();
        await SignInAsync(client);

        var cluster = await ReadClusterAsync(client);
        Assert.Equal(expected, cluster.State);
        Assert.Null(cluster.SwarmId);
        Assert.Empty(cluster.Nodes);
        if (expected == "worker")
        {
            using var init = await client.PostAsJsonAsync(InitUrl, new { advertiseAddress = "eth0" });
            using var import = await client.PostAsync(ImportUrl, null);
            using var join = await client.GetAsync(JoinUrl);
            Assert.Equal(HttpStatusCode.Conflict, init.StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, import.StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, join.StatusCode);
            Assert.Equal(0, engine.InitCount);
        }
    }

    [Fact]
    public async Task JoinCommands_RequiresAuthenticationAndImport_AndReturnsUncachedRoleCommands()
    {
        await using var engine = await Engine.StartAsync("active", manager: true);
        using var factory = new ApiFactory { DockerSocketPath = engine.SocketPath };
        using var client = factory.NewClient();
        using var cluster = await client.GetAsync(ClusterUrl);
        using var init = await client.PostAsJsonAsync(InitUrl, new { advertiseAddress = "eth0" });
        using var import = await client.PostAsync(ImportUrl, null);
        using var join = await client.GetAsync(JoinUrl);
        Assert.All(new[] { cluster, init, import, join }, response =>
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode));

        await SignInAsync(client);
        using var beforeImport = await client.GetAsync(JoinUrl);
        Assert.Equal(HttpStatusCode.Conflict, beforeImport.StatusCode);

        client.DefaultRequestHeaders.Add("Origin", "https://untrusted.example");
        client.DefaultRequestHeaders.Add("Sec-Fetch-Site", "cross-site");
        using var crossOriginImport = await client.PostAsync(ImportUrl, null);
        using var crossOriginInit = await client.PostAsJsonAsync(InitUrl, new { advertiseAddress = "eth0" });
        Assert.Equal(HttpStatusCode.Forbidden, crossOriginImport.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, crossOriginInit.StatusCode);
        client.DefaultRequestHeaders.Remove("Origin");
        client.DefaultRequestHeaders.Remove("Sec-Fetch-Site");
        var unregistered = await ReadClusterAsync(client);
        Assert.False(unregistered.Imported);
        Assert.Collection(unregistered.Nodes,
            node => Assert.Equal(new ClusterNodeResponse("worker-node", "Alpha", "worker", "ready", "active"), node),
            node => Assert.Equal(new ClusterNodeResponse("manager-node", "Zulu", "manager", "ready", "active"), node));

        using var registered = await client.PostAsync(ImportUrl, null);
        Assert.Equal(HttpStatusCode.NoContent, registered.StatusCode);
        using var response = await client.GetAsync(JoinUrl);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var commands = Assert.IsType<ClusterJoinCommandsResponse>(
            await response.Content.ReadFromJsonAsync<ClusterJoinCommandsResponse>());
        Assert.Equal("docker swarm join --token SWMTKN-1-test-worker '[2001:db8::1]:2377'", commands.Worker);
        Assert.Equal("docker swarm join --token SWMTKN-1-test-manager '[2001:db8::1]:2377'", commands.Manager);
        Assert.DoesNotContain("SWMTKN-", commands.ToString());

        engine.OmitReadiness = true;
        using var malformed = await client.GetAsync(ClusterUrl);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, malformed.StatusCode);
    }

    [Fact]
    public async Task Deploy_ResolvesTagAndShowsRolloutReplicasAndPullFailureInListAndInspect()
    {
        await using var engine = await Engine.StartAsync("active", manager: true);
        using var factory = new ApiFactory { DockerSocketPath = engine.SocketPath };
        using var client = factory.NewClient();
        await SignInAsync(client);
        await ImportAsync(client);

        using var invalid = await client.PostAsJsonAsync(CreateUrl, new { image = "<invalid>" });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using var invalidImage = await client.PostAsJsonAsync(CreateUrl, new { name = "web", image = "<invalid>" });
        Assert.Equal(HttpStatusCode.BadRequest, invalidImage.StatusCode);
        using var unknown = await client.PostAsJsonAsync(CreateUrl, new { name = "web", image = $"{ImageRepository}:missing" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unknown.StatusCode);
        Assert.Contains("manifest unknown", await unknown.Content.ReadAsStringAsync());
        Assert.Equal(0, engine.CreateCount);

        var request = new
        {
            name = "web",
            kind = "worker",
            image = $"{ImageRepository}:stable",
            mode = new { replicated = new { replicas = 2 } },
        };
        var replies = await Task.WhenAll(client.PostAsJsonAsync(CreateUrl, request), client.PostAsJsonAsync(CreateUrl, request));
        foreach (var reply in replies)
        {
            using (reply)
            {
                Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
                Assert.Equal("service-test", (await reply.Content.ReadFromJsonAsync<CreateServiceResponse>())?.Id);
            }
        }

        Assert.Equal(1, engine.CreateCount);
        Assert.Equal(2, engine.DistributionCount);
        Assert.Equal("swarm-test", engine.CreatedSpec.GetProperty("Labels").GetProperty("unhost.swarm").GetString());
        using var conflicting = await client.PostAsJsonAsync(CreateUrl, new { name = "web", image = "nginx" });
        Assert.Equal(HttpStatusCode.Conflict, conflicting.StatusCode);

        var listed = await client.GetFromJsonAsync<ServiceListItemResponse[]>(ServicesUrl);
        var detail = await client.GetFromJsonAsync<ServiceListItemResponse>(ServiceUrl + Scope);
        foreach (var item in new[] { Assert.Single(listed!, x => x.Managed), detail! })
        {
            Assert.Equal("worker", item.Kind);
            Assert.True(item.CanScale);
            Assert.True(item.CanRestart);
            Assert.Equal($"{ImageRepository}@{ImageDigest}", item.Image);
            Assert.Equal(ImageDigest, item.Digest);
            Assert.Equal(2UL, item.DesiredReplicas);
            Assert.Equal(1UL, item.RunningReplicas);
            Assert.Equal("paused", item.RolloutStatus);
            Assert.Equal("update paused", item.RolloutMessage);
            Assert.Equal(new ServiceTaskError("task-rejected", "rejected", "pull failed", "No such image"),
                Assert.Single(item.TaskErrors!));
        }
    }

    [Fact]
    public async Task ApplicationActions_RejectScaleAndRestartAfterOwnershipChanges()
    {
        await using var engine = await Engine.StartAsync("active", manager: true);
        using var factory = new ApiFactory { DockerSocketPath = engine.SocketPath };
        using var client = factory.NewClient();
        await SignInAsync(client);
        await ImportAsync(client);
        using var create = await client.PostAsJsonAsync(CreateUrl, new { name = "web", image = $"{ImageRepository}@{ImageDigest}" });
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);

        engine.ChangeOwnershipOutOfBand();
        var detail = await client.GetFromJsonAsync<ServiceListItemResponse>(ServiceUrl + Scope);
        Assert.False(detail!.Managed);
        Assert.False(detail.CanScale);
        Assert.False(detail.CanRestart);

        using var scale = await client.PostAsJsonAsync(ServiceUrl + "/scale" + Scope + "&version=43", new { replicas = 3 });
        using var restart = await RestartAsync(client, "service-test", "after-ownership-change");
        Assert.Equal(HttpStatusCode.Conflict, scale.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, restart.StatusCode);
        Assert.Equal(0, engine.UpdateCount);
    }

    [Fact]
    public async Task ApplicationActions_ScaleRestartAndRemoveConvergeAfterAmbiguousDockerErrors()
    {
        await using var engine = await Engine.StartAsync("active", manager: true);
        using var factory = new ApiFactory { DockerSocketPath = engine.SocketPath };
        using var client = factory.NewClient();
        await SignInAsync(client);
        await ImportAsync(client);

        using var create = await client.PostAsJsonAsync(CreateUrl, new
        {
            name = "web",
            taskTemplate = new
            {
                containerSpec = new
                {
                    image = $"{ImageRepository}@{ImageDigest}",
                    env = new[] { "APP_ENV=production" },
                    mounts = new[] { new { type = "tmpfs", target = "/cache" } },
                },
                resources = new { memorySwappiness = 0 },
            },
            updateConfig = new { order = "start-first" },
        });
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        Assert.Equal(0, engine.DistributionCount);

        using var retag = await client.PostAsJsonAsync(ServiceUrl + "/update" + Scope + "&version=42",
            new { taskTemplate = new { containerSpec = new { image = $"{ImageRepository}:stable" } } });
        Assert.Equal(HttpStatusCode.OK, retag.StatusCode);
        Assert.Equal(1, engine.DistributionCount);
        var updatedTask = engine.UpdatedSpec.GetProperty("TaskTemplate");
        var updatedContainer = updatedTask.GetProperty("ContainerSpec");
        Assert.Equal($"{ImageRepository}@{ImageDigest}", updatedContainer.GetProperty("Image").GetString());
        Assert.Equal("APP_ENV=production", updatedContainer.GetProperty("Env")[0].GetString());
        Assert.Equal("/cache", updatedContainer.GetProperty("Mounts")[0].GetProperty("Target").GetString());
        Assert.Equal(0, updatedTask.GetProperty("Resources").GetProperty("MemorySwappiness").GetInt32());
        Assert.Equal("start-first", engine.UpdatedSpec.GetProperty("UpdateConfig").GetProperty("Order").GetString());

        engine.FailAfterUpdate = true;
        using var failedScale = await client.PostAsJsonAsync(ServiceUrl + "/scale" + Scope, new { replicas = 0 });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failedScale.StatusCode);
        using var scaleRetry = await client.PostAsJsonAsync(ServiceUrl + "/scale" + Scope, new { replicas = 0 });
        Assert.Equal(HttpStatusCode.NoContent, scaleRetry.StatusCode);
        Assert.Equal(0UL, engine.UpdatedSpec.GetProperty("Mode").GetProperty("Replicated").GetProperty("Replicas").GetUInt64());
        Assert.Equal(2, engine.UpdateCount);

        engine.FailAfterUpdate = true;
        using var failedRestart = await RestartAsync(client, "service-test", "first");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failedRestart.StatusCode);
        using var restartRetry = await RestartAsync(client, "service-test", "first");
        Assert.Equal(HttpStatusCode.NoContent, restartRetry.StatusCode);
        using var nextRestart = await RestartAsync(client, "service-test", "second");
        Assert.Equal(HttpStatusCode.NoContent, nextRestart.StatusCode);
        using var delayedRetry = await RestartAsync(client, "service-test", "first");
        Assert.Equal(HttpStatusCode.NoContent, delayedRetry.StatusCode);
        Assert.Equal(4, engine.UpdateCount);
        Assert.Equal(2UL, engine.UpdatedSpec.GetProperty("TaskTemplate").GetProperty("ForceUpdate").GetUInt64());

        engine.FailAfterRemove = true;
        using var failedRemove = await client.DeleteAsync(ServiceUrl + Scope);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failedRemove.StatusCode);
        using var removeRetry = await client.DeleteAsync(ServiceUrl + Scope);
        Assert.Equal(HttpStatusCode.NoContent, removeRetry.StatusCode);
        Assert.Equal(1, engine.RemoveCount);
        await using var connection = new SqliteConnection($"Data Source={factory.DataDirectory}/unhost.db;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM SwarmRestarts WHERE SwarmId = 'swarm-test' AND ServiceId = 'service-test'";
        Assert.Equal(0L, await command.ExecuteScalarAsync());

        using var inspect = await client.GetAsync(ServiceUrl + Scope);
        Assert.Equal(HttpStatusCode.NotFound, inspect.StatusCode);
    }

    [Fact]
    public async Task Remove_ByNameCancelsPendingDeployment()
    {
        await using var engine = await Engine.StartAsync("active", manager: true);
        using var factory = new ApiFactory { DockerSocketPath = engine.SocketPath };
        using var client = factory.NewClient();
        await SignInAsync(client);
        await ImportAsync(client);

        engine.FailBeforeCreate = true;
        using var failed = await client.PostAsJsonAsync(CreateUrl, new { name = "web", image = $"{ImageRepository}:stable" });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);

        using var removed = await client.DeleteAsync("/api/docker/service/web" + Scope);
        Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        Assert.Equal(0, engine.RemoveCount);

        // A changed request would conflict with the saved intent if cancellation left it behind.
        using var redeployed = await client.PostAsJsonAsync(CreateUrl,
            new { name = "web", image = $"{ImageRepository}@{ImageDigest}" });
        Assert.Equal(HttpStatusCode.OK, redeployed.StatusCode);
    }

    [Fact]
    public async Task TaskHistory_SuppressesSupersededFailuresAndBatchesServiceList()
    {
        await using var engine = await Engine.StartAsync("active", manager: true);
        using var factory = new ApiFactory { DockerSocketPath = engine.SocketPath };
        using var client = factory.NewClient();
        await SignInAsync(client);
        await ImportAsync(client);
        using var created = await client.PostAsJsonAsync(CreateUrl, new
        {
            name = "web",
            image = $"{ImageRepository}@{ImageDigest}",
            mode = new { replicated = new { replicas = 3 } },
        });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        engine.CustomTaskHistory = true;

        var deploying = await client.GetFromJsonAsync<ServiceListItemResponse>(ServiceUrl + Scope);
        Assert.Equal("deploying", deploying!.RolloutStatus);
        Assert.Empty(deploying.TaskErrors!);

        engine.AddCurrentFailures = true;
        var requests = engine.TaskRequests;
        var services = await client.GetFromJsonAsync<ServiceListItemResponse[]>(ServicesUrl);
        Assert.Equal(2, services!.Length);
        Assert.Equal(requests + 1, engine.TaskRequests);
        var managed = Assert.Single(services, service => service.Managed);
        Assert.Equal("degraded", managed.RolloutStatus);
        Assert.Equal(new[] { "newest-error", "current-error" }, managed.TaskErrors!.Select(error => error.TaskId));
    }

    [Fact]
    public async Task Logs_StreamOutputAndReportUnsupportedDriver()
    {
        await using var engine = await Engine.StartAsync("active", manager: true);
        using var factory = new ApiFactory { DockerSocketPath = engine.SocketPath };
        using var client = factory.NewClient();
        await SignInAsync(client);
        await ImportAsync(client);
        using var create = await client.PostAsJsonAsync(CreateUrl, new { name = "web", image = $"{ImageRepository}@{ImageDigest}" });
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);

        engine.LogFailureStatus = 500;
        using var unsupported = await client.GetAsync(ServiceUrl + "/logs" + Scope);
        Assert.Equal(HttpStatusCode.NotImplemented, unsupported.StatusCode);
        Assert.Contains("logging driver", await unsupported.Content.ReadAsStringAsync());

        engine.LogFailureStatus = 501;
        using var notImplemented = await client.GetAsync(ServiceUrl + "/logs" + Scope);
        Assert.Equal(HttpStatusCode.NotImplemented, notImplemented.StatusCode);
        Assert.Contains("journald", await notImplemented.Content.ReadAsStringAsync());

        engine.LogFailureStatus = null;
        using var logs = await client.GetAsync(ServiceUrl + "/logs" + Scope + "&tail=5");
        Assert.Equal("text/event-stream", logs.Content.Headers.ContentType?.MediaType);
        var events = await logs.Content.ReadAsStringAsync();
        Assert.Contains("event: ready", events);
        Assert.Contains("event: log", events);
        Assert.Contains("application booted", events);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Startup_ReconcilesDeploymentWithOrWithoutAnExistingService(bool appliedBeforeFailure)
    {
        await using var engine = await Engine.StartAsync("active", manager: true);
        using var owner = new ApiFactory { DockerSocketPath = engine.SocketPath };
        var request = new { name = "web", image = $"{ImageRepository}:stable" };

        using (var first = new ApiFactory(owner.DataDirectory) { DockerSocketPath = engine.SocketPath })
        using (var client = first.NewClient())
        {
            await SignInAsync(client);
            await ImportAsync(client);
            engine.FailAfterCreate = appliedBeforeFailure;
            engine.FailBeforeCreate = !appliedBeforeFailure;
            using var interrupted = await client.PostAsJsonAsync(CreateUrl, request);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, interrupted.StatusCode);
        }

        using var second = new ApiFactory(owner.DataDirectory) { DockerSocketPath = engine.SocketPath };
        using var restarted = second.NewClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var connection = new SqliteConnection($"Data Source={owner.DataDirectory}/unhost.db;Pooling=False");
        await connection.OpenAsync(timeout.Token);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT ServiceId FROM SwarmApplications WHERE Name = 'web' AND SwarmId = 'swarm-test'";
        while ((await command.ExecuteScalarAsync(timeout.Token)) is not string)
            await Task.Delay(25, timeout.Token);
        Assert.Equal("service-test", await command.ExecuteScalarAsync(timeout.Token));

        await LogInAsync(restarted);
        using var retried = await restarted.PostAsJsonAsync(CreateUrl, request);
        Assert.Equal(HttpStatusCode.OK, retried.StatusCode);
        Assert.Equal("service-test", (await retried.Content.ReadFromJsonAsync<CreateServiceResponse>())?.Id);
        Assert.Equal(appliedBeforeFailure ? 1 : 2, engine.CreateCount);
        Assert.Equal(1, engine.DistributionCount);
    }

    private static async Task ImportAsync(HttpClient client)
    {
        using var import = await client.PostAsync(ImportUrl, null);
        Assert.Equal(HttpStatusCode.NoContent, import.StatusCode);
    }

    private static async Task<HttpResponseMessage> RestartAsync(HttpClient client, string id, string key)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/docker/service/{id}/restart{Scope}");
        request.Headers.Add("Idempotency-Key", key);
        return await client.SendAsync(request);
    }

    private static async Task<LocalClusterResponse> ReadClusterAsync(HttpClient client) =>
        Assert.IsType<LocalClusterResponse>(await client.GetFromJsonAsync<LocalClusterResponse>(ClusterUrl));

    internal static async Task SignInAsync(HttpClient client)
    {
        const string email = "operator@example.com";
        const string password = "Test-Password123!";
        using var setup = await client.PostAsJsonAsync("/api/auth/setup",
            new { email, password, bootstrapSecret = ApiFactory.BootstrapSecret });
        Assert.Equal(HttpStatusCode.Created, setup.StatusCode);
        await LogInAsync(client);
    }

    private static async Task LogInAsync(HttpClient client)
    {
        using var login = await client.PostAsJsonAsync("/api/auth/login",
            new { email = "operator@example.com", password = "Test-Password123!", isPersistent = false });
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
    }

    internal sealed class Engine(WebApplication app, string socketPath, string nodeState, bool manager) : IAsyncDisposable
    {
        private volatile string _nodeState = nodeState;
        private volatile bool _manager = manager;
        private int _versionRequests;
        private int _initCount;

        public string SocketPath { get; } = socketPath;
        public int InitCount => Volatile.Read(ref _initCount);
        public int VersionRequests => Volatile.Read(ref _versionRequests);
        public string? AdvertiseAddress { get; private set; }
        public bool OmitReadiness { get; set; }
        public string ManagerAvailability { get; set; } = "active";
        public string ConnectedNodeId { get; set; } = "manager-node";
        public bool FailCaddy { get; set; }
        public string IngressTaskState { get; set; } = "running";
        public string? IngressTaskErr { get; set; }
        public string? IngressUpdateState { get; set; }
        public int OutOfSequenceCount { get; set; }
        public string? CaddyLogs { get; set; }
        public Dictionary<string, Dictionary<string, string>> Volumes { get; } = new(StringComparer.Ordinal);
        public List<JsonElement> ExtraRoutes { get; } = [];
        public void DropServiceOutOfBand() => _service = null;
        public Action? AfterRouteDelete { get; set; }
        public Action? AfterRollback { get; set; }
        public void ChangeOwnershipOutOfBand()
        {
            var spec = System.Text.Json.Nodes.JsonNode.Parse(_service!.Value.GetRawText())!;
            spec["Labels"]!["unhost.intent"] = "another-intent";
            _service = JsonSerializer.SerializeToElement(spec);
            _serviceVersion++;
        }
        public JsonElement CreatedSpec { get; private set; }
        public JsonElement UpdatedSpec { get; private set; }
        public string? CreateRegistryAuth { get; private set; }
        public string? UpdateRegistryAuth { get; private set; }
        public string? UpdateRegistryAuthFrom { get; private set; }
        public string? UpdateRollback { get; private set; }

        private JsonElement? _service;
        private JsonElement? _previousService;
        private ulong _serviceVersion = 42;
        public int CreateCount { get; private set; }
        public int CaddyCreateCount { get; private set; }
        public JsonElement? CaddySpec { get; set; }
        public JsonElement? IngressRoute { get; private set; }
        private bool _ingressNetworkExists;
        public int UpdateCount { get; private set; }
        public int RemoveCount { get; private set; }
        public int DistributionCount { get; private set; }
        public TimeSpan DistributionDelay { get; set; }
        public int TaskRequests { get; private set; }
        public bool CustomTaskHistory { get; set; }
        public bool AddCurrentFailures { get; set; }
        public bool FailBeforeCreate { get; set; }
        public bool FailAfterCreate { get; set; }
        public bool FailAfterUpdate { get; set; }
        public bool FailAfterRemove { get; set; }
        public Func<HttpContext, Task>? LiveLogs { get; set; }
        public int? LogFailureStatus { get; set; }

        private object Service(string id, object spec, bool includeStatus) => new
        {
            ID = id,
            Version = new { Index = id == "service-test" ? _serviceVersion : 42UL },
            Spec = spec,
            ServiceStatus = includeStatus && !CustomTaskHistory ? new { RunningTasks = 1, DesiredTasks = 2 } : null,
            UpdateStatus = id == "ingress-test"
                ? (IngressUpdateState is null ? null : new { State = IngressUpdateState, Message = "ingress paused" })
                : (CustomTaskHistory ? null : new { State = "paused", Message = "update paused" }),
        };

        private object ExternalService(bool includeStatus) =>
            Service("external-test", new { Name = "external", Labels = new Dictionary<string, string> { ["unhost.application"] = "external" } }, includeStatus);

        public static async Task<Engine> StartAsync(
            string nodeState, string minimumApi = "1.40", bool manager = false, string apiVersion = "1.57", string swarmId = "swarm-test")
        {
            var socketPath = Path.Combine(Path.GetTempPath(), $"unhost-{Guid.NewGuid():N}.sock");
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.ConfigureKestrel(options => options.ListenUnixSocket(socketPath));
            builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.PropertyNamingPolicy = null);
            var app = builder.Build();
            var engine = new Engine(app, socketPath, nodeState, manager);
            var api = app.MapGroup($"/v{apiVersion}");
            app.MapGet("/config", (HttpResponse response) =>
            {
                if (engine.FailCaddy) return Results.StatusCode(503);
                response.Headers.ETag = "\"/config/ test\"";
                var routes = new List<JsonElement>(engine.ExtraRoutes);
                if (engine.IngressRoute is { } route) routes.Add(route);
                return Results.Json(new
                {
                    apps = new { http = new { servers = new { unhost = new
                    {
                        listen = new[] { ":443" },
                        routes
                    } } } }
                });
            });
            app.MapPost("/config/apps/http/servers/unhost/routes", async (HttpRequest request) =>
            {
                using var body = await JsonDocument.ParseAsync(request.Body, cancellationToken: request.HttpContext.RequestAborted);
                engine.IngressRoute = body.RootElement.Clone();
                return Results.Ok();
            });
            app.MapGet("/id/unhost-route-service-test", IResult () =>
                engine.IngressRoute is { } route ? Results.Json(route) : Results.NotFound());
            app.MapDelete("/id/unhost-route-service-test", IResult () =>
            {
                if (!engine.IngressRoute.HasValue) return Results.NotFound();
                engine.IngressRoute = null;
                engine.AfterRouteDelete?.Invoke();
                return Results.Ok();
            });
            app.MapGet("/version", () =>
            {
                Interlocked.Increment(ref engine._versionRequests);
                return new { Version = "29.10.0", ApiVersion = apiVersion, MinAPIVersion = minimumApi };
            });
            api.MapGet("/info", () => new
            {
                ServerVersion = "29.10.0",
                Swarm = new { LocalNodeState = engine._nodeState, ControlAvailable = engine._manager, NodeID = engine.ConnectedNodeId },
            });
            api.MapPost("/swarm/init", async Task<IResult> (HttpRequest request) =>
            {
                Interlocked.Increment(ref engine._initCount);
                using var body = await JsonDocument.ParseAsync(request.Body, cancellationToken: request.HttpContext.RequestAborted);
                engine.AdvertiseAddress = body.RootElement.GetProperty("AdvertiseAddr").GetString();
                if (engine.AdvertiseAddress != "eth0") return Results.BadRequest();
                engine._nodeState = "active";
                engine._manager = true;
                return Results.StatusCode(500);
            });
            api.MapGet("/swarm", IResult () =>
            {
                if (!engine._manager || !string.Equals(engine._nodeState, "active", StringComparison.Ordinal))
                {
                    var message = string.Equals(engine._nodeState, "locked", StringComparison.Ordinal)
                        ? "Swarm is encrypted and needs to be unlocked before it can be used. Please use \"docker swarm unlock\" to unlock it."
                        : "This node is not a swarm manager. Use \"docker swarm init\" or \"docker swarm join\" to connect this node to swarm and try again.";
                    return Results.Json(new { message }, statusCode: StatusCodes.Status503ServiceUnavailable);
                }

                return Results.Json(new
                {
                    ID = swarmId,
                    JoinTokens = new { Worker = "SWMTKN-1-test-worker", Manager = "SWMTKN-1-test-manager" },
                });
            });
            api.MapGet("/nodes", () =>
            {
                var nodes = new List<object>
                {
                    Node("manager-node", "Zulu", "manager", engine.OmitReadiness ? null : "ready", "[2001:db8::1]:2377", engine.ManagerAvailability),
                    Node("worker-node", "Alpha", "worker", "ready", null, "active"),
                };
                if (engine.ConnectedNodeId != "manager-node")
                    nodes.Add(Node(engine.ConnectedNodeId, "Yankee", "manager", "ready", "[2001:db8::2]:2377", "active"));
                return nodes;
            });
            api.MapGet("/volumes/{name}", IResult (string name) => engine.Volumes.TryGetValue(name, out var labels)
                ? Results.Json(new { Name = name, Driver = "local", Labels = labels })
                : Results.NotFound());
            api.MapPost("/volumes/create", async Task<IResult> (HttpRequest request) =>
            {
                using var body = await JsonDocument.ParseAsync(request.Body, cancellationToken: request.HttpContext.RequestAborted);
                var name = body.RootElement.GetProperty("Name").GetString()!;
                var labels = body.RootElement.TryGetProperty("Labels", out var l)
                    ? l.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString() ?? "")
                    : new Dictionary<string, string>();
                engine.Volumes[name] = labels;
                return Results.Json(new { Name = name, Driver = "local", Labels = labels }, statusCode: 201);
            });
            api.MapGet("/networks/unhost-ingress", IResult () => engine._ingressNetworkExists
                ? Results.Json(new
                {
                    Id = "ingress-network", Name = "unhost-ingress", Driver = "overlay", Scope = "swarm",
                    Labels = new Dictionary<string, string> { ["unhost.ingress.swarm"] = "swarm-test" }
                })
                : Results.NotFound());
            api.MapPost("/networks/create", () =>
            {
                engine._ingressNetworkExists = true;
                return Results.Json(new { Id = "ingress-network" }, statusCode: 201);
            });
            api.MapGet("/distribution/{**path}", async Task<IResult> (string path, CancellationToken cancellation) =>
            {
                engine.DistributionCount++;
                await Task.Delay(engine.DistributionDelay, cancellation);
                return Uri.UnescapeDataString(path) == $"{ImageRepository}:stable/json"
                    ? Results.Json(new
                    {
                        Descriptor = new { digest = ImageDigest, mediaType = "application/vnd.oci.image.index.v1+json", size = 542 },
                        Platforms = new[] { new { architecture = "arm64", os = "linux" } },
                    })
                    : Results.NotFound(new { message = "manifest unknown" });
            });
            api.MapPost("/services/create", async Task<IResult> (HttpRequest request) =>
            {
                using var body = await JsonDocument.ParseAsync(request.Body, cancellationToken: request.HttpContext.RequestAborted);
                var spec = body.RootElement;
                if (spec.GetProperty("Name").GetString() == "unhost-caddy")
                {
                    engine.CaddyCreateCount++;
                    if (engine.CaddySpec.HasValue) return Results.Conflict();
                    engine.CaddySpec = spec.Clone();
                    return Results.Json(new { ID = "ingress-test" }, statusCode: 201);
                }

                engine.CreateCount++;
                if (engine.FailBeforeCreate)
                {
                    engine.FailBeforeCreate = false;
                    return Results.StatusCode(500);
                }
                if (engine._service.HasValue) return Results.Conflict();
                var image = spec.GetProperty("TaskTemplate").GetProperty("ContainerSpec").GetProperty("Image").GetString();
                var label = spec.GetProperty("Labels").GetProperty("unhost.application").GetString();
                if (spec.GetProperty("Name").GetString() != "web" || image != $"{ImageRepository}@{ImageDigest}" ||
                    label != "web") return Results.BadRequest();
                var cloned = spec.Clone();
                engine._service = cloned;
                engine.CreatedSpec = cloned;
                engine._previousService = cloned;
                engine.CreateRegistryAuth = request.Headers["X-Registry-Auth"].ToString();
                if (engine.FailAfterCreate) return Results.StatusCode(500);
                return Results.Json(new { ID = "service-test", Warnings = new[] { "example warning" } }, statusCode: 201);
            });
            api.MapPost("/services/ingress-test/update", async Task<IResult> (HttpRequest request) =>
            {
                using var body = await JsonDocument.ParseAsync(request.Body, cancellationToken: request.HttpContext.RequestAborted);
                engine.CaddySpec = body.RootElement.Clone();
                engine.IngressUpdateState = null;
                return Results.Json(new { Warnings = Array.Empty<string>() });
            });
            api.MapPost("/services/service-test/update", async Task<IResult> (HttpRequest request) =>
            {
                if (request.Query["version"] != engine._serviceVersion.ToString()) return Results.Conflict();
                if (string.IsNullOrEmpty(request.Query["rollback"]) && engine.OutOfSequenceCount > 0)
                {
                    engine.OutOfSequenceCount--;
                    engine._serviceVersion++;
                    return Results.Json(new { message = "rpc error: code = Unknown desc = update out of sequence" }, statusCode: 500);
                }
                using var body = await JsonDocument.ParseAsync(request.Body, cancellationToken: request.HttpContext.RequestAborted);
                var rollback = request.Query["rollback"].ToString();
                var before = engine._service;
                // Simulate SwarmKit restoring PreviousSpec (which predated ingress attachment) on rollback=previous.
                engine._service = engine.UpdatedSpec = rollback == "previous" && engine._previousService is { } prev
                    ? prev
                    : body.RootElement.Clone();
                engine._previousService = before;
                engine.UpdateRegistryAuth = request.Headers["X-Registry-Auth"].ToString();
                engine.UpdateRegistryAuthFrom = request.Query["registryAuthFrom"].ToString();
                engine.UpdateRollback = rollback;
                if (rollback == "previous") engine.AfterRollback?.Invoke();
                engine.UpdateCount++;
                engine._serviceVersion++;
                if (engine.FailAfterUpdate)
                {
                    engine.FailAfterUpdate = false;
                    return Results.StatusCode(500);
                }
                return Results.Json(new { Warnings = new[] { "update warning" } });
            });
            api.MapDelete("/services/service-test", IResult () =>
            {
                if (!engine._service.HasValue) return Results.NotFound();
                engine.RemoveCount++;
                engine._service = null;
                return engine.FailAfterRemove ? Results.StatusCode(500) : Results.NoContent();
            });
            api.MapGet("/secrets", IResult () => Results.Json(Array.Empty<object>()));
            api.MapGet("/services", IResult (HttpRequest request) =>
            {
                if (request.Query["status"] != "true" && string.IsNullOrEmpty(request.Query["filters"])) return Results.BadRequest();
                var services = new List<object> { engine.ExternalService(true) };
                if (engine.CaddySpec is { } ingress) services.Add(engine.Service("ingress-test", ingress, true));
                if (engine._service is { } spec) services.Add(engine.Service("service-test", spec, true));
                return Results.Json(services);
            });
            api.MapGet("/services/{id}", IResult (string id) => id switch
            {
                "unhost-caddy" when engine.CaddySpec is { } ingress => Results.Json(engine.Service("ingress-test", ingress, false)),
                "external-test" or "external" => Results.Json(engine.ExternalService(false)),
                "service-test" or "web" when engine._service is { } spec => Results.Json(engine.Service("service-test", spec, false)),
                _ => Results.NotFound(new { message = "no such service" }),
            });
            api.MapGet("/services/ingress-test/logs", IResult () =>
            {
                var payload = System.Text.Encoding.UTF8.GetBytes(engine.CaddyLogs ?? "");
                var frame = new byte[8 + payload.Length];
                frame[0] = 1;
                System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(4, 4), payload.Length);
                payload.CopyTo(frame, 8);
                return Results.Bytes(frame, "application/vnd.docker.raw-stream");
            });
            api.MapGet("/services/service-test/logs", IResult (HttpContext context) => engine.LiveLogs is { } live
                ? Results.Stream(_ => live(context), "application/vnd.docker.raw-stream")
                : engine.LogFailureStatus switch
            {
                500 => Results.Json(new { message = "configured logging driver does not support reading" }, statusCode: 500),
                501 => Results.StatusCode(501),
                _ => Results.Text("application booted\n", "application/vnd.docker.raw-stream"),
            });
            api.MapGet("/tasks", IResult (HttpRequest request) =>
            {
                engine.TaskRequests++;
                var filters = request.Query["filters"].ToString();
                if (filters == """{"service":["external-test"]}""") return Results.Json(Array.Empty<object>());
                if (filters == """{"service":["ingress-test"]}""")
                {
                    return Results.Json(new[]
                    {
                        new
                        {
                            ID = "ingress-task-1",
                            ServiceID = "ingress-test",
                            DesiredState = engine.IngressTaskState == "running" ? "running" : "shutdown",
                            Status = new { State = engine.IngressTaskState, Message = "", Err = engine.IngressTaskErr ?? "" }
                        }
                    });
                }
                if (filters.Length > 0 && filters != """{"service":["service-test"]}""") return Results.BadRequest();
                if (engine.CustomTaskHistory)
                {
                    var tasks = new List<object>
                    {
                        SwarmTask("old-error", 1, "failed", "shutdown", 1, 5),
                        SwarmTask("replacement", 1, "running", "running", 2, 2),
                        SwarmTask("rolling-out", 2, "preparing", "running", 3, 3),
                    };
                    if (engine.AddCurrentFailures)
                    {
                        tasks.Add(SwarmTask("current-error", 2, "rejected", "shutdown", 4, 4));
                        tasks.Add(SwarmTask("newest-error", 3, "failed", "shutdown", 3, 6));
                    }
                    return Results.Json(tasks);
                }

                return Results.Json(new[]
                {
                    new { ID = "task-running", ServiceID = "service-test", DesiredState = "running", Status = new { State = "running", Message = "", Err = "" } },
                    new { ID = "task-rejected", ServiceID = "service-test", DesiredState = "shutdown", Status = new { State = "rejected", Message = "pull failed", Err = "No such image" } },
                });
            });
            try
            {
                await app.StartAsync();
                return engine;
            }
            catch
            {
                await engine.DisposeAsync();
                throw;
            }
        }

        private static object SwarmTask(string id, int slot, string state, string desired, int created, int updated) => new
        {
            ID = id,
            ServiceID = "service-test",
            Slot = slot,
            DesiredState = desired,
            CreatedAt = new DateTimeOffset(2026, 11, 30, 12, created, 0, TimeSpan.Zero),
            UpdatedAt = new DateTimeOffset(2026, 11, 30, 12, updated, 0, TimeSpan.Zero),
            Status = new { State = state },
        };

        private static object Node(string id, string hostname, string role, string? readiness, string? address, string availability = "active") => new
        {
            ID = id,
            Description = new { Hostname = hostname },
            Spec = new { Role = role, Availability = availability },
            Status = new { State = readiness },
            ManagerStatus = address is null ? null : new { Addr = address },
        };

        public async ValueTask DisposeAsync()
        {
            await app.DisposeAsync();
            File.Delete(SocketPath);
        }
    }
}
