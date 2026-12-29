using System.Buffers;
using System.Text.Json;
using BenchmarkDotNet.Attributes;
using Unhost.API.Endpoints;
using Unhost.Benchmarks.Fixtures;

namespace Unhost.Benchmarks.Benchmarks;

[MemoryDiagnoser]
public class ApiSerializationBenchmarks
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

    [Benchmark(Description = "ApiJSON: Serialize ServiceListItemResponse (Utf8Bytes)")]
    public byte[] SerializeToUtf8Bytes() =>
        JsonSerializer.SerializeToUtf8Bytes(
            _fixture.ApiResponse,
            AppJsonSerializerContext.Default.ServiceListItemResponse);

    [Benchmark(Description = "ApiJSON: Serialize ServiceListItemResponse (BufferWriter)")]
    public int SerializeToBufferWriter()
    {
        _buffer.Clear();
        using var writer = new Utf8JsonWriter(_buffer);
        JsonSerializer.Serialize(
            writer,
            _fixture.ApiResponse,
            AppJsonSerializerContext.Default.ServiceListItemResponse);
        return _buffer.WrittenCount;
    }
}
