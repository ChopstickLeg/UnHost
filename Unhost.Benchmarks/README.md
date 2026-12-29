# UnHost Runtime & Allocation Benchmarks

`Unhost.Benchmarks` is an isolated BenchmarkDotNet suite for measuring .NET CPU time, managed allocations, and GC pressure on UnHost's application inspection path without Docker daemon, SQLite, or HTTP transport noise. Pair these measurements with end-to-end Native AOT VM benchmarks (see [#38](https://github.com/ChopstickLeg/UnHost/issues/38)) to separate managed .NET costs from Docker and database latency.

Production artifacts (`Unhost.API` and `Unhost.Agent`) do not reference `Unhost.Benchmarks`, so BenchmarkDotNet dependencies are never included in published binaries or container images.

## What is measured

All benchmarks run against deterministic synthetic fixtures (`Fixtures/InspectionFixture.cs`) with no real credentials, join tokens, or secret values. Fixture construction and JSON pre-encoding occur in `[GlobalSetup]`, outside timed operations.

- **Scenarios:** `1t_0s_steady`, `1t_1s_steady`, `10t_5s_steady`, `10t_5s_mixed`, `100t_0s_steady`, `100t_10s_steady`, and `100t_10s_mixed` (1, 10, and 100 tasks; 0, 1, 5, and 10 secrets; steady-state and mixed-version rollouts).
- **`DockerDeserializationBenchmarks`:** Deserializes Docker Engine responses (`info`, `swarm`, `service`, `tasks`, `nodes`, `secrets`) through the production source-generated `DockerJsonContext.Default`.
- **`SettingsCalculationBenchmarks`:** Runs `ApplicationSettings.DescribeSettings` and the full in-memory inspection assembly (`DescribeSettings` + `SwarmApplications.DescribeTasks` + `DeploymentSnapshots.ToResponse` + `SwarmApplications.Describe`).
- **`ApiSerializationBenchmarks`:** Serializes `ServiceListItemResponse` through the production source-generated `AppJsonSerializerContext.Default` (both `SerializeToUtf8Bytes` and reusable `ArrayBufferWriter<byte>`).
- **`InspectionPipelineBenchmarks`:** Combines Docker JSON deserialization, inspection calculation, and API response serialization in one timed operation.

## Running the suite

Run in **Release** mode. Generated artifacts are written to `BenchmarkDotNet.Artifacts/` (gitignored).

### Quick filtered run

```bash
dotnet run --project Unhost.Benchmarks/Unhost.Benchmarks.csproj -c Release \
  -p:ShouldRunNpmInstall=false -p:ShouldRunBuildScript=false -- \
  --filter "*SettingsCalculationBenchmarks*" --job short
```

### Full suite

```bash
dotnet run --project Unhost.Benchmarks/Unhost.Benchmarks.csproj -c Release \
  -p:ShouldRunNpmInstall=false -p:ShouldRunBuildScript=false -- \
  --filter "*" --exporters github json
```

When running inside the `.NET 11` SDK container (`mcr.microsoft.com/dotnet/sdk:11.0-resolute-aot`):

```bash
docker run --rm --init -u "$(id -u):$(id -g)" \
  -e HOME=/tmp -e NUGET_PACKAGES=/nuget -e DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER=1 \
  -v "$PWD:/src" -v "$HOME/.nuget/packages:/nuget" -w /src \
  mcr.microsoft.com/dotnet/sdk:11.0-resolute-aot \
  bash -c 'dotnet build Unhost.Benchmarks/Unhost.Benchmarks.csproj -c Release -p:ShouldRunNpmInstall=false -p:ShouldRunBuildScript=false && \
    dotnet Unhost.Benchmarks/bin/Release/net11.0/Unhost.Benchmarks.dll --filter "*" --job short --exporters github json --artifacts /src/BenchmarkDotNet.Artifacts'
```

### Comparing revisions

