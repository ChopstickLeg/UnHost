using System.Buffers;
using System.Text.Json;
using BenchmarkDotNet.Attributes;
using Unhost.API.Endpoints;
using Unhost.Application;
using Unhost.Benchmarks.Fixtures;
using Unhost.Docker.Models;

namespace Unhost.Benchmarks.Benchmarks;

[MemoryDiagnoser]
public class InspectionPipelineBenchmarks
{
    private InspectionFixture _fixture = null!;
    private ArrayBufferWriter<byte> _buffer = null!;

    public IEnumerable<InspectionScenario> Scenarios => InspectionFixture.AllScenarios;

    [ParamsSource(nameof(Scenarios))]
    public InspectionScenario Scenario { get; set; } = null!;

    [GlobalSetup]
    public void Setup()
    {
        _fixture = InspectionFixture.Build(Scenario);
        _buffer = new ArrayBufferWriter<byte>(64 * 1024);
    }

    [Benchmark(Description = "Pipeline: Deserialize + Calculate + Serialize (full)")]
    public int FullInspectionPipeline()
    {
        var dockerJson = DockerJsonContext.Default;
        var service = JsonSerializer.Deserialize(_fixture.ServiceJson, dockerJson.DockerServiceListItem)!;
        var tasks = JsonSerializer.Deserialize(_fixture.TasksJson, dockerJson.DockerSwarmTaskArray)!;
        var nodes = JsonSerializer.Deserialize(_fixture.NodesJson, dockerJson.DockerNodeResponseArray)!;

        Dictionary<string, DockerSecret> secretMap;
        if (_fixture.Scenario.SecretCount > 0)
        {
            var secrets = JsonSerializer.Deserialize(_fixture.SecretsJson, dockerJson.DockerSecretArray)!;
            secretMap = new Dictionary<string, DockerSecret>(secrets.Length, StringComparer.Ordinal);
            foreach (var secret in secrets)
                secretMap[secret.Id] = secret;
        }
        else
        {
            secretMap = new Dictionary<string, DockerSecret>(StringComparer.Ordinal);
        }

        var settings = ApplicationSettings.DescribeSettings(service, tasks, secretMap, (ulong)_fixture.Scenario.TaskCount);
        var taskResponses = SwarmApplications.DescribeTasks(tasks, nodes);
        var latest = DeploymentSnapshots.ToResponse(_fixture.LatestDeploymentEntity, _fixture.LastWorkingDeploymentEntity.Id);
        var lastWorking = ReferenceEquals(_fixture.LatestDeploymentEntity, _fixture.LastWorkingDeploymentEntity)
            ? latest
            : DeploymentSnapshots.ToResponse(_fixture.LastWorkingDeploymentEntity, _fixture.LastWorkingDeploymentEntity.Id);

        var response = SwarmApplications.Describe(
            service,
            tasks,
            _fixture.Application,
            settings,
            secretMap,
            gitSource: null,
            latestDeployment: latest,
            lastWorkingDeployment: lastWorking,
            storage: null,
            taskResponses: taskResponses);

        _buffer.Clear();
        using var writer = new Utf8JsonWriter(_buffer);
        JsonSerializer.Serialize(writer, response, AppJsonSerializerContext.Default.ServiceListItemResponse);
        return _buffer.WrittenCount;
    }
}
