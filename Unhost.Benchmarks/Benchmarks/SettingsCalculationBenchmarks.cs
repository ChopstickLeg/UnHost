using BenchmarkDotNet.Attributes;
using Unhost.Application;
using Unhost.Application.Models.DTO.Response;
using Unhost.Benchmarks.Fixtures;

namespace Unhost.Benchmarks.Benchmarks;

[MemoryDiagnoser]
public class SettingsCalculationBenchmarks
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

    [Benchmark(Description = "Settings: DescribeSettings")]
    public ApplicationSettingsResponse DescribeSettings() =>
        ApplicationSettings.DescribeSettings(
            _fixture.Service,
            _fixture.Tasks,
            _fixture.SecretMap,
            (ulong)_fixture.Scenario.TaskCount);

    [Benchmark(Description = "Inspection: Settings + Describe + Tasks + Deployments")]
    public ServiceListItemResponse DescribeFullApplication()
    {
        var settings = ApplicationSettings.DescribeSettings(
            _fixture.Service,
            _fixture.Tasks,
            _fixture.SecretMap,
            (ulong)_fixture.Scenario.TaskCount);
        var taskResponses = SwarmApplications.DescribeTasks(_fixture.Tasks, _fixture.Nodes);
        var latest = DeploymentSnapshots.ToResponse(_fixture.LatestDeploymentEntity, _fixture.LastWorkingDeploymentEntity.Id);
        var lastWorking = ReferenceEquals(_fixture.LatestDeploymentEntity, _fixture.LastWorkingDeploymentEntity)
            ? latest
            : DeploymentSnapshots.ToResponse(_fixture.LastWorkingDeploymentEntity, _fixture.LastWorkingDeploymentEntity.Id);

        return SwarmApplications.Describe(
            _fixture.Service,
            _fixture.Tasks,
            _fixture.Application,
            settings,
            _fixture.SecretMap,
            gitSource: null,
            latestDeployment: latest,
            lastWorkingDeployment: lastWorking,
            storage: null,
            taskResponses: taskResponses);
    }
}