1. Run the suite on the baseline commit and copy `BenchmarkDotNet.Artifacts/results/*-report-full-compressed.json` (or `*-report-github.md`) to a temporary folder outside Git (for example `/tmp/unhost-bench-before`).
2. Apply your changes, re-run with the exact same `--filter` and `--job` flags, and compare `Mean`, `Allocated`, and `Gen0`/`Gen1`/`Gen2` columns side-by-side (or diff JSON exports with `ResultsComparer` from `dotnet/performance`).
3. Keep `Error` smaller than the delta you claim; use the default job (omit `--job short`) when evaluating small (< 10%) changes.

### Reading the metrics

- **`Mean` / `Error` / `StdDev`:** Arithmetic mean wall-clock time per operation, half of the 99.9% confidence interval, and standard deviation.
- **`Allocated`:** Total managed heap bytes allocated per operation (inclusive of child calls). Lower allocations reduce GC pause frequency and peak/post-load working set under concurrent HTTP load.
- **`Gen0` / `Gen1` / `Gen2`:** GC collections per 1,000 operations. Non-zero `Gen1`/`Gen2` values at 10–100 tasks indicate short-lived object bursts spilling out of Gen0.

## Runtime & Native AOT notes

- **Runtime used:** `.NET 11.0.1` (`SDK 11.0.101`, X64 RyuJIT `x86-64-v3`) with `BenchmarkDotNet 0.16.0-preview.2` (required for `net11.0` target recognition; `0.15.8` throws `NotImplementedException` for `RuntimeMoniker.NotRecognized`).
- **Native AOT support and limitations:** UnHost's production processes ship as Native AOT binaries ([ADR 0003](../docs/adr/0003-publish-unhost-processes-with-native-aot.md)), while `Unhost.Benchmarks` runs on CoreCLR RyuJIT by default for fast iteration and full `MemoryDiagnoser` support. Because `Unhost.API` pulls ASP.NET Core / EF Core assemblies and `Unhost.Benchmarks` uses BenchmarkDotNet reflection-based discovery, running `--runtimes nativeaot11.0` requires an AOT-compatible toolchain build and is slower to compile per benchmark. Validate final Native AOT throughput, latency, and cgroup working set end-to-end on the testing VM (see [#38](https://github.com/ChopstickLeg/UnHost/issues/38)).

## Baseline & post-optimization results

Measured on **2026-12-29** in `mcr.microsoft.com/dotnet/sdk:11.0-resolute-aot`:
- **Hardware:** AMD Ryzen 5 3600 3.60 GHz (4 logical / 4 physical cores, 15.62 GiB RAM)
- **OS / Runtime:** Ubuntu 26.04.1 LTS (container), `.NET SDK 11.0.101`, `.NET 11.0.1` (`X64 RyuJIT x86-64-v3`)
- **Job:** `ShortRun` (`LaunchCount=1`, `WarmupCount=3`, `IterationCount=3`)

### Initial baseline (`origin/main` `3e8be84`) — Docker JSON & API JSON

| Benchmark | Scenario | Mean | Gen0 | Gen1 | Allocated |
| --- | --- | ---: | ---: | ---: | ---: |
| DockerJSON: Service + Tasks | `1t_0s_steady` | 6.30 µs | 0.72 | - | 5.94 KB |
| DockerJSON: All 6 inspect payloads | `1t_0s_steady` | 12.70 µs | 1.22 | 0.31 | 10.09 KB |
| DockerJSON: Service + Tasks | `1t_1s_steady` | 8.77 µs | 1.21 | 0.02 | 9.91 KB |
| DockerJSON: All 6 inspect payloads | `1t_1s_steady` | 18.13 µs | 1.98 | 0.64 | 16.45 KB |
| DockerJSON: Service + Tasks | `10t_5s_steady` | 72.27 µs | 6.59 | 0.73 | 53.97 KB |
| DockerJSON: All 6 inspect payloads | `10t_5s_steady` | 95.10 µs | 8.30 | 8.18 | 67.84 KB |
| DockerJSON: Service + Tasks | `100t_10s_steady` | 982.79 µs | 80.08 | 39.06 | 660.08 KB |
| DockerJSON: All 6 inspect payloads | `100t_10s_mixed` | 2,586.46 µs | 156.25 | 152.34 | 870.47 KB |
| ApiJSON: Serialize (BufferWriter) | `1t_1s_steady` | 8.21 µs | 0.02 | - | 136 B |
| ApiJSON: Serialize (BufferWriter) | `10t_5s_mixed` | 18.51 µs | - | - | 136 B |
| ApiJSON: Serialize (BufferWriter) | `100t_10s_mixed` | 73.99 µs | - | - | 136 B |

