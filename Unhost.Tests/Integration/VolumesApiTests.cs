extern alias AgentApp;

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentApp::Unhost.Agent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Unhost.Application.Models.DTO.Response;
using Unhost.Docker.Models;

namespace Unhost.Tests.Integration;

[Trait("Category", "Integration")]
public sealed class VolumesApiTests
{
    private const string SwarmId = "swarm-volumes";
    private const string ImageRepo = "ghcr.io/example/stateful";
    private const string DigestV1 = "sha256:1111111111111111111111111111111111111111111111111111111111111111";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task DeployWithMultipleNamedVolumes_PinsStorageNode_EnforcesSingleWriterStopFirst_AndPreservesDataOnRemoval()
    {
        await using var engine = await VolumeMockDockerEngine.StartAsync();
        using var factory = new ApiFactory
        {
            DockerSocketPath = engine.SocketPath,
            CaddyAdminSocketPath = engine.SocketPath
        };
        using var client = factory.NewClient();
        await DockerApiTests.SignInAsync(client);

        using var import = await client.PostAsync("/api/docker/import", null);
        Assert.Equal(HttpStatusCode.NoContent, import.StatusCode);

        // 1. Reject replicas > 1 when attaching a writable local named volume.
        using var badReplicas = await client.PostAsJsonAsync($"/api/docker/service?swarmId={SwarmId}", new
        {
            name = "postgres",
            kind = "worker",
            image = $"{ImageRepo}@{DigestV1}",
            mode = new { replicated = new { replicas = 2 } },
            storageNodeId = "node-mgr",
            volumes = new[]
            {
                new { volumeName = "pg-data", mountPath = "/var/lib/postgresql/data", readOnly = false }
            }
        });
        Assert.Equal(HttpStatusCode.BadRequest, badReplicas.StatusCode);

        // 2. Deploy with two named volumes pinned to the same storage node.
        using var create = await client.PostAsJsonAsync($"/api/docker/service?swarmId={SwarmId}", new
        {
            name = "postgres",
            kind = "worker",
            image = $"{ImageRepo}@{DigestV1}",
            mode = new { replicated = new { replicas = 1 } },
            storageNodeId = "node-mgr",
            volumes = new[]
            {
                new { volumeName = "pg-data", mountPath = "/var/lib/postgresql/data", readOnly = false },
                new { volumeName = "pg-backups", mountPath = "/backups", readOnly = false }
            }
        });
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        var created = (await create.Content.ReadFromJsonAsync<CreateServiceResponse>(JsonOptions))!;

        var spec = engine.GetServiceSpec(created.Id)!;
        Assert.Equal(["node.id==node-mgr"], spec.TaskTemplate!.Placement!.Constraints!);
        Assert.Equal("stop-first", spec.UpdateConfig!.Order);
        Assert.Equal(1ul, spec.UpdateConfig.Parallelism);
        Assert.Equal("stop-first", spec.RollbackConfig!.Order);
        Assert.Equal(1ul, spec.RollbackConfig.Parallelism);
        Assert.Equal(2, spec.TaskTemplate.ContainerSpec!.Mounts!.Length);
        Assert.True(engine.ManagerVolumes.ContainsKey("pg-data"));
        Assert.True(engine.ManagerVolumes.ContainsKey("pg-backups"));

        // 3. Inspect shows both mount paths, named volumes, storage node, and stop-first policy.
        var inspected = await client.GetFromJsonAsync<ServiceListItemResponse>(
            $"/api/docker/service/{created.Id}?swarmId={SwarmId}", JsonOptions);
        Assert.NotNull(inspected?.Storage);
        Assert.Equal("node-mgr", inspected.Storage.StorageNodeId);
        Assert.Equal("manager-1", inspected.Storage.StorageNodeHostname);
        Assert.Equal("ready", inspected.Storage.StorageNodeStatus);
        Assert.True(inspected.Storage.SingleWriterEnforced);
        Assert.Equal("stop-first", inspected.Storage.UpdateOrder);
        Assert.Equal(2, inspected.Storage.Volumes.Length);
        Assert.Contains(inspected.Storage.Volumes, v => v.VolumeName == "pg-data" && v.MountPath == "/var/lib/postgresql/data");
        Assert.Contains(inspected.Storage.Volumes, v => v.VolumeName == "pg-backups" && v.MountPath == "/backups");

        // 4. Scaling above 1 is rejected while writable local volumes are attached.
        using var scaleUp = await client.PostAsJsonAsync(
            $"/api/docker/service/{created.Id}/scale?swarmId={SwarmId}",
            new { replicas = 2 });
        Assert.Equal(HttpStatusCode.BadRequest, scaleUp.StatusCode);

        // 5. Another app cannot claim the same writable volume while postgres mounts it.
        using var conflictCreate = await client.PostAsJsonAsync($"/api/docker/service?swarmId={SwarmId}", new
        {
            name = "second-writer",
            kind = "worker",
            image = $"{ImageRepo}@{DigestV1}",
            mode = new { replicated = new { replicas = 1 } },
            storageNodeId = "node-mgr",
            volumes = new[]
            {
                new { volumeName = "pg-data", mountPath = "/data", readOnly = false }
            }
        });
        Assert.Equal(HttpStatusCode.Conflict, conflictCreate.StatusCode);

        // 6. Deleting an attached volume is blocked with 409.
        using var deleteAttached = await client.DeleteAsync($"/api/docker/volumes/pg-data?swarmId={SwarmId}");
        Assert.Equal(HttpStatusCode.Conflict, deleteAttached.StatusCode);

        // 7. Removing the application preserves both named volumes and lists them as detached.
        using var removeApp = await client.DeleteAsync($"/api/docker/service/{created.Id}?swarmId={SwarmId}");
        Assert.Equal(HttpStatusCode.NoContent, removeApp.StatusCode);
        Assert.True(engine.ManagerVolumes.ContainsKey("pg-data"));
        Assert.True(engine.ManagerVolumes.ContainsKey("pg-backups"));

        var volumes = await client.GetFromJsonAsync<SwarmVolumeResponse[]>(
            $"/api/docker/volumes?swarmId={SwarmId}", JsonOptions);
        Assert.NotNull(volumes);
        var pgData = Assert.Single(volumes, v => v.Name == "pg-data");
        Assert.Null(pgData.AttachedServiceId);
        Assert.Equal("postgres", pgData.LastApplicationName);
        Assert.True(pgData.CanDeleteViaApi);

        // 8. Separate volume deletion removes the detached volume cleanly.
        using var deleteDetached = await client.DeleteAsync($"/api/docker/volumes/pg-backups?swarmId={SwarmId}");
        Assert.Equal(HttpStatusCode.NoContent, deleteDetached.StatusCode);
        Assert.False(engine.ManagerVolumes.ContainsKey("pg-backups"));
        Assert.True(engine.ManagerVolumes.ContainsKey("pg-data"));
    }

