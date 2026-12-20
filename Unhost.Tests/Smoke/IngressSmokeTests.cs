using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Unhost.Application.Models.DTO.Response;
using Xunit.Abstractions;

namespace Unhost.Tests.Smoke;

[Trait("Category", "Smoke")]
public sealed class IngressSmokeTests(ITestOutputHelper output)
{
    [Fact]
    public async Task ClusterIngress_ServesHttpsAcrossControlPlaneStopAndCaddyRestart()
    {
        var image = Environment.GetEnvironmentVariable("UNHOST_SMOKE_IMAGE")
            ?? throw new InvalidOperationException("Set UNHOST_SMOKE_IMAGE to the locally built Native AOT image. Use Category!=Smoke for tests without Docker.");

        var agentImage = Environment.GetEnvironmentVariable("UNHOST_SMOKE_AGENT_IMAGE");
        var suffix = Guid.NewGuid().ToString("N")[..12];
        var dindName = $"unhost-dind-{suffix}";
        var appName = $"unhost-app-{suffix}";
        var agentName = $"unhost-agent-{suffix}";
        var socketVolume = $"{dindName}-engine";
        var dataVolume = $"{appName}-data";
        var secretDir = Path.Combine(Path.GetTempPath(), "unhost-ingress-smoke", suffix);
        var bootstrapSecret = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        Directory.CreateDirectory(secretDir);
        var secretPath = Path.Combine(secretDir, "bootstrap.txt");
        await File.WriteAllTextAsync(secretPath, bootstrapSecret);

        using var client = new HttpClient(new HttpClientHandler { UseCookies = false, UseProxy = false, AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(30)
        };

        try
        {
            await Docker("volume", "create", socketVolume);
            await Docker("run", "--detach", "--privileged", "--name", dindName,
                "--publish", "127.0.0.1::443",
                "--mount", $"type=volume,source={socketVolume},target=/engine",
                "docker:28-dind", "dockerd", "--host", "unix:///engine/docker.sock");

            await WaitUntilAsync(async () =>
            {
                try
                {
                    var version = await Dind(dindName, "info", "--format", "{{.ServerVersion}}");
                    return !string.IsNullOrWhiteSpace(version);
                }
                catch (InvalidOperationException)
                {
                    return false;
                }
            }, TimeSpan.FromSeconds(45), "DinD engine did not become ready.");

            await Docker("exec", dindName, "sh", "-c", "mkdir -p /engine/caddy-admin && chmod 777 /engine/caddy-admin");
            await Dind(dindName, "volume", "create", "--driver", "local", "--label", "unhost.ingress.admin=true",
                "--opt", "type=none", "--opt", "o=bind", "--opt", "device=/engine/caddy-admin", "unhost-caddy-admin");

            var dindIp = (await Docker("inspect", "--format", "{{.NetworkSettings.Networks.bridge.IPAddress}}", dindName)).Trim();
            var httpsPort = int.Parse((await Docker("port", dindName, "443/tcp")).Trim().Split(':')[^1],
                System.Globalization.CultureInfo.InvariantCulture);
            var socketGid = (await Docker("exec", dindName, "stat", "-c", "%g", "/engine/docker.sock")).Trim();

            await Docker("run", "--detach", "--name", appName, "--publish", "127.0.0.1::8080",
                "--group-add", socketGid,
                "--env", "UnHost__BootstrapSecretFile=/run/secrets/bootstrap",
                "--env", agentImage is null ? "UnHost__DockerSocketPath=/engine/docker.sock" : "UnHost__DockerSocketPath=/unused.sock",
                "--env", "UnHost__CaddyAdminSocket=/engine/caddy-admin/admin.sock",
                "--mount", $"type=volume,source={dataVolume},target=/data",
                "--mount", $"type=volume,source={socketVolume},target=/engine",
                "--mount", $"type=bind,source={secretPath},target=/run/secrets/bootstrap,readonly",
                image);

            var portMapping = await Docker("port", appName, "8080/tcp");
            var port = int.Parse(portMapping.Trim().Split(':')[^1], System.Globalization.CultureInfo.InvariantCulture);
            client.BaseAddress = new Uri($"http://127.0.0.1:{port}");

            await WaitUntilAsync(async () =>
            {
                try
                {
                    using var response = await client.GetAsync("/api/status");
                    return response.StatusCode == HttpStatusCode.OK;
                }
                catch { return false; }
            }, TimeSpan.FromSeconds(45), "UnHost container did not become ready.");

            const string email = "ingress@example.com";
            const string password = "Ingress-Smoke123!";
            Assert.Equal(HttpStatusCode.Created, (await client.PostAsJsonAsync("/api/auth/setup", new { email, password, bootstrapSecret })).StatusCode);
            var login = await client.PostAsJsonAsync("/api/auth/login", new { email, password, isPersistent = false });
            Assert.Equal(HttpStatusCode.OK, login.StatusCode);
            var cookie = Assert.Single(login.Headers.GetValues("Set-Cookie")).Split(';')[0];
            client.DefaultRequestHeaders.Add("Cookie", cookie);

            var api = "/api";
            if (agentImage is not null)
            {
                using var issue = await client.PostAsJsonAsync("/api/agents/tokens", new { label = "smoke" });
                issue.EnsureSuccessStatusCode();
                var token = await issue.Content.ReadFromJsonAsync<Unhost.API.Endpoints.AgentJoinTokenResponse>()
                    ?? throw new InvalidOperationException("Missing agent token");
                api += $"/agents/{token.ClusterId}";
                await Docker("run", "--detach", "--name", agentName, "--network", $"container:{appName}",
                    "--group-add", socketGid,
                    "--env", "UNHOST_CONTROL_PLANE_URL=https://127.0.0.1:8443",
                    "--env", $"UNHOST_JOIN_TOKEN={token.Token}",
                    "--env", $"UNHOST_CA_CERTIFICATE={token.CaCertificateBase64}",
                    "--env", $"UNHOST_CA_FINGERPRINT={token.CaFingerprintSha256}",
                    "--env", "UNHOST_DOCKER_SOCKET=/engine/docker.sock",
                    "--mount", $"type=volume,source={socketVolume},volume-subpath=caddy-admin,target=/run/unhost-caddy",
                    "--mount", $"type=volume,source={socketVolume},target=/engine", agentImage);
                await WaitUntilAsync(async () =>
                {
                    using var ping = await client.PostAsync(api + "/ping", null);
                    return ping.IsSuccessStatusCode;
                }, TimeSpan.FromSeconds(30), "Remote agent did not connect.");
            }

            // Initialize Swarm via UnHost, which provisions real caddy:2-alpine.
            var init = await client.PostAsJsonAsync(api + (agentImage is null ? "/docker/init" : "/swarm/init"), new { advertiseAddress = dindIp });
            Assert.True(init.IsSuccessStatusCode, await init.Content.ReadAsStringAsync());

            var cluster = await client.GetFromJsonAsync<LocalClusterResponse>(api + (agentImage is null ? "/docker/cluster" : "/cluster"));
            Assert.NotNull(cluster);
            Assert.True(cluster!.Imported);
            Assert.True(cluster.IngressReady);
            Assert.NotNull(cluster.SwarmId);
            var swarmId = cluster.SwarmId!;

            // Verify Caddy has no Docker socket mounted and uses Swarm-scoped persistent volumes.
            var caddyMounts = await Dind(dindName, "service", "inspect", "--format", "{{json .Spec.TaskTemplate.ContainerSpec.Mounts}}", "unhost-caddy");
            Assert.DoesNotContain("docker.sock", caddyMounts, StringComparison.OrdinalIgnoreCase);
            Assert.Contains($"unhost-caddy-data-{swarmId}", caddyMounts, StringComparison.Ordinal);
            Assert.Contains($"unhost-caddy-config-{swarmId}", caddyMounts, StringComparison.Ordinal);

            // Deploy a real web application on port 8080 using caddy:2-alpine as a lightweight HTTP responder.
            var createApp = await client.PostAsJsonAsync($"{api}/docker/service?swarmId={Uri.EscapeDataString(swarmId)}", new
            {
                name = "hello",
                kind = "web",
                taskTemplate = new
                {
                    containerSpec = new
                    {
                        image = "caddy:2-alpine",
                        args = new[] { "caddy", "respond", "--listen", ":8080", "--body", "hello-unhost" }
                    }
                }
            });
            Assert.True(createApp.IsSuccessStatusCode, await createApp.Content.ReadAsStringAsync());

            // Publish the web app on an internal hostname so Caddy issues a real TLS certificate via its internal CA.
            const string hostname = "hello.localhost";
            var publish = await client.PostAsJsonAsync($"{api}/caddy?swarmId={Uri.EscapeDataString(swarmId)}", new
            {
                name = "hello",
                port = 8080,
                hostname
            });
            Assert.True(publish.StatusCode == HttpStatusCode.NoContent, await publish.Content.ReadAsStringAsync());

            using var rootCa = await WaitForCaddyRootCaAsync(dindName, TimeSpan.FromSeconds(45));
            await WaitUntilAsync(() => ProbeHttpsAsync(httpsPort, hostname, rootCa, "hello-unhost"),
                TimeSpan.FromSeconds(45), "Caddy did not serve verified HTTPS traffic for hello.localhost.");

            // Only the test client trusts Caddy's private CA. The API or agent should explain its rejection.
            using var statusResponse = await client.GetAsync($"{api}/caddy/hello?swarmId={Uri.EscapeDataString(swarmId)}");
            Assert.Equal(HttpStatusCode.OK, statusResponse.StatusCode);
            using var statusJson = await System.Text.Json.JsonDocument.ParseAsync(await statusResponse.Content.ReadAsStreamAsync());
            Assert.True(statusJson.RootElement.GetProperty("configured").GetBoolean());
            Assert.Equal(hostname, statusJson.RootElement.GetProperty("hostname").GetString());
            Assert.Equal(8080, statusJson.RootElement.GetProperty("port").GetInt32());

            Assert.Contains("root CA", statusJson.RootElement.GetProperty("certificateError").GetString());

            if (agentImage is not null)
            {
                // Write after the SSE handshake so a snapshot cannot satisfy this check.
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                using var logs = await client.GetAsync($"{api}/docker/service/hello/logs?swarmId={swarmId}&tail=0",
                    HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                logs.EnsureSuccessStatusCode();
                using var reader = new StreamReader(await logs.Content.ReadAsStreamAsync(timeout.Token));
                Assert.Equal("event: ready", await reader.ReadLineAsync(timeout.Token));
                var task = (await Dind(dindName, "ps", "--filter", "label=com.docker.swarm.service.name=hello",
                    "--format", "{{.ID}}")).Trim();
                await Dind(dindName, "exec", task, "sh", "-c", "echo remote-stream-ready > /proc/1/fd/1");
                string? line;
                do { line = await reader.ReadLineAsync(timeout.Token); }
                while (line is not null && !line.Contains("remote-stream-ready"));
                Assert.NotNull(line);
            }

            // Stop the UnHost control plane and verify Caddy keeps serving established routes and certificates.
            await Docker("stop", appName);
            Assert.True(await ProbeHttpsAsync(httpsPort, hostname, rootCa, "hello-unhost"));

            // Force-restart Caddy while UnHost is still stopped and verify --resume restores routes and certificates.
            await Dind(dindName, "service", "update", "--force", "unhost-caddy");
            await WaitUntilAsync(() => ProbeHttpsAsync(httpsPort, hostname, rootCa, "hello-unhost"),
                TimeSpan.FromSeconds(45), "Caddy did not resume verified HTTPS serving after restart while UnHost was stopped.");
        }
        catch when (agentImage is not null)
        {
            foreach (var name in new[] { agentName, appName })
            {
                try { output.WriteLine(await Docker("logs", "--tail", "35", name)); }
                catch (Exception error) { output.WriteLine(error.Message); }
            }
            throw;
        }
        finally
        {
            if (agentImage is not null)
            {
                try { await Docker("rm", "--force", agentName); }
                catch (Exception error) { output.WriteLine(error.Message); }
            }
            foreach (var args in new[]
            {
                new[] { "rm", "--force", appName },
                new[] { "rm", "--force", "--volumes", dindName },
                new[] { "volume", "rm", dataVolume },
                new[] { "volume", "rm", socketVolume },
            })
            {
                try { await Docker(args); }
                catch (Exception error) { output.WriteLine(error.Message); }
            }
            try { if (Directory.Exists(secretDir)) Directory.Delete(secretDir, recursive: true); }
            catch (Exception error) { output.WriteLine(error.Message); }
        }
    }

    private static async Task<X509Certificate2> WaitForCaddyRootCaAsync(string dindName, TimeSpan timeout)
    {
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < timeout)
        {
            try
            {
                var containerId = (await Dind(dindName, "ps", "-q", "--filter", "name=unhost-caddy")).Trim().Split('\n')[0].Trim();
                if (!string.IsNullOrWhiteSpace(containerId))
                {
                    var pem = await Dind(dindName, "exec", containerId, "cat", "/data/caddy/pki/authorities/local/root.crt");
                    if (pem.Contains("BEGIN CERTIFICATE", StringComparison.Ordinal))
                        return X509Certificate2.CreateFromPem(pem);
                }
            }
            catch
            {
                // Caddy may still be generating its local CA.
            }
            await Task.Delay(500);
        }
        throw new TimeoutException("Caddy local root CA certificate was not generated in time.");
    }

    private static async Task<bool> ProbeHttpsAsync(int httpsPort, string hostname, X509Certificate2 rootCa, string expectedBody)
    {
        using var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            AllowAutoRedirect = false,
            ConnectCallback = async (_, token) =>
            {
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    await socket.ConnectAsync(IPAddress.Loopback, httpsPort, token);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            },
            SslOptions = new SslClientAuthenticationOptions
            {
                TargetHost = hostname,
                RemoteCertificateValidationCallback = (_, certificate, chain, errors) =>
                {
                    if (certificate is null || chain is null) return false;
                    if (errors == SslPolicyErrors.None) return true;
                    if ((errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != 0) return false;
                    using var customChain = new X509Chain();
                    customChain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                    customChain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                    customChain.ChainPolicy.CustomTrustStore.Add(rootCa);
                    foreach (var element in chain.ChainElements)
                        customChain.ChainPolicy.ExtraStore.Add(element.Certificate);
                    return customChain.Build(new X509Certificate2(certificate));
                }
            }
        };
        using var probeClient = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
        try
        {
            using var response = await probeClient.GetAsync($"https://{hostname}/");
            if (!response.IsSuccessStatusCode) return false;
            var body = await response.Content.ReadAsStringAsync();
            return body.Contains(expectedBody, StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private static Task<string> Dind(string dindName, params string[] arguments) =>
        Docker(["exec", dindName, "docker", "--host", "unix:///engine/docker.sock", .. arguments]);

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, TimeSpan timeout, string message)
    {
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < timeout)
        {
            if (await condition())
                return;
            await Task.Delay(500);
        }
        throw new TimeoutException(message);
    }

    private static async Task<string> Docker(params string[] arguments)
    {
        var info = new ProcessStartInfo("docker")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Docker failed to start.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }
        var result = await stdout;
        var errors = await stderr;
        if (process.ExitCode != 0) throw new InvalidOperationException($"docker {arguments[0]} failed: {errors}\n{result}");
        return result + errors;
    }
}