### Before vs After (#38 inspection calculation & full pipeline)

All fixture objects (`Service`, `Tasks`, `Nodes`, `Secrets`) are independently deserialized from UTF-8 JSON during `[GlobalSetup]` so task arrays never alias service objects by reference.

| Benchmark | Scenario | Before Mean | After Mean | Speedup | Before Alloc | After Alloc | Alloc Reduction |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| `Settings: DescribeSettings` | `1t_0s_steady` | 2.50 µs | 0.62 µs | 4.0× | 7.84 KB | 2.69 KB | -65.7% |
| `Settings: DescribeSettings` | `1t_1s_steady` | 5.05 µs | 1.63 µs | 3.1× | 15.80 KB | 5.78 KB | -63.4% |
| `Settings: DescribeSettings` | `10t_5s_steady` | 62.13 µs | 4.65 µs | 13.4× | 87.37 KB | 7.56 KB | -91.3% |
| `Settings: DescribeSettings` | `10t_5s_mixed` | 49.18 µs | 30.81 µs | 1.6× | 68.53 KB | 41.38 KB | -39.6% |
| `Settings: DescribeSettings` | `100t_0s_steady` | 110.31 µs | 6.38 µs | 17.3× | 276.05 KB | 4.23 KB | -98.5% |
| `Settings: DescribeSettings` | `100t_10s_steady` | 1,198.28 µs | 32.50 µs | 36.9× | 987.38 KB | 10.99 KB | -98.9% |
| `Settings: DescribeSettings` | `100t_10s_mixed` | 732.15 µs | 379.36 µs | 1.9× | 627.33 KB | 254.94 KB | -59.4% |
| `Inspection: Settings + Describe + Tasks + Deployments` | `1t_1s_steady` | 15.05 µs | 7.44 µs | 2.0× | 31.98 KB | 12.16 KB | -62.0% |
| `Inspection: Settings + Describe + Tasks + Deployments` | `10t_5s_steady` | 118.79 µs | 15.43 µs | 7.7× | 189.44 KB | 18.03 KB | -90.5% |
| `Inspection: Settings + Describe + Tasks + Deployments` | `100t_0s_steady` | 267.35 µs | 19.83 µs | 13.5× | 687.95 KB | 24.48 KB | -96.4% |
| `Inspection: Settings + Describe + Tasks + Deployments` | `100t_10s_steady` | 1,823.19 µs | 56.44 µs | 32.3× | 2,123.20 KB | 39.54 KB | -98.1% |
| `Inspection: Settings + Describe + Tasks + Deployments` | `100t_10s_mixed` | 957.95 µs | 428.00 µs | 2.2× | 961.38 KB | 299.50 KB | -68.8% |
| `Pipeline: Deserialize + Calculate + Serialize (full)` | `1t_1s_steady` | 44.98 µs | 34.68 µs | 1.3× | 47.07 KB | 27.25 KB | -42.1% |
| `Pipeline: Deserialize + Calculate + Serialize (full)` | `10t_5s_steady` | 238.12 µs | 120.65 µs | 2.0× | 256.31 KB | 84.63 KB | -67.0% |
| `Pipeline: Deserialize + Calculate + Serialize (full)` | `100t_10s_steady` | 3,318.35 µs | 1,173.01 µs | 2.8× | 2,805.23 KB | 721.57 KB | -74.3% |
| `Pipeline: Deserialize + Calculate + Serialize (full)` | `100t_10s_mixed` | 2,529.78 µs | 1,870.05 µs | 1.4× | 1,830.37 KB | 1,169.03 KB | -36.1% |
