using System.Text.Json;
using Unhost.API.Endpoints;
using Unhost.Application;
using Unhost.Application.Models.Database;
using Unhost.Application.Models.DTO.Response;
using Unhost.Docker.Models;

namespace Unhost.Benchmarks.Fixtures;

public sealed record InspectionScenario(
    string Name,
    int TaskCount,
    int SecretCount,
    bool MixedRollout)
{
    public override string ToString() => Name;
}

public sealed class InspectionFixture
{
    public const string SwarmId = "bench-swarm-000000000000000000000";
    public const string AppName = "bench-worker";
    public const string ServiceId = "benchserviceid00000000001";
    public const string IntentId = "0123456789abcdef0123456789abcdef";

    private static readonly DateTimeOffset BaseTime = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    public static IReadOnlyList<InspectionScenario> AllScenarios { get; } =
    [
        new("1t_0s_steady", TaskCount: 1, SecretCount: 0, MixedRollout: false),
        new("1t_1s_steady", TaskCount: 1, SecretCount: 1, MixedRollout: false),
        new("10t_5s_steady", TaskCount: 10, SecretCount: 5, MixedRollout: false),
        new("10t_5s_mixed", TaskCount: 10, SecretCount: 5, MixedRollout: true),
        new("100t_0s_steady", TaskCount: 100, SecretCount: 0, MixedRollout: false),
        new("100t_10s_steady", TaskCount: 100, SecretCount: 10, MixedRollout: false),
        new("100t_10s_mixed", TaskCount: 100, SecretCount: 10, MixedRollout: true),
    ];

    public InspectionScenario Scenario { get; }
    public DockerInfoResponse Info { get; }
    public DockerSwarmResponse Swarm { get; }
    public DockerServiceListItem Service { get; }
    public DockerSwarmTask[] Tasks { get; }
    public DockerNodeResponse[] Nodes { get; }
    public DockerSecret[] Secrets { get; }
    public Dictionary<string, DockerSecret> SecretMap { get; }
    public SwarmApplication Application { get; }
    public ApplicationDeployment LatestDeploymentEntity { get; }
    public ApplicationDeployment LastWorkingDeploymentEntity { get; }
    public ApplicationSettingsResponse Settings { get; }
    public ServiceListItemResponse ApiResponse { get; }

    public byte[] InfoJson { get; }
    public byte[] SwarmJson { get; }
    public byte[] ServiceJson { get; }
    public byte[] TasksJson { get; }
    public byte[] NodesJson { get; }
    public byte[] SecretsJson { get; }

    private InspectionFixture(
        InspectionScenario scenario,
        DockerInfoResponse info,
        DockerSwarmResponse swarm,
        DockerServiceListItem service,
        DockerSwarmTask[] tasks,
        DockerNodeResponse[] nodes,
        DockerSecret[] secrets,
        Dictionary<string, DockerSecret> secretMap,
        SwarmApplication application,
        ApplicationDeployment latestDeploymentEntity,
        ApplicationDeployment lastWorkingDeploymentEntity,
        ApplicationSettingsResponse settings,
        ServiceListItemResponse apiResponse,
        byte[] infoJson,
        byte[] swarmJson,
        byte[] serviceJson,
        byte[] tasksJson,
        byte[] nodesJson,
        byte[] secretsJson)
    {
        Scenario = scenario;
        Info = info;
        Swarm = swarm;
        Service = service;
        Tasks = tasks;
        Nodes = nodes;
        Secrets = secrets;
        SecretMap = secretMap;
        Application = application;
        LatestDeploymentEntity = latestDeploymentEntity;
        LastWorkingDeploymentEntity = lastWorkingDeploymentEntity;
        Settings = settings;
        ApiResponse = apiResponse;
        InfoJson = infoJson;
        SwarmJson = swarmJson;
        ServiceJson = serviceJson;
        TasksJson = tasksJson;
        NodesJson = nodesJson;
        SecretsJson = secretsJson;
    }

