using System.Text.Json;
using BenchmarkDotNet.Attributes;
using Unhost.Benchmarks.Fixtures;
using Unhost.Docker.Models;

namespace Unhost.Benchmarks.Benchmarks;

[MemoryDiagnoser]
public class DockerDeserializationBenchmarks
{
    private InspectionFixture _fixture = null!;

    public IEnumerable<InspectionScenario> Scenarios => InspectionFixture.AllScenarios;

    [ParamsSource(nameof(Scenarios))]
    public InspectionScenario Scenario { get; set; } = null!;

    [GlobalSetup]
    public void Setup()
    {
        _fixture = InspectionFixture.Build(Scenario);
    }

    [Benchmark(Description = "DockerJSON: Service + Tasks")]
    public (DockerServiceListItem Service, DockerSwarmTask[] Tasks) DeserializeServiceAndTasks()
    {
        var json = DockerJsonContext.Default;
        var service = JsonSerializer.Deserialize(_fixture.ServiceJson, json.DockerServiceListItem)!;
        var tasks = JsonSerializer.Deserialize(_fixture.TasksJson, json.DockerSwarmTaskArray)!;
        return (service, tasks);
    }

    [Benchmark(Description = "DockerJSON: All 6 inspect payloads")]
    public (DockerInfoResponse, DockerSwarmResponse, DockerServiceListItem, DockerSwarmTask[], DockerNodeResponse[], DockerSecret[])
        DeserializeAllInspectionPayloads()
    {
        var json = DockerJsonContext.Default;
        var info = JsonSerializer.Deserialize(_fixture.InfoJson, json.DockerInfoResponse)!;
        var swarm = JsonSerializer.Deserialize(_fixture.SwarmJson, json.DockerSwarmResponse)!;
        var service = JsonSerializer.Deserialize(_fixture.ServiceJson, json.DockerServiceListItem)!;
        var tasks = JsonSerializer.Deserialize(_fixture.TasksJson, json.DockerSwarmTaskArray)!;
        var nodes = JsonSerializer.Deserialize(_fixture.NodesJson, json.DockerNodeResponseArray)!;
        var secrets = _fixture.Scenario.SecretCount > 0
            ? JsonSerializer.Deserialize(_fixture.SecretsJson, json.DockerSecretArray)!
            : [];
        return (info, swarm, service, tasks, nodes, secrets);
    }
}