    [Fact]
    public async Task UnavailableOrMissingStorageNode_LeavesAppWaitingWithExplanation_AndReattachMovesToAnotherNode()
    {
        await using var engine = await VolumeMockDockerEngine.StartAsync();
        using var factory = new ApiFactory
        {
            DockerSocketPath = engine.SocketPath,
            CaddyAdminSocketPath = engine.SocketPath
        };
        using var client = factory.NewClient();
        await DockerApiTests.SignInAsync(client);

        using var import = await client.PostAsync("/api/docker/import", null);
        Assert.Equal(HttpStatusCode.NoContent, import.StatusCode);

        // Deploy pinned to worker-1.
        using var create = await client.PostAsJsonAsync($"/api/docker/service?swarmId={SwarmId}", new
        {
            name = "notes",
            kind = "web",
            image = $"{ImageRepo}@{DigestV1}",
            mode = new { replicated = new { replicas = 1 } },
            storageNodeId = "node-worker-1",
            volumes = new[]
            {
                new { volumeName = "notes-data", mountPath = "/data", readOnly = false }
            }
        });
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        var created = (await create.Content.ReadFromJsonAsync<CreateServiceResponse>(JsonOptions))!;

        // Simulate worker-1 going down and Swarm leaving the task pending.
        engine.SetNodeState("node-worker-1", readiness: "down", availability: "active");
        engine.SetServiceRunning(created.Id, running: 0, pendingError: "no suitable node (scheduling constraints not satisfied on 2 nodes)");

        var waitingDown = await client.GetFromJsonAsync<ServiceListItemResponse>(
            $"/api/docker/service/{created.Id}?swarmId={SwarmId}", JsonOptions);
        Assert.NotNull(waitingDown?.Storage);
        Assert.Equal("waiting", waitingDown.RolloutStatus);
        Assert.Equal("unavailable", waitingDown.Storage.StorageNodeStatus);
        Assert.Contains("worker-1", waitingDown.Storage.WaitingReason!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("down", waitingDown.Storage.WaitingReason!, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("worker-1", waitingDown.RolloutMessage!, StringComparison.OrdinalIgnoreCase);

        // Simulate worker-1 removed from Swarm completely.
        engine.RemoveNode("node-worker-1");
        var waitingMissing = await client.GetFromJsonAsync<ServiceListItemResponse>(
            $"/api/docker/service/{created.Id}?swarmId={SwarmId}", JsonOptions);
        Assert.Equal("waiting", waitingMissing!.RolloutStatus);
        Assert.Equal("missing", waitingMissing.Storage!.StorageNodeStatus);
        Assert.Equal("worker-1", waitingMissing.Storage.StorageNodeHostname);
        Assert.Contains("no longer present", waitingMissing.Storage.WaitingReason!, StringComparison.OrdinalIgnoreCase);

        // Reattach restored volume onto node-worker-2.
        using var reattach = await client.PutAsJsonAsync(
            $"/api/docker/service/{created.Id}/volumes?swarmId={SwarmId}&version={waitingMissing.Version}",
            new
            {
                storageNodeId = "node-worker-2",
                volumes = new[]
                {
                    new { volumeName = "notes-data", mountPath = "/data", readOnly = false },
                    new { volumeName = "notes-uploads", mountPath = "/uploads", readOnly = false }
                }
            });
        Assert.Equal(HttpStatusCode.OK, reattach.StatusCode);

        var updatedSpec = engine.GetServiceSpec(created.Id)!;
        Assert.Equal(["node.id==node-worker-2"], updatedSpec.TaskTemplate!.Placement!.Constraints!);
        Assert.Equal("stop-first", updatedSpec.UpdateConfig!.Order);
        Assert.Equal(2, updatedSpec.TaskTemplate.ContainerSpec!.Mounts!.Length);

        engine.SetServiceRunning(created.Id, running: 1, pendingError: null);
        var recovered = await client.GetFromJsonAsync<ServiceListItemResponse>(
            $"/api/docker/service/{created.Id}?swarmId={SwarmId}", JsonOptions);
        Assert.Equal("ready", recovered!.RolloutStatus);
        Assert.Equal("ready", recovered.Storage!.StorageNodeStatus);
        Assert.Equal("worker-2", recovered.Storage.StorageNodeHostname);
        Assert.Null(recovered.Storage.WaitingReason);
        Assert.Equal(2, recovered.Storage.Volumes.Length);

        // Detach all volumes (data preserved) -> worker-node volumes require forgetOnly=true to drop tracking record.
        using var detach = await client.PutAsJsonAsync(
            $"/api/docker/service/{created.Id}/volumes?swarmId={SwarmId}&version={recovered.Version}",
            new { storageNodeId = (string?)null, volumes = Array.Empty<object>() });
        Assert.Equal(HttpStatusCode.OK, detach.StatusCode);

        var detachedSpec = engine.GetServiceSpec(created.Id)!;
        Assert.Null(detachedSpec.TaskTemplate!.ContainerSpec!.Mounts);
        Assert.Null(detachedSpec.TaskTemplate.Placement?.Constraints);

        using var workerDeleteBlocked = await client.DeleteAsync($"/api/docker/volumes/notes-data?swarmId={SwarmId}");
        Assert.Equal(HttpStatusCode.Conflict, workerDeleteBlocked.StatusCode);
        var workerErr = await workerDeleteBlocked.Content.ReadAsStringAsync();
        Assert.Contains("docker volume rm notes-data", workerErr, StringComparison.Ordinal);

        using var forgetWorker = await client.DeleteAsync($"/api/docker/volumes/notes-data?swarmId={SwarmId}&forgetOnly=true");
        Assert.Equal(HttpStatusCode.NoContent, forgetWorker.StatusCode);
    }

    [Fact]
    public async Task CreateStandaloneVolume_ValidatesDuplicatesAndReservedNames()
    {
        await using var engine = await VolumeMockDockerEngine.StartAsync();
        using var factory = new ApiFactory
        {
            DockerSocketPath = engine.SocketPath,
            CaddyAdminSocketPath = engine.SocketPath
        };
        using var client = factory.NewClient();
        await DockerApiTests.SignInAsync(client);

        using var import = await client.PostAsync("/api/docker/import", null);
        Assert.Equal(HttpStatusCode.NoContent, import.StatusCode);

        using var reserved = await client.PostAsJsonAsync($"/api/docker/volumes?swarmId={SwarmId}", new
        {
            name = "unhost-caddy-data-test",
            storageNodeId = "node-mgr"
        });
        Assert.Equal(HttpStatusCode.BadRequest, reserved.StatusCode);

        using var created = await client.PostAsJsonAsync($"/api/docker/volumes?swarmId={SwarmId}", new
        {
            name = "shared-uploads",
            storageNodeId = "node-mgr"
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var vol = (await created.Content.ReadFromJsonAsync<SwarmVolumeResponse>(JsonOptions))!;
        Assert.Equal("shared-uploads", vol.Name);
        Assert.Equal("node-mgr", vol.StorageNodeId);
        Assert.True(vol.ExistsOnConnectedManager);
        Assert.True(vol.CanDeleteViaApi);

        using var duplicate = await client.PostAsJsonAsync($"/api/docker/volumes?swarmId={SwarmId}", new
        {
            name = "shared-uploads",
            storageNodeId = "node-mgr"
        });
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);

        // Platform identity/data volumes are excluded from listing and rejected for creation/deletion.
        engine.ManagerVolumes["unhost_unhost-data"] = new() { ["com.docker.compose.project"] = "unhost", ["com.docker.compose.volume"] = "unhost-data" };
        engine.ManagerVolumes["unhost-agent-eu1"] = new();
        var listed = await client.GetFromJsonAsync<SwarmVolumeResponse[]>($"/api/docker/volumes?swarmId={SwarmId}", JsonOptions);
        Assert.NotNull(listed);
        Assert.DoesNotContain(listed, v => v.Name == "unhost_unhost-data" || v.Name == "unhost-agent-eu1");

        using var badAgentVol = await client.PostAsJsonAsync($"/api/docker/volumes?swarmId={SwarmId}", new
        {
            name = "unhost-agent-eu1",
            storageNodeId = "node-mgr"
        });
        Assert.Equal(HttpStatusCode.BadRequest, badAgentVol.StatusCode);

        using var badDotDot = await client.PostAsJsonAsync($"/api/docker/volumes?swarmId={SwarmId}", new
        {
            name = "app..data",
            storageNodeId = "node-mgr"
        });
        Assert.Equal(HttpStatusCode.BadRequest, badDotDot.StatusCode);
    }

    [Fact]
    public async Task PlacementOnlyUpdate_RollbackPrevious_RetiringTask_AndManagerToWorkerMigration_PreserveInvariants()
    {
        await using var engine = await VolumeMockDockerEngine.StartAsync();
        using var factory = new ApiFactory
        {
            DockerSocketPath = engine.SocketPath,
            CaddyAdminSocketPath = engine.SocketPath
        };
        using var client = factory.NewClient();
        await DockerApiTests.SignInAsync(client);

        using var import = await client.PostAsync("/api/docker/import", null);
        Assert.Equal(HttpStatusCode.NoContent, import.StatusCode);

        // 1. Deploy app A pinned to manager with writable volume 'shared-data'.
        using var createA = await client.PostAsJsonAsync($"/api/docker/service?swarmId={SwarmId}", new
        {
            name = "app-a",
            kind = "worker",
            image = $"{ImageRepo}@{DigestV1}",
            mode = new { replicated = new { replicas = 1 } },
            storageNodeId = "node-mgr",
            volumes = new[] { new { volumeName = "shared-data", mountPath = "/data", readOnly = false } }
        });
        Assert.Equal(HttpStatusCode.OK, createA.StatusCode);
        var appA = (await createA.Content.ReadFromJsonAsync<CreateServiceResponse>(JsonOptions))!;

        // 2. Placement-only update clearing constraints must be rejected (cannot unpin volume-backed app).
        var inspectedA = await client.GetFromJsonAsync<ServiceListItemResponse>(
            $"/api/docker/service/{appA.Id}?swarmId={SwarmId}", JsonOptions);
        using var unpinAttempt = await client.PostAsJsonAsync(
            $"/api/docker/service/{appA.Id}/update?swarmId={SwarmId}&version={inspectedA!.Version}",
            new { taskTemplate = new { placement = new { constraints = Array.Empty<string>() } } });
        Assert.Equal(HttpStatusCode.BadRequest, unpinAttempt.StatusCode);

        // 3. Migrate 'shared-data' from manager to worker-1 (manager copy still exists on disk!), then detach.
        using var moveToWorker = await client.PutAsJsonAsync(
            $"/api/docker/service/{appA.Id}/volumes?swarmId={SwarmId}&version={inspectedA.Version}",
            new
            {
                storageNodeId = "node-worker-1",
                volumes = new[] { new { volumeName = "shared-data", mountPath = "/data", readOnly = false } }
            });
        Assert.Equal(HttpStatusCode.OK, moveToWorker.StatusCode);

        inspectedA = await client.GetFromJsonAsync<ServiceListItemResponse>(
            $"/api/docker/service/{appA.Id}?swarmId={SwarmId}", JsonOptions);
        using var detachA = await client.PutAsJsonAsync(
            $"/api/docker/service/{appA.Id}/volumes?swarmId={SwarmId}&version={inspectedA!.Version}",
            new { storageNodeId = (string?)null, volumes = Array.Empty<object>() });
        Assert.Equal(HttpStatusCode.OK, detachA.StatusCode);

        // Simulate a still-retiring old task of app-a holding 'shared-data' -> app-b must be blocked until it stops.
        engine.AddExtraTask(new
        {
            ID = "retiring-task-a",
            ServiceID = appA.Id,
            DesiredState = "shutdown",
            Slot = 1UL,
            Status = new { State = "running", Message = "stopping", Err = (string?)null },
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            Spec = new DockerServiceTaskTemplate
            {
                ContainerSpec = new DockerServiceContainerSpec
                {
                    Mounts = [new DockerMount { Type = "volume", Source = "shared-data", Target = "/data", ReadOnly = false }]
                }
            }
        });
        using var blockedByRetiring = await client.PostAsJsonAsync($"/api/docker/service?swarmId={SwarmId}", new
        {
            name = "app-b",
            kind = "worker",
            image = $"{ImageRepo}@{DigestV1}",
            mode = new { replicated = new { replicas = 1 } },
            storageNodeId = "node-worker-1",
            volumes = new[] { new { volumeName = "shared-data", mountPath = "/data", readOnly = false } }
        });
        Assert.Equal(HttpStatusCode.Conflict, blockedByRetiring.StatusCode);

        // Listing and deleting/forgetting must also treat a volume held by a retiring task as attached.
        var retiringList = await client.GetFromJsonAsync<SwarmVolumeResponse[]>($"/api/docker/volumes?swarmId={SwarmId}", JsonOptions);
        var retiringVol = Assert.Single(retiringList!, v => v.Name == "shared-data");
        Assert.Equal(appA.Id, retiringVol.AttachedServiceId);
        Assert.False(retiringVol.CanDeleteViaApi);
        using var deleteWhileRetiring = await client.DeleteAsync($"/api/docker/volumes/shared-data?swarmId={SwarmId}&forgetOnly=true");
        Assert.Equal(HttpStatusCode.Conflict, deleteWhileRetiring.StatusCode);
        engine.ClearExtraTasks();

        // Simulate active updating rollout where app-a's PreviousSpec still holds 'shared-data' -> app-b, listing, and deletion must treat it as reserved.
        engine.SetUpdateState(appA.Id, "updating");
        var prevSpecList = await client.GetFromJsonAsync<SwarmVolumeResponse[]>($"/api/docker/volumes?swarmId={SwarmId}", JsonOptions);
        var prevSpecVol = Assert.Single(prevSpecList!, v => v.Name == "shared-data");
        Assert.Equal(appA.Id, prevSpecVol.AttachedServiceId);
        Assert.False(prevSpecVol.CanDeleteViaApi);
        using var deleteWhileUpdating = await client.DeleteAsync($"/api/docker/volumes/shared-data?swarmId={SwarmId}&forgetOnly=true");
        Assert.Equal(HttpStatusCode.Conflict, deleteWhileUpdating.StatusCode);
        using var blockedByPreviousSpec = await client.PostAsJsonAsync($"/api/docker/service?swarmId={SwarmId}", new
        {
            name = "app-b",
            kind = "worker",
            image = $"{ImageRepo}@{DigestV1}",
            mode = new { replicated = new { replicas = 1 } },
            storageNodeId = "node-worker-1",
            volumes = new[] { new { volumeName = "shared-data", mountPath = "/data", readOnly = false } }
        });
        Assert.Equal(HttpStatusCode.Conflict, blockedByPreviousSpec.StatusCode);
        engine.SetUpdateState(appA.Id, "completed");

        // Now app-b claims 'shared-data'; rolling back app-a via rollback=previous must preserve app-a's detached live storage (no dual writer!).
        using var createB = await client.PostAsJsonAsync($"/api/docker/service?swarmId={SwarmId}", new
        {
            name = "app-b",
            kind = "worker",
            image = $"{ImageRepo}@{DigestV1}",
            mode = new { replicated = new { replicas = 1 } },
            storageNodeId = "node-worker-1",
            volumes = new[] { new { volumeName = "shared-data", mountPath = "/data", readOnly = false } }
        });
        Assert.Equal(HttpStatusCode.OK, createB.StatusCode);
        var appB = (await createB.Content.ReadFromJsonAsync<CreateServiceResponse>(JsonOptions))!;

        inspectedA = await client.GetFromJsonAsync<ServiceListItemResponse>(
            $"/api/docker/service/{appA.Id}?swarmId={SwarmId}", JsonOptions);
        using var rollbackA = await client.PostAsJsonAsync(
            $"/api/docker/service/{appA.Id}/update?swarmId={SwarmId}&version={inspectedA!.Version}&rollback=previous",
            new { });
        Assert.Equal(HttpStatusCode.OK, rollbackA.StatusCode);
        Assert.Null(engine.GetServiceSpec(appA.Id)!.TaskTemplate!.ContainerSpec!.Mounts);

        // Remove app-b: 'shared-data' is tracked on worker-1 while stale copy still exists on manager.
        // ListVolumesAsync MUST report CanDeleteViaApi=false so UI offers 'Forget record' instead of failing DELETE.
        using var removeB = await client.DeleteAsync($"/api/docker/service/{appB.Id}?swarmId={SwarmId}");
        Assert.Equal(HttpStatusCode.NoContent, removeB.StatusCode);

        var vols = await client.GetFromJsonAsync<SwarmVolumeResponse[]>($"/api/docker/volumes?swarmId={SwarmId}", JsonOptions);
        var migrated = Assert.Single(vols!, v => v.Name == "shared-data");
        Assert.Equal("node-worker-1", migrated.StorageNodeId);
        Assert.True(migrated.ExistsOnConnectedManager);
        Assert.False(migrated.CanDeleteViaApi);

        // Forgetting the worker tracking record reveals the stale manager copy as deletable via API.
        using var forgetWorker = await client.DeleteAsync($"/api/docker/volumes/shared-data?swarmId={SwarmId}&forgetOnly=true");
        Assert.Equal(HttpStatusCode.NoContent, forgetWorker.StatusCode);

        var volsAfterForget = await client.GetFromJsonAsync<SwarmVolumeResponse[]>($"/api/docker/volumes?swarmId={SwarmId}", JsonOptions);
        var managerCopy = Assert.Single(volsAfterForget!, v => v.Name == "shared-data");
        Assert.True(managerCopy.CanDeleteViaApi);

        using var deleteManagerCopy = await client.DeleteAsync($"/api/docker/volumes/shared-data?swarmId={SwarmId}");
        Assert.Equal(HttpStatusCode.NoContent, deleteManagerCopy.StatusCode);
    }

    [Fact]
    public async Task AgentCommandHandler_ProxiesVolumeEndpoints_AndRejectsDotDotPaths()
    {
        await using var engine = await VolumeMockDockerEngine.StartAsync();
        using var docker = new Unhost.Docker.DockerService(engine.SocketPath);
        using var caddy = new Unhost.Caddy.CaddyService("http://localhost:2019");
        var handler = new AgentCommandHandler(docker, caddy);

        var createReply = await handler.HandleAsync(new AgentApp::Unhost.Agent.V1.ControlMessage
        {
            RequestId = "req-1",
            HttpProxy = new AgentApp::Unhost.Agent.V1.HttpProxyRequest
            {
                Target = "docker",
                Method = "POST",
                PathAndQuery = "/v1.47/volumes/create",
                ContentType = "application/json",
                Body = Google.Protobuf.ByteString.CopyFromUtf8("""{"Name":"remote-vol","Labels":{"unhost.volume.managed":"true"}}""")
            }
        }, CancellationToken.None);
        Assert.Equal(AgentApp::Unhost.Agent.V1.AgentMessage.PayloadOneofCase.HttpProxy, createReply.PayloadCase);
        Assert.Equal(201, createReply.HttpProxy.StatusCode);

        var listReply = await handler.HandleAsync(new AgentApp::Unhost.Agent.V1.ControlMessage
        {
            RequestId = "req-2",
            HttpProxy = new AgentApp::Unhost.Agent.V1.HttpProxyRequest
            {
                Target = "docker",
                Method = "GET",
                PathAndQuery = "/v1.47/volumes"
            }
        }, CancellationToken.None);
        Assert.Equal(200, listReply.HttpProxy.StatusCode);
        Assert.Contains("remote-vol", listReply.HttpProxy.Body.ToStringUtf8(), StringComparison.Ordinal);

        var deleteReply = await handler.HandleAsync(new AgentApp::Unhost.Agent.V1.ControlMessage
        {
            RequestId = "req-3",
            HttpProxy = new AgentApp::Unhost.Agent.V1.HttpProxyRequest
            {
                Target = "docker",
                Method = "DELETE",
                PathAndQuery = "/v1.47/volumes/remote-vol"
            }
        }, CancellationToken.None);
        Assert.Equal(204, deleteReply.HttpProxy.StatusCode);

        var dotDotReply = await handler.HandleAsync(new AgentApp::Unhost.Agent.V1.ControlMessage
        {
            RequestId = "req-4",
            HttpProxy = new AgentApp::Unhost.Agent.V1.HttpProxyRequest
            {
                Target = "docker",
                Method = "GET",
                PathAndQuery = "/v1.47/volumes/app..data"
            }
        }, CancellationToken.None);
        Assert.Equal(AgentApp::Unhost.Agent.V1.AgentMessage.PayloadOneofCase.Error, dotDotReply.PayloadCase);
        Assert.Equal(400, dotDotReply.Error.StatusCode);
    }

    [Fact]
    public async Task GitBuildDeploy_ValidatesInitialVolumeReplicaAndStorageNodeRules()
    {
        await using var engine = await VolumeMockDockerEngine.StartAsync();
        using var factory = new ApiFactory
        {
            DockerSocketPath = engine.SocketPath,
            CaddyAdminSocketPath = engine.SocketPath
        };
        using var client = factory.NewClient();
        await DockerApiTests.SignInAsync(client);

        using var import = await client.PostAsync("/api/docker/import", null);
        Assert.Equal(HttpStatusCode.NoContent, import.StatusCode);

        // Writable volume with replicas=2 on Git deploy must fail synchronously with 400.
        using var badGitReplicas = await client.PostAsJsonAsync($"/api/docker/git-builds/deploy?swarmId={SwarmId}", new
        {
            name = "git-stateful",
            kind = "web",
            replicas = 2,
            repositoryUrl = "https://github.com/example/app.git",
            gitRef = "main",
            targetRepository = "ghcr.io/example/git-stateful",
            storageNodeId = "node-mgr",
            volumes = new[] { new { volumeName = "git-data", mountPath = "/data", readOnly = false } }
        });
        Assert.Equal(HttpStatusCode.BadRequest, badGitReplicas.StatusCode);

        // Volumes without storageNodeId on Git deploy must fail synchronously with 400.
        using var missingNode = await client.PostAsJsonAsync($"/api/docker/git-builds/deploy?swarmId={SwarmId}", new
        {
            name = "git-stateful",
            kind = "web",
            replicas = 1,
            repositoryUrl = "https://github.com/example/app.git",
            gitRef = "main",
            targetRepository = "ghcr.io/example/git-stateful",
            volumes = new[] { new { volumeName = "git-data", mountPath = "/data", readOnly = false } }
        });
        Assert.Equal(HttpStatusCode.BadRequest, missingNode.StatusCode);
    }

    [Fact]
    public async Task VolumeOptionsPreservedOnCreateAndEdit_AndNativeRollbackReconcilesTrackedStorageNode()
    {
        await using var engine = await VolumeMockDockerEngine.StartAsync();
        using var factory = new ApiFactory
        {
            DockerSocketPath = engine.SocketPath,
            CaddyAdminSocketPath = engine.SocketPath
        };
        using var client = factory.NewClient();
        await DockerApiTests.SignInAsync(client);

        using var import = await client.PostAsync("/api/docker/import", null);
        Assert.Equal(HttpStatusCode.NoContent, import.StatusCode);

        // 1. Create with raw named-volume mount containing VolumeOptions (Subpath + NoCopy).
        using var create = await client.PostAsJsonAsync($"/api/docker/service?swarmId={SwarmId}", new
        {
            name = "subpath-app",
            kind = "worker",
            image = $"{ImageRepo}@{DigestV1}",
            mode = new { replicated = new { replicas = 1 } },
            taskTemplate = new
            {
                placement = new { constraints = new[] { "node.id==node-mgr" } },
                containerSpec = new
                {
                    mounts = new[]
                    {
                        new
                        {
                            type = "volume",
                            source = "subpath-vol",
                            target = "/data",
                            readOnly = false,
                            volumeOptions = new { noCopy = true, subpath = "app-subdir" }
                        }
                    }
                }
            }
        });
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        var created = (await create.Content.ReadFromJsonAsync<CreateServiceResponse>(JsonOptions))!;

        var createdMount = Assert.Single(engine.GetServiceSpec(created.Id)!.TaskTemplate!.ContainerSpec!.Mounts!);
        Assert.Equal("app-subdir", createdMount.VolumeOptions?.Subpath);
        Assert.True(createdMount.VolumeOptions?.NoCopy);

        // 2. Edit storage to relocate onto node-worker-1 and add a second volume: Subpath + NoCopy must remain intact.
        var inspected = await client.GetFromJsonAsync<ServiceListItemResponse>(
            $"/api/docker/service/{created.Id}?swarmId={SwarmId}", JsonOptions);
        using var relocate = await client.PutAsJsonAsync(
            $"/api/docker/service/{created.Id}/volumes?swarmId={SwarmId}&version={inspected!.Version}",
            new
            {
                storageNodeId = "node-worker-1",
                volumes = new[]
                {
                    new { volumeName = "subpath-vol", mountPath = "/data", readOnly = false },
                    new { volumeName = "extra-vol", mountPath = "/extra", readOnly = false }
                }
            });
        Assert.Equal(HttpStatusCode.OK, relocate.StatusCode);

        var retainedMount = Assert.Single(
            engine.GetServiceSpec(created.Id)!.TaskTemplate!.ContainerSpec!.Mounts!,
            m => m.Source == "subpath-vol");
        Assert.Equal("app-subdir", retainedMount.VolumeOptions?.Subpath);
        Assert.True(retainedMount.VolumeOptions?.NoCopy);

        // 3. Simulate Docker Swarm native rollback reverting the service spec back to node-mgr.
        //    Also include a newer failed task with the aborted node-worker-1 spec to verify task matching
        //    distinguishes storage configurations when confirming rollback convergence.
        var failedWorkerSpec = engine.GetServiceSpec(created.Id)!.TaskTemplate;
        engine.SimulateNativeRollbackToPreviousSpec(created.Id);
        engine.AddExtraTask(new
        {
            ID = "task-failed-worker-relocation",
            ServiceID = created.Id,
            DesiredState = "shutdown",
            Slot = 1UL,
            Status = new
            {
                State = "failed",
                Message = "failed",
                Err = "task: non-zero exit (1)"
            },
            CreatedAt = DateTimeOffset.UtcNow.AddSeconds(5),
            UpdatedAt = DateTimeOffset.UtcNow.AddSeconds(5),
            Spec = failedWorkerSpec
        }, created.Id);

        var versionBeforeReconcile = engine.GetServiceVersion(created.Id);
        using (var scope = factory.Services.CreateScope())
        {
            var swarmApps = scope.ServiceProvider.GetRequiredService<Unhost.Application.SwarmApplications>();
            await swarmApps.ReconcileDeploymentsAsync(
                Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance,
                CancellationToken.None,
                SwarmId);
        }

        // The deployment monitor must recognize Swarm's native rollback for storage-only updates immediately,
        // reconcile tracked storage back to node-mgr, and NOT dispatch a redundant recovery restart.
        Assert.Equal(versionBeforeReconcile, engine.GetServiceVersion(created.Id));
        var history = await client.GetFromJsonAsync<ApplicationDeploymentHistoryResponse>(
            $"/api/docker/service/{created.Id}/deployments?swarmId={SwarmId}", JsonOptions);
        var volUpdateDeployment = Assert.Single(history!.Deployments, d => d.Trigger == "volume_update");
        Assert.Equal("failed", volUpdateDeployment.Status);
        Assert.Equal("succeeded", volUpdateDeployment.RecoveryStatus);
        Assert.Equal(1, volUpdateDeployment.RecoveryTargetConfigVersion);

        var liveVolumes = await client.GetFromJsonAsync<SwarmVolumeResponse[]>(
            $"/api/docker/volumes?swarmId={SwarmId}", JsonOptions);
        var liveReconciled = Assert.Single(liveVolumes!, v => v.Name == "subpath-vol");
        Assert.Equal("node-mgr", liveReconciled.StorageNodeId);
        Assert.Equal("manager-1", liveReconciled.StorageNodeHostname);

        engine.ClearExtraTasks();

        // Removing the app keeps tracking on node-mgr so detached deletion works via API.
        using var remove = await client.DeleteAsync($"/api/docker/service/{created.Id}?swarmId={SwarmId}");
        Assert.Equal(HttpStatusCode.NoContent, remove.StatusCode);

        var volumes = await client.GetFromJsonAsync<SwarmVolumeResponse[]>(
            $"/api/docker/volumes?swarmId={SwarmId}", JsonOptions);
        var reconciledVol = Assert.Single(volumes!, v => v.Name == "subpath-vol");
        Assert.Equal("node-mgr", reconciledVol.StorageNodeId);
        Assert.Equal("manager-1", reconciledVol.StorageNodeHostname);
        Assert.True(reconciledVol.CanDeleteViaApi);

        using var deleteVol = await client.DeleteAsync($"/api/docker/volumes/subpath-vol?swarmId={SwarmId}");
        Assert.Equal(HttpStatusCode.NoContent, deleteVol.StatusCode);
    }

    [Fact]
    public async Task CustomDriverPrecreateSkipped_NonVolumeMountsRestoredOnRollback_AndHostnameConstraintRejectedOnAttach()
    {
        await using var engine = await VolumeMockDockerEngine.StartAsync();
        using var factory = new ApiFactory
        {
            DockerSocketPath = engine.SocketPath,
            CaddyAdminSocketPath = engine.SocketPath
        };
        using var client = factory.NewClient();
        await DockerApiTests.SignInAsync(client);

        using var import = await client.PostAsync("/api/docker/import", null);
        Assert.Equal(HttpStatusCode.NoContent, import.StatusCode);

        // 1. Raw mount with custom DriverConfig must NOT be precreated with default local options on manager.
        using var createCustomDriver = await client.PostAsJsonAsync($"/api/docker/service?swarmId={SwarmId}", new
        {
            name = "nfs-app",
            kind = "worker",
            image = $"{ImageRepo}@{DigestV1}",
            mode = new { replicated = new { replicas = 1 } },
            taskTemplate = new
            {
                placement = new { constraints = new[] { "node.id==node-mgr" } },
                containerSpec = new
                {
                    mounts = new[]
                    {
                        new
                        {
                            type = "volume",
                            source = "custom-driver-vol",
                            target = "/data",
                            readOnly = false,
                            volumeOptions = new
                            {
                                driverConfig = new
                                {
                                    name = "local",
                                    options = new Dictionary<string, string> { ["type"] = "nfs" }
                                }
                            }
                        }
                    }
                }
            }
        });
        Assert.Equal(HttpStatusCode.OK, createCustomDriver.StatusCode);
        Assert.False(engine.ManagerVolumes.ContainsKey("custom-driver-vol"));

        // 2. Non-volume mounts (e.g. tmpfs) changed in an update are restored on rollback=previous.
        using var createTmpfs = await client.PostAsJsonAsync($"/api/docker/service?swarmId={SwarmId}", new
        {
            name = "tmpfs-app",
            kind = "worker",
            image = $"{ImageRepo}@{DigestV1}",
            mode = new { replicated = new { replicas = 1 } },
            taskTemplate = new
            {
                containerSpec = new
                {
                    mounts = new[] { new { type = "tmpfs", target = "/cache-v1" } }
                }
            }
        });
        Assert.Equal(HttpStatusCode.OK, createTmpfs.StatusCode);
        var tmpfsApp = (await createTmpfs.Content.ReadFromJsonAsync<CreateServiceResponse>(JsonOptions))!;
        var inspectedTmpfs = await client.GetFromJsonAsync<ServiceListItemResponse>(
            $"/api/docker/service/{tmpfsApp.Id}?swarmId={SwarmId}", JsonOptions);
        using var updateTmpfs = await client.PostAsJsonAsync(
            $"/api/docker/service/{tmpfsApp.Id}/update?swarmId={SwarmId}&version={inspectedTmpfs!.Version}",
            new
            {
                taskTemplate = new
                {
                    containerSpec = new
                    {
                        mounts = new[] { new { type = "tmpfs", target = "/cache-v2" } }
                    }
                }
            });
        Assert.Equal(HttpStatusCode.OK, updateTmpfs.StatusCode);
        inspectedTmpfs = await client.GetFromJsonAsync<ServiceListItemResponse>(
            $"/api/docker/service/{tmpfsApp.Id}?swarmId={SwarmId}", JsonOptions);
        using var rollbackTmpfs = await client.PostAsJsonAsync(
            $"/api/docker/service/{tmpfsApp.Id}/update?swarmId={SwarmId}&version={inspectedTmpfs!.Version}&rollback=previous",
            new { });
        Assert.Equal(HttpStatusCode.OK, rollbackTmpfs.StatusCode);
        var restoredTmpfs = Assert.Single(engine.GetServiceSpec(tmpfsApp.Id)!.TaskTemplate!.ContainerSpec!.Mounts!);
        Assert.Equal("/cache-v1", restoredTmpfs.Target);

        // 2b. Replacing a tmpfs mount with a named volume at the same target (/cache-v1) must not collide on rollback=previous.
        inspectedTmpfs = await client.GetFromJsonAsync<ServiceListItemResponse>(
            $"/api/docker/service/{tmpfsApp.Id}?swarmId={SwarmId}", JsonOptions);
        using var replaceWithNamedVol = await client.PostAsJsonAsync(
            $"/api/docker/service/{tmpfsApp.Id}/update?swarmId={SwarmId}&version={inspectedTmpfs!.Version}",
            new
            {
                taskTemplate = new
                {
                    placement = new { constraints = new[] { "node.id==node-mgr" } },
                    containerSpec = new
                    {
                        mounts = new[] { new { type = "volume", source = "cache-vol", target = "/cache-v1", readOnly = false } }
                    }
                }
            });
        Assert.Equal(HttpStatusCode.OK, replaceWithNamedVol.StatusCode);

        inspectedTmpfs = await client.GetFromJsonAsync<ServiceListItemResponse>(
            $"/api/docker/service/{tmpfsApp.Id}?swarmId={SwarmId}", JsonOptions);
        using var rollbackCollision = await client.PostAsJsonAsync(
            $"/api/docker/service/{tmpfsApp.Id}/update?swarmId={SwarmId}&version={inspectedTmpfs!.Version}&rollback=previous",
            new { });
        Assert.Equal(HttpStatusCode.OK, rollbackCollision.StatusCode);
        var dedupedMount = Assert.Single(engine.GetServiceSpec(tmpfsApp.Id)!.TaskTemplate!.ContainerSpec!.Mounts!);
        Assert.Equal("volume", dedupedMount.Type);
        Assert.Equal("cache-vol", dedupedMount.Source);
        Assert.Equal("/cache-v1", dedupedMount.Target);

        // 3. Attaching storage to an app that has a node.hostname constraint must be rejected with 400.
        using var createHostPinned = await client.PostAsJsonAsync($"/api/docker/service?swarmId={SwarmId}", new
        {
            name = "host-pinned",
            kind = "worker",
            image = $"{ImageRepo}@{DigestV1}",
            mode = new { replicated = new { replicas = 1 } },
            taskTemplate = new
            {
                placement = new { constraints = new[] { "node.hostname==old-host" } }
            }
        });
        Assert.Equal(HttpStatusCode.OK, createHostPinned.StatusCode);
        var hostPinned = (await createHostPinned.Content.ReadFromJsonAsync<CreateServiceResponse>(JsonOptions))!;
        var inspectedHost = await client.GetFromJsonAsync<ServiceListItemResponse>(
            $"/api/docker/service/{hostPinned.Id}?swarmId={SwarmId}", JsonOptions);
        using var attachConflict = await client.PutAsJsonAsync(
            $"/api/docker/service/{hostPinned.Id}/volumes?swarmId={SwarmId}&version={inspectedHost!.Version}",
            new
            {
                storageNodeId = "node-worker-1",
                volumes = new[] { new { volumeName = "host-vol", mountPath = "/data", readOnly = false } }
            });
        Assert.Equal(HttpStatusCode.BadRequest, attachConflict.StatusCode);

        // 4. Generic update replacing node.hostname==old-host with node.id==node-worker-1 + named volume,
        //    followed by rollback=previous, must NOT reintroduce conflicting node.hostname==old-host.
        using var replacePlacementAndMount = await client.PostAsJsonAsync(
            $"/api/docker/service/{hostPinned.Id}/update?swarmId={SwarmId}&version={inspectedHost.Version}",
            new
            {
                taskTemplate = new
                {
                    placement = new { constraints = new[] { "node.id==node-worker-1" } },
                    containerSpec = new
                    {
                        mounts = new[] { new { type = "volume", source = "host-vol", target = "/data", readOnly = false } }
                    }
                }
            });
        Assert.Equal(HttpStatusCode.OK, replacePlacementAndMount.StatusCode);

        inspectedHost = await client.GetFromJsonAsync<ServiceListItemResponse>(
            $"/api/docker/service/{hostPinned.Id}?swarmId={SwarmId}", JsonOptions);
        using var rollbackHostPinned = await client.PostAsJsonAsync(
            $"/api/docker/service/{hostPinned.Id}/update?swarmId={SwarmId}&version={inspectedHost!.Version}&rollback=previous",
            new { });
        Assert.Equal(HttpStatusCode.OK, rollbackHostPinned.StatusCode);
        var rolledBackConstraints = engine.GetServiceSpec(hostPinned.Id)!.TaskTemplate!.Placement!.Constraints!;
        Assert.Equal(["node.id==node-worker-1"], rolledBackConstraints);
    }

    private sealed class VolumeMockDockerEngine : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly Lock _lock = new();
        private readonly Dictionary<string, ServiceRecord> _services = new(StringComparer.Ordinal);
        private readonly List<NodeRecord> _nodes =
        [
            new("node-mgr", "manager-1", "manager", "ready", "active", "10.0.0.1:2377"),
            new("node-worker-1", "worker-1", "worker", "ready", "active", null),
            new("node-worker-2", "worker-2", "worker", "ready", "active", null)
        ];
        private readonly List<(string? ServiceId, object Task)> _extraTasks = [];
        private int _nextServiceNum = 1;
        private bool _ingressNetworkExists;
        private JsonElement? _caddySpec;

        public string SocketPath { get; }
        public Dictionary<string, Dictionary<string, string>> ManagerVolumes { get; } = new(StringComparer.Ordinal);

        private sealed class ServiceRecord
        {
            public required string Id { get; init; }
            public ulong Version { get; set; } = 1;
            public required DockerServiceSpec Spec { get; set; }
            public DockerServiceSpec? PreviousSpec { get; set; }
            public string? UpdateState { get; set; }
            public ulong RunningTasks { get; set; } = 1;
            public string? PendingError { get; set; }
        }

        private sealed class NodeRecord(
            string id, string hostname, string role, string readiness, string availability, string? managerAddr)
        {
            public string Id { get; } = id;
            public string Hostname { get; } = hostname;
            public string Role { get; } = role;
            public string Readiness { get; set; } = readiness;
            public string Availability { get; set; } = availability;
            public string? ManagerAddr { get; } = managerAddr;
        }

        private VolumeMockDockerEngine(WebApplication app, string socketPath)
        {
            _app = app;
            SocketPath = socketPath;
        }

        public DockerServiceSpec? GetServiceSpec(string id)
        {
            lock (_lock)
                return _services.TryGetValue(id, out var rec) ? rec.Spec : null;
        }

        public ulong GetServiceVersion(string id)
        {
            lock (_lock)
                return _services[id].Version;
        }

        public void SetNodeState(string nodeId, string readiness, string availability)
        {
            lock (_lock)
            {
                var node = _nodes.Single(n => n.Id == nodeId);
                node.Readiness = readiness;
                node.Availability = availability;
            }
        }

        public void RemoveNode(string nodeId)
        {
            lock (_lock)
                _nodes.RemoveAll(n => n.Id == nodeId);
        }

        public void SetServiceRunning(string serviceId, ulong running, string? pendingError)
        {
            lock (_lock)
            {
                var svc = _services[serviceId];
                svc.RunningTasks = running;
                svc.PendingError = pendingError;
            }
        }

        public void SetUpdateState(string serviceId, string? updateState)
        {
            lock (_lock) _services[serviceId].UpdateState = updateState;
        }

        public void SimulateNativeRollbackToPreviousSpec(string serviceId)
        {
            lock (_lock)
            {
                var svc = _services[serviceId];
                if (svc.PreviousSpec is null)
                    throw new InvalidOperationException("No PreviousSpec available to roll back.");
                var failed = svc.Spec;
                svc.Spec = svc.PreviousSpec;
                svc.PreviousSpec = failed;
                svc.Version++;
                svc.UpdateState = "rollback_completed";
            }
        }

        public void AddExtraTask(object task, string? serviceId = null)
        {
            lock (_lock) _extraTasks.Add((serviceId, task));
        }

        public void ClearExtraTasks()
        {
            lock (_lock) _extraTasks.Clear();
        }

        public static async Task<VolumeMockDockerEngine> StartAsync()
        {
            var socketPath = Path.Combine(Path.GetTempPath(), $"unhost-vol-{Guid.NewGuid():N}.sock");
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.ConfigureKestrel(options => options.ListenUnixSocket(socketPath));
            builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.PropertyNamingPolicy = null);
            var app = builder.Build();
            var engine = new VolumeMockDockerEngine(app, socketPath);

            app.MapGet("/config", (HttpResponse response) =>
            {
                response.Headers.ETag = "\"/config/1\"";
                return Results.Json(new
                {
                    apps = new { http = new { servers = new { unhost = new { listen = new[] { ":443" }, routes = Array.Empty<object>() } } } }
                });
            });
            app.MapGet("/version", () => new { Version = "29.10.0", ApiVersion = "1.47", MinAPIVersion = "1.42" });

            var api = app.MapGroup("/v1.47");
            api.MapGet("/info", () => new
            {
                ServerVersion = "29.10.0",
                Swarm = new { LocalNodeState = "active", ControlAvailable = true, NodeID = "node-mgr" }
            });
            api.MapGet("/swarm", () => new
            {
                ID = SwarmId,
                JoinTokens = new { Worker = "SWMTKN-1-test-worker", Manager = "SWMTKN-1-test-manager" }
            });
            api.MapGet("/nodes", () =>
            {
                lock (engine._lock)
                {
                    return Results.Json(engine._nodes.Select(n => new
                    {
                        ID = n.Id,
                        Description = new { Hostname = n.Hostname },
                        Spec = new { Role = n.Role, Availability = n.Availability },
                        Status = new { State = n.Readiness },
                        ManagerStatus = n.ManagerAddr is null ? null : new { Addr = n.ManagerAddr }
                    }).ToArray());
                }
            });
            api.MapGet("/networks/unhost-ingress", () =>
            {
                lock (engine._lock)
                {
                    return engine._ingressNetworkExists
                        ? Results.Json(new
                        {
                            Id = "ingress-net", Name = "unhost-ingress", Driver = "overlay", Scope = "swarm",
                            Labels = new Dictionary<string, string> { ["unhost.ingress.swarm"] = SwarmId }
                        })
                        : Results.NotFound();
                }
            });
            api.MapPost("/networks/create", () =>
            {
                lock (engine._lock) engine._ingressNetworkExists = true;
                return Results.Json(new { Id = "ingress-net" }, statusCode: 201);
            });
            api.MapGet("/volumes", () =>
            {
                lock (engine._lock)
                {
                    return Results.Json(new
                    {
                        Volumes = engine.ManagerVolumes.Select(kv => new
                        {
                            Name = kv.Key,
                            Driver = "local",
                            Labels = kv.Value,
                            Scope = "local"
                        }).ToArray()
                    });
                }
            });
            api.MapGet("/volumes/{name}", (string name) =>
            {
                lock (engine._lock)
                {
                    return engine.ManagerVolumes.TryGetValue(name, out var labels)
                        ? Results.Json(new { Name = name, Driver = "local", Labels = labels, Scope = "local" })
                        : Results.NotFound();
                }
            });
            api.MapPost("/volumes/create", async (HttpRequest req) =>
            {
                using var doc = await JsonDocument.ParseAsync(req.Body);
                var name = doc.RootElement.GetProperty("Name").GetString()!;
                var labels = doc.RootElement.TryGetProperty("Labels", out var l) && l.ValueKind == JsonValueKind.Object
                    ? l.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString() ?? "")
                    : new Dictionary<string, string>();
                lock (engine._lock) engine.ManagerVolumes[name] = labels;
                return Results.Json(new { Name = name, Driver = "local", Labels = labels, Scope = "local" }, statusCode: 201);
            });
            api.MapDelete("/volumes/{name}", (string name) =>
            {
                lock (engine._lock)
                {
                    return engine.ManagerVolumes.Remove(name)
                        ? Results.NoContent()
                        : Results.NotFound();
                }
            });
            api.MapGet("/distribution/{**path}", () => Results.Json(new
            {
                Descriptor = new { digest = DigestV1, mediaType = "application/vnd.oci.image.index.v1+json", size = 512 },
                Platforms = new[] { new { architecture = "amd64", os = "linux" } }
            }));
            api.MapGet("/services", (string? filters) =>
            {
                lock (engine._lock)
                {
                    string? nameFilter = null;
                    if (!string.IsNullOrWhiteSpace(filters))
                    {
                        using var f = JsonDocument.Parse(filters);
                        if (f.RootElement.TryGetProperty("name", out var names) && names.GetArrayLength() > 0)
                            nameFilter = names[0].GetString();
                    }

                    var list = new List<object>();
                    if (engine._caddySpec is { } caddy && (nameFilter is null || nameFilter == "unhost-caddy"))
                    {
                        list.Add(new
                        {
                            ID = "ingress-svc",
                            Version = new { Index = 1UL },
                            Spec = caddy,
                            ServiceStatus = new { RunningTasks = 1UL, DesiredTasks = 1UL }
                        });
                    }
                    foreach (var svc in engine._services.Values)
                    {
                        if (nameFilter is not null && svc.Spec.Name != nameFilter)
                            continue;
                        list.Add(engine.SerializeService(svc));
                    }
                    return Results.Json(list.ToArray());
                }
            });
            api.MapGet("/services/{id}", (string id) =>
            {
                lock (engine._lock)
                {
                    if ((id == "ingress-svc" || id == "unhost-caddy") && engine._caddySpec is { } caddy)
                    {
                        return Results.Json(new
                        {
                            ID = "ingress-svc",
                            Version = new { Index = 1UL },
                            Spec = caddy,
                            ServiceStatus = new { RunningTasks = 1UL, DesiredTasks = 1UL }
                        });
                    }
                    if (engine._services.TryGetValue(id, out var svc))
                        return Results.Json(engine.SerializeService(svc));
                    return Results.NotFound();
                }
            });
            api.MapPost("/services/create", async (HttpRequest req) =>
            {
                using var doc = await JsonDocument.ParseAsync(req.Body);
                var raw = doc.RootElement.GetRawText();
                var name = doc.RootElement.GetProperty("Name").GetString()!;
                lock (engine._lock)
                {
                    if (name == "unhost-caddy")
                    {
                        engine._caddySpec = doc.RootElement.Clone();
                        return Results.Json(new { ID = "ingress-svc" }, statusCode: 201);
                    }
                    var spec = JsonSerializer.Deserialize<DockerServiceSpec>(raw)!;
                    var id = $"svc-{engine._nextServiceNum++}";
                    var desired = spec.Mode?.Replicated?.Replicas ?? 1;
                    engine._services[id] = new ServiceRecord
                    {
                        Id = id,
                        Spec = spec,
                        Version = 1,
                        RunningTasks = desired
                    };
                    return Results.Json(new { ID = id }, statusCode: 201);
                }
            });
            api.MapPost("/services/{id}/update", async (string id, ulong version, HttpRequest req) =>
            {
                using var doc = await JsonDocument.ParseAsync(req.Body);
                var spec = JsonSerializer.Deserialize<DockerServiceSpec>(doc.RootElement.GetRawText())!;
                lock (engine._lock)
                {
                    if (!engine._services.TryGetValue(id, out var svc))
                        return Results.NotFound();
                    if (svc.Version != version)
                        return Results.Conflict(new { message = "rpc error: code = Unknown desc = update out of sequence" });
                    svc.PreviousSpec = svc.Spec;
                    svc.Spec = spec;
                    svc.Version++;
                    svc.RunningTasks = spec.Mode?.Replicated?.Replicas ?? 1;
                    return Results.Json(new { Warnings = (string[]?)null });
                }
            });
            api.MapDelete("/services/{id}", (string id) =>
            {
                lock (engine._lock)
                {
                    return engine._services.Remove(id) ? Results.Ok() : Results.NotFound();
                }
            });
            api.MapGet("/tasks", (string? filters) =>
            {
                lock (engine._lock)
                {
                    string? serviceFilter = null;
                    if (!string.IsNullOrWhiteSpace(filters))
                    {
                        using var f = JsonDocument.Parse(filters);
                        if (f.RootElement.TryGetProperty("service", out var svcs) && svcs.GetArrayLength() > 0)
                            serviceFilter = svcs[0].GetString();
                    }

                    var tasks = new List<object>();
                    if (engine._caddySpec is not null && (serviceFilter is null || serviceFilter == "ingress-svc"))
                    {
                        tasks.Add(new
                        {
                            ID = "task-ingress",
                            ServiceID = "ingress-svc",
                            DesiredState = "running",
                            Slot = 1UL,
                            Status = new { State = "running", Message = "started", Err = (string?)null },
                            CreatedAt = DateTimeOffset.UtcNow,
                            UpdatedAt = DateTimeOffset.UtcNow
                        });
                    }
                    foreach (var svc in engine._services.Values)
                    {
                        if (serviceFilter is not null && svc.Id != serviceFilter)
                            continue;
                        var desired = svc.Spec.Mode?.Replicated?.Replicas ?? 1;
                        if (desired == 0)
                            continue;
                        var isRunning = svc.RunningTasks >= desired;
                        tasks.Add(new
                        {
                            ID = $"task-{svc.Id}-{svc.Version}",
                            ServiceID = svc.Id,
                            DesiredState = "running",
                            Slot = 1UL,
                            Status = new
                            {
                                State = isRunning ? "running" : "pending",
                                Message = isRunning ? "started" : "pending",
                                Err = isRunning ? null : svc.PendingError
                            },
                            CreatedAt = DateTimeOffset.UtcNow,
                            UpdatedAt = DateTimeOffset.UtcNow,
                            Spec = svc.Spec.TaskTemplate
                        });
                    }
                    foreach (var extra in engine._extraTasks)
                    {
                        if (serviceFilter is null || extra.ServiceId == serviceFilter)
                            tasks.Add(extra.Task);
                    }
                    return Results.Json(tasks.ToArray());
                }
            });
            api.MapGet("/secrets", () => Results.Json(Array.Empty<object>()));

            await app.StartAsync();
            return engine;
        }

        private object SerializeService(ServiceRecord svc) => new
        {
            ID = svc.Id,
            Version = new { Index = svc.Version },
            Spec = svc.Spec,
            PreviousSpec = svc.PreviousSpec,
            UpdateStatus = svc.UpdateState is null ? null : new { State = svc.UpdateState, Message = svc.UpdateState },
            ServiceStatus = new
            {
                RunningTasks = svc.RunningTasks,
                DesiredTasks = svc.Spec.Mode?.Replicated?.Replicas ?? 1
            }
        };

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
            if (File.Exists(SocketPath))
                File.Delete(SocketPath);
        }
    }
}