    public static InspectionFixture Build(InspectionScenario scenario)
    {
        var nodes = new DockerNodeResponse[3];
        for (var i = 0; i < nodes.Length; i++)
        {
            var isManager = i == 0;
            nodes[i] = new DockerNodeResponse(
                Id: $"node-bench-{i + 1:D2}",
                Spec: new DockerNodeSpec(isManager ? "manager" : "worker", "active"),
                Description: new DockerNodeDescription($"swarm-node-{i + 1:D2}.bench.local"),
                Status: new DockerNodeStatus("ready"),
                ManagerStatus: isManager ? new DockerManagerStatus("192.0.2.10:2377") : null);
        }

        var info = new DockerInfoResponse(
            ServerVersion: "29.10.1",
            Swarm: new DockerSwarmInfo("active", true, nodes[0].Id));

        // Synthetic placeholder strings only; never real Swarm join tokens.
        var swarm = new DockerSwarmResponse(
            Id: SwarmId,
            JoinTokens: new DockerSwarmJoinTokens("BENCH-SYNTHETIC-WORKER-PLACEHOLDER", "BENCH-SYNTHETIC-MANAGER-PLACEHOLDER"));

        var envCount = scenario.SecretCount > 0 ? 12 : 6;
        var desiredEnv = new string[envCount];
        var previousEnv = new string[envCount];
        for (var i = 0; i < envCount; i++)
        {
            desiredEnv[i] = $"APP_CONFIG_{i:D2}=value-v2-{i:D2}";
            previousEnv[i] = i % 3 == 0
                ? $"APP_CONFIG_{i:D2}=value-v1-{i:D2}"
                : desiredEnv[i];
        }

        var desiredSecretRefs = new DockerSecretReference[scenario.SecretCount];
        var previousSecretRefs = new DockerSecretReference[scenario.SecretCount];
        var secretsList = new List<DockerSecret>(scenario.MixedRollout ? scenario.SecretCount * 2 : scenario.SecretCount);
        var secretMap = new Dictionary<string, DockerSecret>(StringComparer.Ordinal);
        var updatedAtMs = BaseTime.ToUnixTimeMilliseconds();

        for (var i = 0; i < scenario.SecretCount; i++)
        {
            var logicalName = $"secret_{i:D2}";
            var target = $"{logicalName}.conf";

            var currentVersion = scenario.MixedRollout ? 2 : 1;
            var currentId = $"sec-cur-{i:D3}-00000000000000";
            var currentDockerName = $"uh-0123456789ab-{i:D8}-v{currentVersion}-aaaa";
            var currentLabels = ApplicationSettings.BuildSecretLabels(
                SwarmId, AppName, IntentId, logicalName, target, currentVersion, updatedAtMs,
                "unhost.swarm", "unhost.application", "unhost.intent");
            var currentSecret = new DockerSecret(
                currentId,
                new DockerServiceVersion(10 + (ulong)i),
                BaseTime.AddMinutes(-5),
                BaseTime,
                new DockerSecretSpec(currentDockerName, currentLabels));

            secretsList.Add(currentSecret);
            secretMap[currentId] = currentSecret;
            desiredSecretRefs[i] = ApplicationSettings.BuildSecretReference(currentId, currentDockerName, target);

            if (scenario.MixedRollout)
            {
                var prevId = $"sec-old-{i:D3}-00000000000000";
                var prevDockerName = $"uh-0123456789ab-{i:D8}-v1-bbbb";
                var prevLabels = ApplicationSettings.BuildSecretLabels(
                    SwarmId, AppName, IntentId, logicalName, target, 1, updatedAtMs - 600_000,
                    "unhost.swarm", "unhost.application", "unhost.intent");
                var prevSecret = new DockerSecret(
                    prevId,
                    new DockerServiceVersion(1 + (ulong)i),
                    BaseTime.AddMinutes(-15),
                    BaseTime.AddMinutes(-10),
                    new DockerSecretSpec(prevDockerName, prevLabels));

                secretsList.Add(prevSecret);
                secretMap[prevId] = prevSecret;
                previousSecretRefs[i] = ApplicationSettings.BuildSecretReference(prevId, prevDockerName, target);
            }
            else
            {
                previousSecretRefs[i] = desiredSecretRefs[i];
            }
        }

        var desiredImage = "nginx:alpine@sha256:0000000000000000000000000000000000000000000000000000000000000002";
        var previousImage = "nginx:alpine@sha256:0000000000000000000000000000000000000000000000000000000000000001";

        var serviceLabels = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["unhost.application"] = AppName,
            ["unhost.kind"] = "worker",
            ["unhost.swarm"] = SwarmId,
            ["unhost.intent"] = IntentId
        };

        var desiredSpec = new DockerServiceSpec
        {
            Name = AppName,
            Labels = serviceLabels,
            Mode = new DockerServiceMode
            {
                Replicated = new DockerReplicatedService { Replicas = (ulong)scenario.TaskCount }
            },
            TaskTemplate = new DockerServiceTaskTemplate
            {
                ForceUpdate = scenario.MixedRollout ? 2UL : 1UL,
                ContainerSpec = new DockerServiceContainerSpec
                {
                    Image = desiredImage,
                    Env = desiredEnv,
                    Secrets = desiredSecretRefs.Length > 0 ? desiredSecretRefs : null
                }
            }
        };

