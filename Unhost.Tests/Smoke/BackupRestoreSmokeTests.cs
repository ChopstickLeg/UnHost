using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Unhost.Application.Models.DTO.Response;
using Xunit.Abstractions;

namespace Unhost.Tests.Smoke;

[Trait("Category", "Smoke")]
public sealed class BackupRestoreSmokeTests(ITestOutputHelper output)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task ControlPlaneBackupAndRestore_RecoversOnReplacementHostWithoutDuplicatesOrRouteInterruption()
    {
        var image = Environment.GetEnvironmentVariable("UNHOST_SMOKE_IMAGE")
            ?? throw new InvalidOperationException("Set UNHOST_SMOKE_IMAGE to the locally built Native AOT image. Use Category!=Smoke for tests without Docker.");

        var agentImage = Environment.GetEnvironmentVariable("UNHOST_SMOKE_AGENT_IMAGE");
        var suffix = Guid.NewGuid().ToString("N")[..12];
        var netName = $"unhost-bknet-{suffix}";
        var s3Name = $"unhost-s3-{suffix}";
        var dindName = $"unhost-dind-{suffix}";
        var app1Name = $"unhost-app1-{suffix}";
        var app2Name = $"unhost-app2-{suffix}";
        var agentName = $"unhost-agent-{suffix}";
        var socketVolume = $"{dindName}-engine";
        var data1Volume = $"{app1Name}-data";
        var data2Volume = $"{app2Name}-data";
        var s3Volume = $"{s3Name}-data";
        var secretDir = Path.Combine(Path.GetTempPath(), "unhost-backup-smoke-secrets", suffix);
        Directory.CreateDirectory(secretDir);

        var bootstrap1 = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var bootstrap2 = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var secret1Path = Path.Combine(secretDir, "bootstrap1.txt");
        var secret2Path = Path.Combine(secretDir, "bootstrap2.txt");
        await File.WriteAllTextAsync(secret1Path, bootstrap1);
        await File.WriteAllTextAsync(secret2Path, bootstrap2);

        const string s3AccessKey = "unhostaccess";
        const string s3SecretKey = "unhostsecretkey12345";
        const string backupPassphrase = "smoke-test-backup-passphrase-2026!";
        const string operatorEmail = "backup-ops@example.com";
        const string operatorPassword = "Backup-Smoke-Password123!";
        const string hostname = "backup-hello.localhost";

        using var client1 = new HttpClient(new HttpClientHandler { UseCookies = false, UseProxy = false, AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(45)
        };
        using var client2 = new HttpClient(new HttpClientHandler { UseCookies = false, UseProxy = false, AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(45)
        };

        try
        {
            await Docker("network", "create", netName);
            await Docker("volume", "create", socketVolume);
            await Docker("volume", "create", s3Volume);

            // 1. Start real S3-compatible server (VersityGW) on the shared network with two pre-created buckets.
            await Docker("run", "--rm",
                "--mount", $"type=volume,source={s3Volume},target=/s3data",
                "alpine:3.21", "sh", "-c", "mkdir -p /s3data/unhost-backups /s3data/unhost-backups-dr");

            await Docker("run", "--detach", "--name", s3Name, "--network", netName,
                "--mount", $"type=volume,source={s3Volume},target=/s3data",
                "versity/versitygw:latest",
                "--access", s3AccessKey,
                "--secret", s3SecretKey,
                "--region", "us-east-1",
                "--port", ":7070",
                "posix", "--nometa", "/s3data");

            // 2. Start real DinD Swarm engine.
            await Docker("run", "--detach", "--privileged", "--name", dindName, "--network", netName,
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

            var dindIp = (await Docker("inspect", "--format", $"{{{{(index .NetworkSettings.Networks \"{netName}\").IPAddress}}}}", dindName)).Trim();
            var httpsPort = int.Parse((await Docker("port", dindName, "443/tcp")).Trim().Split(':')[^1],
                System.Globalization.CultureInfo.InvariantCulture);
            var socketGid = (await Docker("exec", dindName, "stat", "-c", "%g", "/engine/docker.sock")).Trim();
            var s3Endpoint = $"http://{s3Name}:7070";

            // 3. Start original Native AOT UnHost control plane.
            await Docker("run", "--detach", "--name", app1Name,
                "--network", netName, "--network-alias", "control-plane",
                "--publish", "127.0.0.1::8080",
                "--group-add", socketGid,
                "--env", "UnHost__BootstrapSecretFile=/run/secrets/bootstrap",
                "--env", "UnHost__AgentGrpcHostnames=control-plane",
                "--env", agentImage is null ? "UnHost__DockerSocketPath=/engine/docker.sock" : "UnHost__DockerSocketPath=/unused.sock",
                "--env", "UnHost__CaddyAdminSocket=/engine/caddy-admin/admin.sock",
                "--mount", $"type=volume,source={data1Volume},target=/data",
                "--mount", $"type=volume,source={socketVolume},target=/engine",
                "--mount", $"type=bind,source={secret1Path},target=/run/secrets/bootstrap,readonly",
                image);

            var port1 = int.Parse((await Docker("port", app1Name, "8080/tcp")).Trim().Split(':')[^1],
                System.Globalization.CultureInfo.InvariantCulture);
            client1.BaseAddress = new Uri($"http://127.0.0.1:{port1}");

            await WaitForStatusAsync(client1, expectedSetupComplete: false, TimeSpan.FromSeconds(45));

            Assert.Equal(HttpStatusCode.Created,
                (await client1.PostAsJsonAsync("/api/auth/setup", new { email = operatorEmail, password = operatorPassword, bootstrapSecret = bootstrap1 })).StatusCode);
            var login1 = await client1.PostAsJsonAsync("/api/auth/login", new { email = operatorEmail, password = operatorPassword, isPersistent = false });
            Assert.Equal(HttpStatusCode.OK, login1.StatusCode);
            var cookie1 = Assert.Single(login1.Headers.GetValues("Set-Cookie")).Split(';')[0];
            client1.DefaultRequestHeaders.Add("Cookie", cookie1);

            var api = "/api";
            if (agentImage is not null)
            {
                using var issue = await client1.PostAsJsonAsync("/api/agents/tokens", new { label = "smoke-backup", controlPlaneUrl = "https://control-plane:8443" });
                issue.EnsureSuccessStatusCode();
                var token = await issue.Content.ReadFromJsonAsync<Unhost.API.Endpoints.AgentJoinTokenResponse>(JsonOptions)
                    ?? throw new InvalidOperationException("Missing agent token");
                api += $"/agents/{token.ClusterId}";

                await Docker("run", "--detach", "--name", agentName, "--network", netName,
                    "--group-add", socketGid,
                    "--env", "UNHOST_CONTROL_PLANE_URL=https://control-plane:8443",
                    "--env", $"UNHOST_JOIN_TOKEN={token.Token}",
                    "--env", $"UNHOST_CA_CERTIFICATE={token.CaCertificateBase64}",
                    "--env", $"UNHOST_CA_FINGERPRINT={token.CaFingerprintSha256}",
                    "--env", "UNHOST_DOCKER_SOCKET=/engine/docker.sock",
                    "--mount", $"type=volume,source={socketVolume},volume-subpath=caddy-admin,target=/run/unhost-caddy",
                    "--mount", $"type=volume,source={socketVolume},target=/engine",
                    agentImage);

                await WaitUntilAsync(async () =>
                {
                    using var ping = await client1.PostAsync(api + "/ping", null);
                    return ping.IsSuccessStatusCode;
                }, TimeSpan.FromSeconds(30), "Remote agent did not connect to original control plane.");
            }

            // 4. Initialize Swarm, deploy web app, publish HTTPS route, and verify traffic.
            var init = await client1.PostAsJsonAsync(api + (agentImage is null ? "/docker/init" : "/swarm/init"), new { advertiseAddress = dindIp });
            Assert.True(init.IsSuccessStatusCode, await init.Content.ReadAsStringAsync());

            var cluster1 = await client1.GetFromJsonAsync<LocalClusterResponse>(api + (agentImage is null ? "/docker/cluster" : "/cluster"), JsonOptions);
            Assert.NotNull(cluster1);
            Assert.True(cluster1!.Imported);
            Assert.True(cluster1.IngressReady);
            var swarmId = cluster1.SwarmId!;

            var createApp = await client1.PostAsJsonAsync($"{api}/docker/service?swarmId={Uri.EscapeDataString(swarmId)}", new
            {
                name = "hello",
                kind = "web",
                taskTemplate = new
                {
                    containerSpec = new
                    {
                        image = "caddy:2-alpine",
                        args = new[] { "caddy", "respond", "--listen", ":8080", "--body", "hello-backup-unhost" }
                    }
                }
            });
            Assert.True(createApp.IsSuccessStatusCode, await createApp.Content.ReadAsStringAsync());
            var originalServiceId = (await Dind(dindName, "service", "inspect", "--format", "{{.ID}}", "hello")).Trim();

            var publish = await client1.PostAsJsonAsync($"{api}/caddy?swarmId={Uri.EscapeDataString(swarmId)}", new
            {
                name = "hello",
                port = 8080,
                hostname
            });
            Assert.Equal(HttpStatusCode.NoContent, publish.StatusCode);

            using var rootCa = await WaitForCaddyRootCaAsync(dindName, TimeSpan.FromSeconds(45));
            await WaitUntilAsync(() => ProbeHttpsAsync(httpsPort, hostname, rootCa, "hello-backup-unhost"),
                TimeSpan.FromSeconds(45), "Caddy did not serve verified HTTPS traffic before backup.");

            // 5. Connect TWO real S3 backup locations (tested live against VersityGW) and export encrypted backup.
            using var testS3 = await client1.PostAsJsonAsync("/api/backups/s3/test", new
            {
                bucket = "unhost-backups",
                region = "us-east-1",
                endpointUrl = s3Endpoint,
                prefix = "smoke/prod",
                accessKeyId = s3AccessKey,
                secretAccessKey = s3SecretKey,
                forcePathStyle = true
            });
            Assert.True(testS3.StatusCode == HttpStatusCode.OK, await testS3.Content.ReadAsStringAsync());

            using var createLoc1 = await client1.PostAsJsonAsync("/api/backups/locations", new
            {
                name = "Primary S3",
                bucket = "unhost-backups",
                region = "us-east-1",
                endpointUrl = s3Endpoint,
                prefix = "smoke/prod",
                accessKeyId = s3AccessKey,
                secretAccessKey = s3SecretKey,
                forcePathStyle = true
            });
            Assert.True(createLoc1.StatusCode == HttpStatusCode.Created, await createLoc1.Content.ReadAsStringAsync());
            var loc1 = (await createLoc1.Content.ReadFromJsonAsync<BackupLocationResponse>(JsonOptions))!;

            using var createLoc2 = await client1.PostAsJsonAsync("/api/backups/locations", new
            {
                name = "DR S3",
                bucket = "unhost-backups-dr",
                region = "us-east-1",
                endpointUrl = s3Endpoint,
                prefix = "smoke/dr",
                accessKeyId = s3AccessKey,
                secretAccessKey = s3SecretKey,
                forcePathStyle = true
            });
            Assert.True(createLoc2.StatusCode == HttpStatusCode.Created, await createLoc2.Content.ReadAsStringAsync());

            using var exportResp = await client1.PostAsJsonAsync($"/api/backups/locations/{loc1.Id}/export", new
            {
                passphrase = backupPassphrase
            });
            Assert.True(exportResp.StatusCode == HttpStatusCode.OK, await exportResp.Content.ReadAsStringAsync());
            var exported = (await exportResp.Content.ReadFromJsonAsync<ExportBackupResponse>(JsonOptions))!;
            Assert.EndsWith(".uhbk", exported.ObjectKey, StringComparison.Ordinal);

            // 6. Destroy the original control plane container and its persistent volume completely.
            await Docker("rm", "--force", app1Name);
            await Docker("volume", "rm", data1Volume);

            // Verify live HTTPS route stays up with the control plane completely destroyed.
            Assert.True(await ProbeHttpsAsync(httpsPort, hostname, rootCa, "hello-backup-unhost"));

            // 7. Start a brand-new replacement Native AOT container with --restart unless-stopped and empty volume.
            // Bind an explicit host loopback port (matching install.sh) so the port stays fixed across auto-restart.
            var port2 = ReserveFreeLoopbackPort();
            await Docker("run", "--detach", "--restart", "unless-stopped", "--name", app2Name,
                "--network", netName, "--network-alias", "control-plane",
                "--publish", $"127.0.0.1:{port2}:8080",
                "--group-add", socketGid,
                "--env", "UnHost__BootstrapSecretFile=/run/secrets/bootstrap",
                "--env", "UnHost__AgentGrpcHostnames=control-plane",
                "--env", agentImage is null ? "UnHost__DockerSocketPath=/engine/docker.sock" : "UnHost__DockerSocketPath=/unused.sock",
                "--env", "UnHost__CaddyAdminSocket=/engine/caddy-admin/admin.sock",
                "--mount", $"type=volume,source={data2Volume},target=/data",
                "--mount", $"type=volume,source={socketVolume},target=/engine",
                "--mount", $"type=bind,source={secret2Path},target=/run/secrets/bootstrap,readonly",
                image);

            client2.BaseAddress = new Uri($"http://127.0.0.1:{port2}");

            await WaitForStatusAsync(client2, expectedSetupComplete: false, TimeSpan.FromSeconds(45));

            // 8. List snapshots from real S3 and restore onto the replacement host.
            using var snapResp = await client2.PostAsJsonAsync("/api/backups/restore/snapshots", new
            {
                bootstrapSecret = bootstrap2,
                bucket = "unhost-backups",
                region = "us-east-1",
                endpointUrl = s3Endpoint,
                prefix = "smoke/prod",
                accessKeyId = s3AccessKey,
                secretAccessKey = s3SecretKey,
                forcePathStyle = true
            });
            Assert.True(snapResp.StatusCode == HttpStatusCode.OK, await snapResp.Content.ReadAsStringAsync());
            var snapshots = await snapResp.Content.ReadFromJsonAsync<BackupSnapshotResponse[]>(JsonOptions);
            Assert.Equal(exported.ObjectKey, Assert.Single(snapshots!).Key);

            using var restoreResp = await client2.PostAsJsonAsync("/api/backups/restore", new
            {
                bootstrapSecret = bootstrap2,
                bucket = "unhost-backups",
                region = "us-east-1",
                endpointUrl = s3Endpoint,
                prefix = "smoke/prod",
                accessKeyId = s3AccessKey,
                secretAccessKey = s3SecretKey,
                forcePathStyle = true,
                objectKey = exported.ObjectKey,
                passphrase = backupPassphrase
            });
            Assert.True(restoreResp.StatusCode == HttpStatusCode.Accepted, await restoreResp.Content.ReadAsStringAsync());

            // Wait for Docker's restart policy to restart app2Name into setupComplete == true.
            await WaitForStatusAsync(client2, expectedSetupComplete: true, TimeSpan.FromSeconds(45));

            // 9. Verify restored operator access, saved S3 credentials, Swarm reconnect, zero duplicates, and uninterrupted HTTPS!
            Assert.Equal(HttpStatusCode.Forbidden,
                (await client2.PostAsJsonAsync("/api/auth/setup", new { email = "new@example.com", password = operatorPassword, bootstrapSecret = bootstrap2 })).StatusCode);

            var login2 = await client2.PostAsJsonAsync("/api/auth/login", new { email = operatorEmail, password = operatorPassword, isPersistent = false });
            Assert.Equal(HttpStatusCode.OK, login2.StatusCode);
            var cookie2 = Assert.Single(login2.Headers.GetValues("Set-Cookie")).Split(';')[0];
            client2.DefaultRequestHeaders.Add("Cookie", cookie2);

            var restoredLocations = await client2.GetFromJsonAsync<BackupLocationResponse[]>("/api/backups/locations", JsonOptions);
            Assert.Equal(2, restoredLocations!.Length);
            foreach (var savedLoc in restoredLocations)
            {
                using var retest = await client2.PostAsync($"/api/backups/locations/{savedLoc.Id}/test", null);
                Assert.True(retest.StatusCode == HttpStatusCode.OK, await retest.Content.ReadAsStringAsync());
            }

            if (agentImage is not null)
            {
                await WaitUntilAsync(async () =>
                {
                    using var ping = await client2.PostAsync(api + "/ping", null);
                    return ping.IsSuccessStatusCode;
                }, TimeSpan.FromSeconds(45), "Remote agent did not reconnect to replacement control plane automatically.");
            }

            var cluster2 = await client2.GetFromJsonAsync<LocalClusterResponse>(api + (agentImage is null ? "/docker/cluster" : "/cluster"), JsonOptions);
            Assert.NotNull(cluster2);
            Assert.True(cluster2!.Imported);
            Assert.Equal(swarmId, cluster2.SwarmId);
            Assert.True(cluster2.IngressReady);

            // Manage the existing service (scale to 2 replicas) and verify no duplicates and uninterrupted HTTPS.
            var services = await client2.GetFromJsonAsync<ServiceListItemResponse[]>($"{api}/docker/services?swarmId={Uri.EscapeDataString(swarmId)}", JsonOptions);
            var hello = Assert.Single(services!, s => s.Name == "hello");
            Assert.Equal(originalServiceId, hello.Id);

            using var scaleResp = await client2.PostAsJsonAsync(
                $"{api}/docker/service/{Uri.EscapeDataString(hello.Id)}/scale?swarmId={Uri.EscapeDataString(swarmId)}",
                new { replicas = 2 });
            Assert.True(scaleResp.StatusCode == HttpStatusCode.NoContent, await scaleResp.Content.ReadAsStringAsync());

            var swarmServicesAfter = (await Dind(dindName, "service", "ls", "--format", "{{.ID}} {{.Name}}")).Trim()
                .Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(2, swarmServicesAfter.Length);
            Assert.Single(swarmServicesAfter, line => line.EndsWith(" hello", StringComparison.Ordinal));
            Assert.Equal(originalServiceId, (await Dind(dindName, "service", "inspect", "--format", "{{.ID}}", "hello")).Trim());

            Assert.True(await ProbeHttpsAsync(httpsPort, hostname, rootCa, "hello-backup-unhost"));
        }
        catch
        {
            foreach (var name in new[] { app1Name, app2Name, agentName, s3Name })
            {
                try { output.WriteLine($"=== LOGS {name} ===\n" + await Docker("logs", "--tail", "40", name)); }
                catch (Exception error) { output.WriteLine(error.Message); }
            }
            throw;
        }
        finally
        {
            foreach (var args in new[]
            {
                new[] { "rm", "--force", agentName },
                new[] { "rm", "--force", app1Name },
                new[] { "rm", "--force", app2Name },
                new[] { "rm", "--force", s3Name },
                new[] { "rm", "--force", "--volumes", dindName },
                new[] { "volume", "rm", data1Volume },
                new[] { "volume", "rm", data2Volume },
                new[] { "volume", "rm", socketVolume },
                new[] { "volume", "rm", s3Volume },
                new[] { "network", "rm", netName },
            })
            {
                try { await Docker(args); }
                catch (Exception error) { output.WriteLine(error.Message); }
            }

            try { if (Directory.Exists(secretDir)) Directory.Delete(secretDir, recursive: true); }
            catch (Exception error) { output.WriteLine(error.Message); }
        }
    }

    private static int ReserveFreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task WaitForStatusAsync(HttpClient client, bool expectedSetupComplete, TimeSpan timeout)
    {
        await WaitUntilAsync(async () =>
        {
            try
            {
                using var response = await client.GetAsync("/api/status");
                if (response.StatusCode != HttpStatusCode.OK) return false;
                var status = await response.Content.ReadFromJsonAsync<StatusResponse>(JsonOptions);
                return status is not null && status.SetupComplete == expectedSetupComplete;
            }
            catch
            {
                return false;
            }
        }, timeout, $"UnHost container did not report setupComplete={expectedSetupComplete} in time.");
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
