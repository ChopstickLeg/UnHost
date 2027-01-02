using System.Runtime.InteropServices;
using Unhost.Agent;
using Unhost.Caddy;

var options = new AgentOptions(
    ControlPlaneUrl: Environment.GetEnvironmentVariable("UNHOST_CONTROL_PLANE_URL") ?? "https://127.0.0.1:8443",
    DataDirectory: Environment.GetEnvironmentVariable("UNHOST_AGENT_DATA_DIR")
        ?? (OperatingSystem.IsWindows() ? Path.GetFullPath("agent-data") : "/data"),
    JoinToken: Environment.GetEnvironmentVariable("UNHOST_JOIN_TOKEN"),
    CaFingerprintSha256: Environment.GetEnvironmentVariable("UNHOST_CA_FINGERPRINT"),
    DockerSocketPath: Environment.GetEnvironmentVariable("UNHOST_DOCKER_SOCKET") ?? "/var/run/docker.sock",
    CaddyAdminSocketPath: Environment.GetEnvironmentVariable("UNHOST_CADDY_ADMIN_SOCKET") ?? CaddyService.AdminSocket,
    AgentVersion: typeof(AgentRunner).Assembly.GetName().Version?.ToString() ?? "0.1.0",
    ImageDigest: Environment.GetEnvironmentVariable("UNHOST_AGENT_IMAGE_DIGEST"),
    CaCertificateBase64: Environment.GetEnvironmentVariable("UNHOST_CA_CERTIFICATE"),
    RegistryProxyListenAddress: Environment.GetEnvironmentVariable("UNHOST_REGISTRY_PROXY_LISTEN")
        ?? Environment.GetEnvironmentVariable("UNHOST_REGISTRY_PROXY_PORT"));

var shutdown = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    shutdown.Cancel();
};

using var sigTerm = OperatingSystem.IsWindows()
    ? null
    : PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
    {
        context.Cancel = true;
        shutdown.Cancel();
    });

var runner = new AgentRunner(options);
await runner.RunAsync(
    onConnected: () => Console.WriteLine($"Connected to {options.ControlPlaneUrl}."),
    ct: shutdown.Token);