        var previousSpec = scenario.MixedRollout
            ? desiredSpec with
            {
                TaskTemplate = new DockerServiceTaskTemplate
                {
                    ForceUpdate = 1UL,
                    ContainerSpec = new DockerServiceContainerSpec
                    {
                        Image = previousImage,
                        Env = previousEnv,
                        Secrets = previousSecretRefs.Length > 0 ? previousSecretRefs : null
                    }
                }
            }
            : null;

        var service = new DockerServiceListItem(
            Id: ServiceId,
            Spec: desiredSpec,
            Version: new DockerServiceVersion(scenario.MixedRollout ? 12UL : 4UL),
            ServiceStatus: new DockerServiceStatus((ulong)scenario.TaskCount, (ulong)scenario.TaskCount),
            UpdateStatus: scenario.MixedRollout
                ? new DockerUpdateStatus("updating", "Rolling out v2", BaseTime.AddSeconds(-20))
                : new DockerUpdateStatus("completed", "update completed", BaseTime.AddMinutes(-5)),
            PreviousSpec: previousSpec);

        var totalTasks = scenario.MixedRollout
            ? scenario.TaskCount + Math.Max(1, scenario.TaskCount / 4)
            : scenario.TaskCount;
        var tasks = new DockerSwarmTask[totalTasks];
        var half = Math.Max(1, scenario.TaskCount / 2);

        for (var i = 0; i < scenario.TaskCount; i++)
        {
            var isOldVersion = scenario.MixedRollout && i >= half;
            var taskSpec = isOldVersion ? previousSpec!.TaskTemplate! : desiredSpec.TaskTemplate!;
            var nodeId = nodes[i % nodes.Length].Id;
            var createdAt = isOldVersion ? BaseTime.AddMinutes(-10) : BaseTime.AddSeconds(-15 + (i % 10));
            tasks[i] = new DockerSwarmTask(
                Id: $"task-run-{i:D4}-0000000000000",
                ServiceId: ServiceId,
                DesiredState: "running",
                Status: new DockerTaskStatus("running", "started", null, createdAt.AddSeconds(2)),
                Slot: (ulong)(i + 1),
                CreatedAt: createdAt,
                UpdatedAt: createdAt.AddSeconds(2),
                Spec: taskSpec,
                NodeId: nodeId);
        }

        for (var i = scenario.TaskCount; i < totalTasks; i++)
        {
            var slot = (ulong)((i - scenario.TaskCount) + 1);
            var createdAt = BaseTime.AddMinutes(-12);
            tasks[i] = new DockerSwarmTask(
                Id: $"task-old-{i:D4}-0000000000000",
                ServiceId: ServiceId,
                DesiredState: "shutdown",
                Status: new DockerTaskStatus("shutdown", "shutdown", null, BaseTime.AddSeconds(-18)),
                Slot: slot,
                CreatedAt: createdAt,
                UpdatedAt: BaseTime.AddSeconds(-18),
                Spec: previousSpec!.TaskTemplate!,
                NodeId: nodes[i % nodes.Length].Id);
        }

        var application = new SwarmApplication
        {
            SwarmId = SwarmId,
            Name = AppName,
            IntentId = IntentId,
            ServiceId = ServiceId,
            RequestHash = "bench-request-hash",
            PinnedSpec = JsonSerializer.Serialize(desiredSpec, ApplicationJsonContext.Default.DockerServiceSpec)
        };

        var currentSnapshot = DeploymentSnapshots.Capture(desiredSpec, secretMap, null, "worker");
        var latestDeploymentEntity = new ApplicationDeployment
        {
            Id = "dep-bench-0002",
            SwarmId = SwarmId,
            ApplicationName = AppName,
            IntentId = IntentId,
            ServiceId = ServiceId,
            ConfigVersion = scenario.MixedRollout ? 2 : 1,
            Trigger = scenario.MixedRollout ? "secret_rotate" : "deploy",
            Image = desiredImage,
            ImageDigest = DeploymentSnapshots.ExtractDigest(desiredImage),
            SpecSnapshotJson = DeploymentSnapshots.Serialize(currentSnapshot),
            DesiredReplicas = scenario.TaskCount,
            Status = scenario.MixedRollout ? "deploying" : "succeeded",
            RecoveryStatus = "none",
            CreatedAt = BaseTime.AddSeconds(-20).ToUnixTimeMilliseconds(),
            FinishedAt = scenario.MixedRollout ? null : BaseTime.AddSeconds(-10).ToUnixTimeMilliseconds()
        };

        ApplicationDeployment lastWorkingDeploymentEntity;
        if (scenario.MixedRollout)
        {
            var prevSnapshot = DeploymentSnapshots.Capture(previousSpec!, secretMap, null, "worker");
            lastWorkingDeploymentEntity = new ApplicationDeployment
            {
                Id = "dep-bench-0001",
                SwarmId = SwarmId,
                ApplicationName = AppName,
                IntentId = IntentId,
                ServiceId = ServiceId,
                ConfigVersion = 1,
                Trigger = "deploy",
                Image = previousImage,
                ImageDigest = DeploymentSnapshots.ExtractDigest(previousImage),
                SpecSnapshotJson = DeploymentSnapshots.Serialize(prevSnapshot),
                DesiredReplicas = scenario.TaskCount,
                Status = "succeeded",
                RecoveryStatus = "none",
                CreatedAt = BaseTime.AddMinutes(-15).ToUnixTimeMilliseconds(),
                FinishedAt = BaseTime.AddMinutes(-14).ToUnixTimeMilliseconds()
            };
        }
        else
        {
            lastWorkingDeploymentEntity = latestDeploymentEntity;
        }

        var secretsArray = secretsList.ToArray();
        var dockerJson = DockerJsonContext.Default;
        var infoJson = JsonSerializer.SerializeToUtf8Bytes(info, dockerJson.DockerInfoResponse);
        var swarmJson = JsonSerializer.SerializeToUtf8Bytes(swarm, dockerJson.DockerSwarmResponse);
        var serviceJson = JsonSerializer.SerializeToUtf8Bytes(service, dockerJson.DockerServiceListItem);
        var tasksJson = JsonSerializer.SerializeToUtf8Bytes(tasks, dockerJson.DockerSwarmTaskArray);
        var nodesJson = JsonSerializer.SerializeToUtf8Bytes(nodes, dockerJson.DockerNodeResponseArray);
        var secretsJson = JsonSerializer.SerializeToUtf8Bytes(secretsArray, dockerJson.DockerSecretArray);

        // Deserialize each fixture payload independently through the production JSON context so
        // task specs, env arrays, and secret reference arrays never alias service objects by reference
        // (matching production Docker HTTP responses).
        var deserializedInfo = JsonSerializer.Deserialize(infoJson, dockerJson.DockerInfoResponse)!;
        var deserializedSwarm = JsonSerializer.Deserialize(swarmJson, dockerJson.DockerSwarmResponse)!;
        var deserializedService = JsonSerializer.Deserialize(serviceJson, dockerJson.DockerServiceListItem)!;
        var deserializedTasks = JsonSerializer.Deserialize(tasksJson, dockerJson.DockerSwarmTaskArray)!;
        var deserializedNodes = JsonSerializer.Deserialize(nodesJson, dockerJson.DockerNodeResponseArray)!;
        var deserializedSecrets = JsonSerializer.Deserialize(secretsJson, dockerJson.DockerSecretArray)!;
        var deserializedSecretMap = new Dictionary<string, DockerSecret>(deserializedSecrets.Length, StringComparer.Ordinal);
        foreach (var secret in deserializedSecrets)
            deserializedSecretMap[secret.Id] = secret;

        var settings = ApplicationSettings.DescribeSettings(
            deserializedService, deserializedTasks, deserializedSecretMap, (ulong)scenario.TaskCount);
        var taskResponses = SwarmApplications.DescribeTasks(deserializedTasks, deserializedNodes);
        var latestDeployment = DeploymentSnapshots.ToResponse(latestDeploymentEntity, lastWorkingDeploymentEntity.Id);
        var lastWorkingDeployment = ReferenceEquals(latestDeploymentEntity, lastWorkingDeploymentEntity)
            ? latestDeployment
            : DeploymentSnapshots.ToResponse(lastWorkingDeploymentEntity, lastWorkingDeploymentEntity.Id);
        var apiResponse = SwarmApplications.Describe(
            deserializedService,
            deserializedTasks,
            application,
            settings,
            deserializedSecretMap,
            gitSource: null,
            latestDeployment: latestDeployment,
            lastWorkingDeployment: lastWorkingDeployment,
            storage: null,
            taskResponses: taskResponses);

        return new InspectionFixture(
            scenario,
            deserializedInfo,
            deserializedSwarm,
            deserializedService,
            deserializedTasks,
            deserializedNodes,
            deserializedSecrets,
            deserializedSecretMap,
            application,
            latestDeploymentEntity,
            lastWorkingDeploymentEntity,
            settings,
            apiResponse,
            infoJson,
            swarmJson,
            serviceJson,
            tasksJson,
            nodesJson,
            secretsJson);
    }
}
