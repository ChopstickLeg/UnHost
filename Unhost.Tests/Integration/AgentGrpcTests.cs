extern alias AgentApp;

using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using AgentApp::Unhost.Agent;
using Unhost.Agent.V1;
using Unhost.API.Agents;
using Unhost.Application;
using Unhost.Caddy;
using Unhost.Database;
using Unhost.Docker;

namespace Unhost.Tests.Integration;

public sealed class AgentGrpcTests
{
    [Fact]
    public async Task Remote_workspace_deploys_and_publishes_only_on_the_selected_swarm()
    {
        await using var engine = await DockerApiTests.Engine.StartAsync("active", manager: true);
        await using var server = await TestGrpcControlPlane.StartAsync();
        using var agentDir = new TempDirectory();
        using var docker = new DockerService(engine.SocketPath);
        using var caddy = CaddyService.ConnectToSocket(engine.SocketPath);
        var token = await server.CreateTokenAsync();
        var runner = CreateRunner(server, agentDir.Path, token.Token,
            new AgentCommandHandler(docker, caddy));
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var running = runner.RunAsync(ct: cts.Token);
        try
        {
            while (!server.Sessions.TryGet(token.ClusterId, out _))
                await Task.Delay(50, cts.Token);

            using var factory = new ApiFactory { DeploymentPollIntervalMs = 60_000 };
            using var api = factory.WithWebHostBuilder(builder =>
                builder.ConfigureServices(services => services.AddSingleton(server.Sessions)));
            using (var seedScope = api.Services.CreateScope())
            {
                var store = seedScope.ServiceProvider.GetRequiredService<IAgentEnrollmentStore>();
                await store.RecordEnrollmentAsync(token.ClusterId, "remote-test", "0.1.0-test", "TESTSERIAL", DateTimeOffset.UtcNow.AddDays(90));
            }
            using var client = api.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
            await DockerApiTests.SignInAsync(client);
            var path = $"/api/agents/{token.ClusterId}";
            const string scope = "?swarmId=swarm-test";
            var deployment = new { name = "web", image = "registry.example.com:5000/team/web@" + DockerApiTests.ImageDigest };
            using var stale = await client.PostAsJsonAsync(path + "/docker/service?swarmId=other", deployment);
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
            Assert.Equal(0, engine.CreateCount);
            using var staleIngress = await client.PostAsync(path + "/ingress/setup?swarmId=other", null);
            Assert.Equal(HttpStatusCode.Conflict, staleIngress.StatusCode);
            using var staleLogs = await client.GetAsync(path + "/docker/service/service-test/logs?swarmId=other&tail=0");
            Assert.Equal(HttpStatusCode.Conflict, staleLogs.StatusCode);
            using var unownedJoin = await client.GetAsync(path + "/swarm/join-commands");
            Assert.Equal(HttpStatusCode.Conflict, unownedJoin.StatusCode);
            using (var checkScope = api.Services.CreateScope())
            {
                var enrollmentStore = checkScope.ServiceProvider.GetRequiredService<IAgentEnrollmentStore>();
                var swarmStore = checkScope.ServiceProvider.GetRequiredService<ILocalSwarmStore>();
                var agentRecord = Assert.Single(await enrollmentStore.ListEnrolledAsync());
                Assert.Null(agentRecord.SwarmId);
                Assert.False(await swarmStore.ContainsAsync("other", CancellationToken.None, isRemote: null));
            }
            using var setup = await client.PostAsync(path + "/ingress/setup", null);
            Assert.True(setup.IsSuccessStatusCode, await setup.Content.ReadAsStringAsync());
            using var mismatchJoin = await client.GetAsync(path + "/swarm/join-commands?swarmId=other");
            Assert.Equal(HttpStatusCode.Conflict, mismatchJoin.StatusCode);
            using var ownedJoin = await client.GetAsync(path + "/swarm/join-commands" + scope);
            Assert.Equal(HttpStatusCode.OK, ownedJoin.StatusCode);
            Assert.True(ownedJoin.Headers.CacheControl?.NoStore);
            using var create = await client.PostAsJsonAsync(path + "/docker/service" + scope, deployment);
            Assert.True(create.IsSuccessStatusCode, await create.Content.ReadAsStringAsync());
            await VerifyLogStreamAsync(engine, client, path, scope, cts.Token);
            var list = await client.GetStringAsync(path + "/docker/services" + scope);
            Assert.Contains("\"managed\":true", list);
            using var publish = await client.PostAsJsonAsync(path + "/caddy" + scope,
                new { name = "web", hostname = "remote.example.com", port = 8080, serviceId = "service-test" });
            Assert.True(publish.IsSuccessStatusCode, await publish.Content.ReadAsStringAsync());
            Assert.NotNull(engine.IngressRoute);
            using var remove = await client.DeleteAsync(path + "/caddy/web" + scope + "&serviceId=service-test");
            Assert.Equal(HttpStatusCode.NoContent, remove.StatusCode);
            Assert.Null(engine.IngressRoute);
        }
        finally
        {
            cts.Cancel();
            await running;
        }
    }

    private static async Task VerifyLogStreamAsync(DockerApiTests.Engine engine, HttpClient client,
        string path, string scope, CancellationToken cancellation)
    {
        var logPath = path + "/docker/service/service-test/logs" + scope + "&tail=0";
        engine.LogFailureStatus = 500;
        using var unsupported = await client.GetAsync(logPath, cancellation);
        Assert.Equal(HttpStatusCode.NotImplemented, unsupported.StatusCode);
        engine.LogFailureStatus = null;
        var writeLog = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.LiveLogs = async context =>
        {
            Assert.Equal("true", context.Request.Query["follow"].ToString());
            Assert.Equal("0", context.Request.Query["tail"].ToString());
            await context.Response.Body.FlushAsync();
            await writeLog.Task.WaitAsync(cancellation);
            await context.Response.WriteAsync("live output\n");
            await context.Response.Body.FlushAsync();
            using var registration = context.RequestAborted.Register(() => closed.TrySetResult());
            await closed.Task.WaitAsync(cancellation);
        };
        using (var logs = await client.GetAsync(logPath, HttpCompletionOption.ResponseHeadersRead, cancellation))
        {
            logs.EnsureSuccessStatusCode();
            using var reader = new StreamReader(await logs.Content.ReadAsStreamAsync(cancellation));
            Assert.Equal("event: ready", await reader.ReadLineAsync(cancellation));
            using var ping = await client.PostAsync(path + "/ping", null, cancellation);
            ping.EnsureSuccessStatusCode();
            writeLog.SetResult();
            string? line;
            do { line = await reader.ReadLineAsync(cancellation); }
            while (line is not null && !line.Contains("live output"));
            Assert.NotNull(line);
        }
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(8));
    }

    [Fact]
    public async Task Agent_enrolls_with_pinned_ca_connects_over_mtls_and_handles_ping()
    {
        await using var server = await TestGrpcControlPlane.StartAsync();
        using var agentDir = new TempDirectory();

        var token = await server.CreateTokenAsync("staging");
        var runner = CreateRunner(server, agentDir.Path, token.Token);

        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var runTask = runner.RunAsync(onConnected: () => connected.TrySetResult(), ct: cts.Token);

        await connected.Task.WaitAsync(cts.Token);

        AgentSession? session = null;
        for (var i = 0; i < 40; i++)
        {
            if (server.Sessions.TryGet(token.ClusterId, out session) && !string.IsNullOrWhiteSpace(session?.Hostname))
            {
                break;
            }
            await Task.Delay(50, cts.Token);
        }

        Assert.NotNull(session);
        Assert.Equal(token.ClusterId, session.ClusterId);
        Assert.Equal("0.1.0-test", session.AgentVersion);

        var reply = await session.SendCommandAsync(
            new ControlMessage { Ping = new PingRequest { UnixTimeMs = 12345 } },
            TimeSpan.FromSeconds(5),
            cts.Token);

        Assert.Equal(AgentMessage.PayloadOneofCase.Pong, reply.PayloadCase);
        Assert.True(reply.Pong.UnixTimeMs > 0);

        // Verify enrollment was persisted in SQLite.
        var enrolled = await server.ListEnrolledAsync();
        var record = Assert.Single(enrolled);
        Assert.Equal(token.ClusterId, record.ClusterId);
        Assert.Equal("staging", record.Label);
        Assert.Equal("0.1.0-test", record.AgentVersion);

        // Verify credentials were persisted on the agent side and can be reloaded without a join token.
        Assert.True(AgentIdentity.TryLoad(agentDir.Path, out var saved));
        Assert.NotNull(saved);
        Assert.Equal(token.ClusterId, saved.ClusterId);
        saved.Dispose();

        cts.Cancel();
        await runTask;
    }

    [Fact]
    public async Task Agent_executes_cluster_and_service_rpcs_over_mtls()
    {
        await using var server = await TestGrpcControlPlane.StartAsync();
        using var agentDir = new TempDirectory();

        using var docker = new DockerService(new FakeHttpHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/version" => JsonResponse("""{"ApiVersion":"1.47","MinAPIVersion":"1.24"}"""),
            "/v1.47/info" => JsonResponse("""{"ServerVersion":"28.0.1","Swarm":{"LocalNodeState":"active","ControlAvailable":true,"NodeID":"node-1"}}"""),
            "/v1.47/swarm" => JsonResponse("""{"ID":"swarm-remote-1","JoinTokens":{"Manager":"SWMTKN-1-mgr","Worker":"SWMTKN-1-wrk"}}"""),
            "/v1.47/nodes" => JsonResponse("""[{"ID":"node-1","Description":{"Hostname":"eu-mgr-1"},"Spec":{"Role":"manager","Availability":"active"},"Status":{"State":"ready"},"ManagerStatus":{"Addr":"10.0.0.5:2377"}}]"""),
            "/v1.47/services" => JsonResponse("""[{"ID":"svc-1","Version":{"Index":3},"Spec":{"Name":"web","TaskTemplate":{"ContainerSpec":{"Image":"nginx:alpine"}},"Mode":{"Replicated":{"Replicas":2}}}}]"""),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        }));
        using var caddy = new CaddyService(new Uri("http://localhost"), new FakeHttpHandler(_ => JsonResponse("{}")));
        var commandHandler = new AgentCommandHandler(docker, caddy);

        var token = await server.CreateTokenAsync("remote-eu");
        var runner = CreateRunner(server, agentDir.Path, token.Token, commandHandler);

        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var runTask = runner.RunAsync(onConnected: () => connected.TrySetResult(), ct: cts.Token);

        await connected.Task.WaitAsync(cts.Token);

        AgentSession? session = null;
        for (var i = 0; i < 40; i++)
        {
            if (server.Sessions.TryGet(token.ClusterId, out session))
            {
                break;
            }
            await Task.Delay(50, cts.Token);
        }

        Assert.NotNull(session);

        var statusReply = await session.SendCommandAsync(
            new ControlMessage { GetClusterStatus = new GetClusterStatusRequest { CheckIngress = false } },
            TimeSpan.FromSeconds(5),
            cts.Token);
        Assert.Equal(AgentMessage.PayloadOneofCase.ClusterStatus, statusReply.PayloadCase);
        Assert.Equal("manager", statusReply.ClusterStatus.State);
        Assert.Equal("swarm-remote-1", statusReply.ClusterStatus.SwarmId);
        Assert.Single(statusReply.ClusterStatus.Nodes);
        Assert.Equal("eu-mgr-1", statusReply.ClusterStatus.Nodes[0].Hostname);

        var joinReply = await session.SendCommandAsync(
            new ControlMessage { GetJoinCommands = new GetJoinCommandsRequest() },
            TimeSpan.FromSeconds(5),
            cts.Token);
        Assert.Equal(AgentMessage.PayloadOneofCase.JoinCommands, joinReply.PayloadCase);
        Assert.Equal("10.0.0.5:2377", joinReply.JoinCommands.AdvertiseAddress);
        Assert.Equal("SWMTKN-1-mgr", joinReply.JoinCommands.ManagerToken);
        Assert.Equal("SWMTKN-1-wrk", joinReply.JoinCommands.WorkerToken);

        // Verify disallowed proxy paths are rejected by the agent allow-list.
        var badPathReply = await session.SendCommandAsync(
            new ControlMessage
            {
                HttpProxy = new HttpProxyRequest
                {
                    Target = "docker",
                    Method = "GET",
                    PathAndQuery = "//evil.example/info"
                }
            },
            TimeSpan.FromSeconds(5),
            cts.Token);
        Assert.Equal(AgentMessage.PayloadOneofCase.Error, badPathReply.PayloadCase);
        Assert.Equal(400, badPathReply.Error.StatusCode);

        // Verify DockerService and CaddyService work directly from the control plane over HttpProxy.
        using var proxiedDocker = new DockerService(new AgentHttpMessageHandler(session, "docker"));
        var remoteSwarm = await proxiedDocker.GetSwarmAsync(cts.Token);
        Assert.Equal("swarm-remote-1", remoteSwarm.Id);
        var remoteServices = await proxiedDocker.ListServicesAsync(cts.Token);
        Assert.Single(remoteServices);
        Assert.Equal("web", remoteServices[0].Spec.Name);

        using var proxiedCaddy = new CaddyService(new Uri("http://localhost"), new AgentHttpMessageHandler(session, "caddy"));
        var caddyConfig = await proxiedCaddy.GetConfigAsync(cts.Token);
        Assert.Equal(System.Text.Json.JsonValueKind.Object, caddyConfig.ValueKind);

        // Verify certificate renewal rotates the client serial and invalidates the old cert.
        using var initialCreds = AgentIdentity.TryLoad(agentDir.Path, out var loaded) ? loaded! : throw new InvalidOperationException();
        var oldSerial = initialCreds.ClientCertificate.SerialNumber;
        using var renewedCreds = await runner.RenewCertificateAsync(initialCreds, cts.Token);
        Assert.Equal(token.ClusterId, renewedCreds.ClusterId);
        Assert.NotEqual(oldSerial, renewedCreds.ClientCertificate.SerialNumber);

        cts.Cancel();
        await runTask;
    }

    [Fact]
    public void Agent_rejects_insecure_http_control_plane_url()
    {
        Assert.Throws<InvalidOperationException>(() => AgentRunner.ValidateControlPlaneUrl("http://127.0.0.1:8443"));
        Assert.Throws<InvalidOperationException>(() => AgentRunner.ValidateControlPlaneUrl("https://user:pass@example.com:8443"));
        Assert.Throws<InvalidOperationException>(() => AgentRunner.ValidateControlPlaneUrl("https://example.com:8443/extra"));
        var valid = AgentRunner.ValidateControlPlaneUrl("https://192.168.1.10:8443");
        Assert.Equal("https", valid.Scheme);
    }

    [Fact]
    public async Task Enrollment_rejects_wrong_ca_fingerprint()
    {
        await using var server = await TestGrpcControlPlane.StartAsync();
        using var agentDir = new TempDirectory();

        var token = await server.CreateTokenAsync();
        var wrongFingerprint = new string('0', 64);
        var runner = CreateRunner(server.GrpcAddress, agentDir.Path, token.Token, wrongFingerprint);

        await Assert.ThrowsAsync<RpcException>(() => runner.EnsureEnrolledAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Enrollment_rejects_reused_join_token()
    {
        await using var server = await TestGrpcControlPlane.StartAsync();
        using var firstDir = new TempDirectory();
        using var secondDir = new TempDirectory();

        var token = await server.CreateTokenAsync();
        var first = CreateRunner(server, firstDir.Path, token.Token);
        using var creds = await first.EnsureEnrolledAsync(CancellationToken.None);
        Assert.Equal(token.ClusterId, creds.ClusterId);

        var second = CreateRunner(server, secondDir.Path, token.Token);
        var ex = await Assert.ThrowsAsync<RpcException>(() => second.EnsureEnrolledAsync(CancellationToken.None));
        Assert.Equal(StatusCode.Unauthenticated, ex.StatusCode);
    }

    [Fact]
    public async Task Connect_rejects_missing_client_certificate()
    {
        await using var server = await TestGrpcControlPlane.StartAsync();

        using var handler = new SocketsHttpHandler
        {
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, cert, _, _) =>
                    AgentIdentity.ValidateServerAgainstCa(cert, server.Ca.CaCertificate)
            }
        };
        using var channel = GrpcChannel.ForAddress(server.GrpcAddress, new GrpcChannelOptions { HttpHandler = handler });
        var client = new AgentApp::Unhost.Agent.V1.AgentControl.AgentControlClient(channel);

        using var call = client.Connect();
        var ex = await Assert.ThrowsAsync<RpcException>(() => call.ResponseStream.MoveNext(CancellationToken.None));
        Assert.Equal(StatusCode.Unauthenticated, ex.StatusCode);
    }

    [Fact]
    public async Task Connect_rejects_revoked_cluster()
    {
        await using var server = await TestGrpcControlPlane.StartAsync();
        using var agentDir = new TempDirectory();

        var token = await server.CreateTokenAsync();
        var runner = CreateRunner(server, agentDir.Path, token.Token);
        using var creds = await runner.EnsureEnrolledAsync(CancellationToken.None);

        Assert.True(await server.RevokeClusterAsync(creds.ClusterId));

        using var handler = new SocketsHttpHandler
        {
            SslOptions = new SslClientAuthenticationOptions
            {
                ClientCertificates = new X509CertificateCollection { creds.ClientCertificate },
                RemoteCertificateValidationCallback = (_, cert, _, _) =>
                    AgentIdentity.ValidateServerAgainstCa(cert, creds.CaCertificate)
            }
        };
        using var channel = GrpcChannel.ForAddress(server.GrpcAddress, new GrpcChannelOptions { HttpHandler = handler });
        var client = new AgentApp::Unhost.Agent.V1.AgentControl.AgentControlClient(channel);

        using var call = client.Connect();
        var ex = await Assert.ThrowsAsync<RpcException>(() => call.ResponseStream.MoveNext(CancellationToken.None));
        Assert.Equal(StatusCode.PermissionDenied, ex.StatusCode);
    }

    [Fact]
    public void ValidateServerAgainstCa_rejects_agent_client_cert_and_hostname_mismatch()
    {
        using var dir = new TempDirectory();
        using var ca = new AgentCertificateAuthority(dir.Path);

        // Real control-plane server cert passes when TLS reports no name mismatch.
        Assert.True(AgentIdentity.ValidateServerAgainstCa(ca.ServerCertificate, ca.CaCertificate, SslPolicyErrors.RemoteCertificateChainErrors));
        // Real control-plane server cert fails when TLS reports a hostname mismatch.
        Assert.False(AgentIdentity.ValidateServerAgainstCa(ca.ServerCertificate, ca.CaCertificate, SslPolicyErrors.RemoteCertificateChainErrors | SslPolicyErrors.RemoteCertificateNameMismatch));

        // An agent client certificate signed by the same CA must never pass as a server certificate.
        var (csrDer, _) = AgentIdentity.CreateCsr("agent-node");
        var signed = ca.SignAgentCsr(csrDer, "cluster-impostor");
        using var agentCert = X509Certificate2.CreateFromPem(signed.CertificatePem);
        Assert.False(AgentIdentity.ValidateServerAgainstCa(agentCert, ca.CaCertificate, SslPolicyErrors.RemoteCertificateChainErrors));
    }

    [Fact]
    public async Task HttpProxy_rejects_disallowed_versioned_docker_paths()
    {
        using var docker = new DockerService(new FakeHttpHandler(_ => JsonResponse("{}")));
        using var caddy = new CaddyService(new Uri("http://localhost"), new FakeHttpHandler(_ => JsonResponse("{}")));
        var handler = new AgentCommandHandler(docker, caddy);

        foreach (var blockedPath in new[]
        {
            "/v1.47/containers/create",
            "/v1.47/containers/abc/exec",
            "/v1.47/configs",
            "/v1.47/secrets_evil",
            "/v1.47/%2e%2e/containers/create",
            "/services_evil",
            "/v1.47/services#frag"
        })
        {
            var reply = await handler.HandleAsync(new AgentApp::Unhost.Agent.V1.ControlMessage
            {
                RequestId = "req-blocked",
                HttpProxy = new AgentApp::Unhost.Agent.V1.HttpProxyRequest
                {
                    Target = "docker",
                    Method = "GET",
                    PathAndQuery = blockedPath
                }
            }, CancellationToken.None);

            Assert.Equal(AgentApp::Unhost.Agent.V1.AgentMessage.PayloadOneofCase.Error, reply.PayloadCase);
            Assert.Equal(400, reply.Error.StatusCode);
            Assert.Equal("forbidden_path", reply.Error.Code);
        }

        foreach (var allowedPath in new[] { "/v1.47/services", "/v1.47/secrets", "/v1.47/secrets/create", "/v1.47/distribution/nginx/json" })
        {
            var reply = await handler.HandleAsync(new AgentApp::Unhost.Agent.V1.ControlMessage
            {
                RequestId = "req-allowed",
                HttpProxy = new AgentApp::Unhost.Agent.V1.HttpProxyRequest
                {
                    Target = "docker",
                    Method = "GET",
                    PathAndQuery = allowedPath
                }
            }, CancellationToken.None);

            Assert.Equal(AgentApp::Unhost.Agent.V1.AgentMessage.PayloadOneofCase.HttpProxy, reply.PayloadCase);
            Assert.Equal(200, reply.HttpProxy.StatusCode);
        }
    }

    [Fact]
    public void ParseAndValidateCsr_rejects_rsa_csrs()
    {
        using var dir = new TempDirectory();
        using var ca = new AgentCertificateAuthority(dir.Path);
        using var rsa = RSA.Create(2048);
        var csr = new CertificateRequest(new X500DistinguishedName("CN=rsa-agent"), rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        Assert.Throws<ArgumentException>(() => ca.ParseAndValidateCsr(csr.CreateSigningRequest()));
    }

    [Fact]
    public async Task EnsureServerHostname_dynamically_adds_san_persists_and_hot_swaps_with_chain()
    {
        using var dir = new TempDirectory();
        using (var ca = new AgentCertificateAuthority(dir.Path))
        {
            Assert.False(ca.EnsureServerHostname(""));
            Assert.False(ca.EnsureServerHostname("bad host name"));
            // Invalid DNS/IDN labels must return false and must NOT poison subsequent valid SAN additions.
            Assert.False(ca.EnsureServerHostname("foo-.com"));
            Assert.False(ca.EnsureServerHostname("xn--invalid-"));
            Assert.True(ca.EnsureServerHostname("localhost"));

            var initialSerial = ca.ServerCertificate.SerialNumber;
            Assert.True(ca.EnsureServerHostname("10.20.30.40"));
            Assert.True(ca.EnsureServerHostname("control.internal"));
            Assert.NotEqual(initialSerial, ca.ServerCertificate.SerialNumber);

            var sanExt = ca.ServerCertificate.Extensions.OfType<X509SubjectAlternativeNameExtension>().Single();
            Assert.Contains("control.internal", sanExt.EnumerateDnsNames());
            Assert.Contains(IPAddress.Parse("10.20.30.40"), sanExt.EnumerateIPAddresses());
        }

        // Reloading from disk preserves dynamically added SANs without needing env vars.
        using (var reloaded = new AgentCertificateAuthority(dir.Path))
        {
            var sanExt = reloaded.ServerCertificate.Extensions.OfType<X509SubjectAlternativeNameExtension>().Single();
            Assert.Contains("control.internal", sanExt.EnumerateDnsNames());
            Assert.Contains(IPAddress.Parse("10.20.30.40"), sanExt.EnumerateIPAddresses());
        }

        // Verify live Kestrel TLS hot-swap presents the updated SAN signed by the control-plane CA.
        // Validate against the pinned CA certificate directly so this passes on both Windows and Linux
        // (OpenSSL on Linux trims self-signed root CAs from the transmitted TLS chain).
        await using var server = await TestGrpcControlPlane.StartAsync();
        Assert.True(server.Ca.EnsureServerHostname("hot-swap.internal"));
        var uri = new Uri(server.GrpcAddress);
        using var tcp = new System.Net.Sockets.TcpClient();
        await tcp.ConnectAsync(uri.Host, uri.Port);
        var leafValidAgainstCa = false;
        var presentedHasHotSwapSan = false;
        await using var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false, (_, cert, _, sslErrors) =>
        {
            if (cert is not null)
            {
                using var leaf = X509CertificateLoader.LoadCertificate(cert.GetRawCertData());
                var san = leaf.Extensions.OfType<X509SubjectAlternativeNameExtension>().SingleOrDefault();
                presentedHasHotSwapSan = san is not null && san.EnumerateDnsNames().Contains("hot-swap.internal");
                leafValidAgainstCa = AgentIdentity.ValidateServerAgainstCa(cert, server.Ca.CaCertificate, sslErrors);
            }
            return true;
        });
        await ssl.AuthenticateAsClientAsync("localhost");
        Assert.True(presentedHasHotSwapSan);
        Assert.True(leafValidAgainstCa);
    }

    [Fact]
    public async Task Renew_activates_new_cert_on_connect_and_rejects_old_cert()
    {
        await using var server = await TestGrpcControlPlane.StartAsync();
        using var agentDir = new TempDirectory();
        var token = await server.CreateTokenAsync("renew-activation");

        var runner = CreateRunner(server, agentDir.Path, token.Token);
        using var oldCreds = await runner.EnsureEnrolledAsync(CancellationToken.None);
        var oldSerial = oldCreds.ClientCertificate.SerialNumber;

        // Renew issues a pending cert; before the agent connects with the new cert, the old cert still works.
        using var newCreds = await runner.RenewCertificateAsync(oldCreds, CancellationToken.None);
        Assert.NotEqual(oldSerial, newCreds.ClientCertificate.SerialNumber);

        // Connect with the new cert to promote it to active and invalidate the old serial.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var runTask = runner.RunAsync(onConnected: () => connected.TrySetResult(), ct: cts.Token);
        await connected.Task.WaitAsync(cts.Token);
        cts.Cancel();
        await runTask;

        // A subsequent Connect presenting the superseded old cert must be rejected with PermissionDenied.
        using var oldHandler = new SocketsHttpHandler
        {
            SslOptions = new SslClientAuthenticationOptions
            {
                ClientCertificates = new X509CertificateCollection { oldCreds.ClientCertificate },
                RemoteCertificateValidationCallback = (_, cert, _, sslErrors) =>
                    AgentIdentity.ValidateServerAgainstCa(cert, oldCreds.CaCertificate, sslErrors)
            }
        };
        using var oldChannel = GrpcChannel.ForAddress(server.GrpcAddress, new GrpcChannelOptions { HttpHandler = oldHandler });
        var oldClient = new AgentApp::Unhost.Agent.V1.AgentControl.AgentControlClient(oldChannel);
        using var call = oldClient.Connect();
        var ex = await Assert.ThrowsAsync<RpcException>(() => call.ResponseStream.MoveNext(CancellationToken.None));
        Assert.Equal(StatusCode.PermissionDenied, ex.StatusCode);
    }

    [Fact]
    public async Task Two_remote_clusters_operate_independently()
    {
        await using var engine1 = await DockerApiTests.Engine.StartAsync("active", manager: true, swarmId: "swarm-east");
        await using var engine2 = await DockerApiTests.Engine.StartAsync("active", manager: true, swarmId: "swarm-west");
        await using var server = await TestGrpcControlPlane.StartAsync();
        using var dir1 = new TempDirectory();
        using var dir2 = new TempDirectory();
        using var docker1 = new DockerService(engine1.SocketPath);
        using var caddy1 = CaddyService.ConnectToSocket(engine1.SocketPath);
        using var docker2 = new DockerService(engine2.SocketPath);
        using var caddy2 = CaddyService.ConnectToSocket(engine2.SocketPath);

        var token1 = await server.CreateTokenAsync("cluster-east");
        var token2 = await server.CreateTokenAsync("cluster-west");
        var runner1 = CreateRunner(server, dir1.Path, token1.Token,
            new AgentCommandHandler(docker1, caddy1));
        var runner2 = CreateRunner(server, dir2.Path, token2.Token,
            new AgentCommandHandler(docker2, caddy2));

        using var cts1 = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var running1 = runner1.RunAsync(ct: cts1.Token);
        var running2 = runner2.RunAsync(ct: cts2.Token);
        try
        {
            while (!server.Sessions.TryGet(token1.ClusterId, out _) || !server.Sessions.TryGet(token2.ClusterId, out _))
                await Task.Delay(50, cts2.Token);

            using var factory = new ApiFactory { DeploymentPollIntervalMs = 60_000 };
            using var api = factory.WithWebHostBuilder(builder =>
                builder.ConfigureServices(services => services.AddSingleton(server.Sessions)));
            using (var seedScope = api.Services.CreateScope())
            {
                var store = seedScope.ServiceProvider.GetRequiredService<IAgentEnrollmentStore>();
                await store.RecordEnrollmentAsync(token1.ClusterId, "east-node", "0.1.0-test", "EAST-SER", DateTimeOffset.UtcNow.AddDays(90));
                await store.RecordEnrollmentAsync(token2.ClusterId, "west-node", "0.1.0-test", "WEST-SER", DateTimeOffset.UtcNow.AddDays(90));
            }

            using var client = api.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
            await DockerApiTests.SignInAsync(client);

            var deployment = new { name = "web", image = "registry.example.com:5000/team/web@" + DockerApiTests.ImageDigest };

            // Claim and deploy the same application name ("web") on both independent Swarms.
            using var setup1 = await client.PostAsync($"/api/agents/{token1.ClusterId}/ingress/setup", null);
            Assert.True(setup1.IsSuccessStatusCode, await setup1.Content.ReadAsStringAsync());
            using var setup2 = await client.PostAsync($"/api/agents/{token2.ClusterId}/ingress/setup", null);
            Assert.True(setup2.IsSuccessStatusCode, await setup2.Content.ReadAsStringAsync());

            using var create1 = await client.PostAsJsonAsync($"/api/agents/{token1.ClusterId}/docker/service?swarmId=swarm-east", deployment);
            Assert.True(create1.IsSuccessStatusCode, await create1.Content.ReadAsStringAsync());
            using var create2 = await client.PostAsJsonAsync($"/api/agents/{token2.ClusterId}/docker/service?swarmId=swarm-west", deployment);
            Assert.True(create2.IsSuccessStatusCode, await create2.Content.ReadAsStringAsync());

            // Disconnect cluster 1; cluster 1 returns 503 while cluster 2 stays independently manageable.
            cts1.Cancel();
            await running1;
            while (server.Sessions.TryGet(token1.ClusterId, out _))
                await Task.Delay(50, cts2.Token);

            using var offline1 = await client.GetAsync($"/api/agents/{token1.ClusterId}/docker/services?swarmId=swarm-east");
            Assert.Equal(HttpStatusCode.ServiceUnavailable, offline1.StatusCode);

            var list2 = await client.GetStringAsync($"/api/agents/{token2.ClusterId}/docker/services?swarmId=swarm-west");
            Assert.Contains("\"managed\":true", list2);
            Assert.Contains("\"name\":\"web\"", list2);
        }
        finally
        {
            cts1.Cancel();
            cts2.Cancel();
            await Task.WhenAll(running1, running2);
        }
    }

    [Fact]
    public async Task Mid_rpc_disconnect_returns_503_on_remote_application_routes()
    {
        await using var server = await TestGrpcControlPlane.StartAsync();
        using var agentDir = new TempDirectory();
        var token = await server.CreateTokenAsync("disconnect-503");

        var requestArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holdResponse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var docker = new DockerService(new FakeHttpHandler(req =>
        {
            if (req.RequestUri?.OriginalString.EndsWith("/version", StringComparison.Ordinal) == true)
                return JsonResponse("""{"Version":"29.10.0","ApiVersion":"1.57","MinAPIVersion":"1.40"}""");
            requestArrived.TrySetResult();
            holdResponse.Task.GetAwaiter().GetResult();
            return JsonResponse("{}");
        }));
        using var caddy = new CaddyService(new Uri("http://localhost"), new FakeHttpHandler(_ => JsonResponse("{}")));
        var runner = CreateRunner(server, agentDir.Path, token.Token, new AgentCommandHandler(docker, caddy));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var running = runner.RunAsync(ct: cts.Token);
        try
        {
            while (!server.Sessions.TryGet(token.ClusterId, out _))
                await Task.Delay(50, cts.Token);

            using var factory = new ApiFactory { DeploymentPollIntervalMs = 60_000 };
            using var api = factory.WithWebHostBuilder(builder =>
                builder.ConfigureServices(services => services.AddSingleton(server.Sessions)));
            using (var seedScope = api.Services.CreateScope())
            {
                var store = seedScope.ServiceProvider.GetRequiredService<IAgentEnrollmentStore>();
                await store.RecordEnrollmentAsync(token.ClusterId, "disc-node", "0.1.0-test", "DISC-SER", DateTimeOffset.UtcNow.AddDays(90));
            }

            using var client = api.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
            await DockerApiTests.SignInAsync(client);

            var inflight = client.GetAsync($"/api/agents/{token.ClusterId}/docker/services?swarmId=swarm-test", cts.Token);
            await requestArrived.Task.WaitAsync(cts.Token);
            server.Sessions.Disconnect(token.ClusterId, "Agent disconnected mid-RPC.");

            using var response = await inflight;
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        }
        finally
        {
            holdResponse.TrySetResult();
            cts.Cancel();
            await running;
        }
    }

    [Fact]
    public async Task Remote_agent_supports_env_and_secrets_lifecycle_over_mtls_proxy()
    {
        await using var server = await TestGrpcControlPlane.StartAsync();
        await using var engine = await ApplicationSettingsApiTests.SettingsMockDockerEngine.StartAsync();
        using var agentDir = new TempDirectory();
        var token = await server.CreateTokenAsync("remote-settings");

        using var docker = new DockerService(engine.SocketPath);
        using var caddy = CaddyService.ConnectToSocket(engine.SocketPath);
        var runner = CreateRunner(server, agentDir.Path, token.Token, new AgentCommandHandler(docker, caddy));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var running = runner.RunAsync(ct: cts.Token);
        try
        {
            while (!server.Sessions.TryGet(token.ClusterId, out _))
                await Task.Delay(50, cts.Token);

            using var factory = new ApiFactory { DeploymentPollIntervalMs = 60_000 };
            using var api = factory.WithWebHostBuilder(builder =>
                builder.ConfigureServices(services => services.AddSingleton(server.Sessions)));
            using (var seedScope = api.Services.CreateScope())
            {
                var store = seedScope.ServiceProvider.GetRequiredService<IAgentEnrollmentStore>();
                await store.RecordEnrollmentAsync(token.ClusterId, "remote-node", "0.1.0-test", "REM-SER", DateTimeOffset.UtcNow.AddDays(90));
            }

            using var client = api.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
            await DockerApiTests.SignInAsync(client);

            using var setup = await client.PostAsync($"/api/agents/{token.ClusterId}/ingress/setup", null);
            Assert.True(setup.IsSuccessStatusCode, await setup.Content.ReadAsStringAsync());

            const string remoteSecretV1 = "remote-secret-value-1";
            const string remoteSecretV2 = "remote-secret-value-2";
            var prefix = $"/api/agents/{token.ClusterId}/docker";
            var scope = $"?swarmId={ApplicationSettingsApiTests.SwarmId}";

            using var create = await client.PostAsJsonAsync($"{prefix}/service{scope}", new
            {
                name = "remote-app",
                kind = "web",
                image = $"{ApplicationSettingsApiTests.ImageRepo}@{ApplicationSettingsApiTests.Digest}",
                environmentVariables = new[] { new { name = "ENV_A", value = "one" } },
                secrets = new[] { new { name = "remote_key", value = remoteSecretV1 } }
            });
            Assert.Equal(HttpStatusCode.OK, create.StatusCode);

            using var envUpdate = await client.PutAsJsonAsync(
                $"{prefix}/service/svc-1/env{scope}&version={engine.ServiceVersion}",
                new { variables = new[] { new { name = "ENV_A", value = "two" } } });
            Assert.Equal(HttpStatusCode.OK, envUpdate.StatusCode);

            using var rotate = await client.PostAsJsonAsync(
                $"{prefix}/service/svc-1/secrets/remote_key/rotate{scope}&version={engine.ServiceVersion}",
                new { value = remoteSecretV2 });
            Assert.Equal(HttpStatusCode.OK, rotate.StatusCode);
            Assert.Equal("no-store", rotate.Headers.CacheControl?.ToString());
            var rotateBody = await rotate.Content.ReadAsStringAsync();
            Assert.DoesNotContain(remoteSecretV2, rotateBody, StringComparison.Ordinal);

            using var addRemoteSecret = await client.PostAsJsonAsync(
                $"{prefix}/service/svc-1/secrets{scope}&version={engine.ServiceVersion}",
                new { name = "remote_extra", value = "remote-extra-secret" });
            Assert.Equal(HttpStatusCode.Created, addRemoteSecret.StatusCode);
            Assert.Equal($"{prefix}/service/svc-1{scope}", addRemoteSecret.Headers.Location?.ToString());
            using var followLocation = await client.GetAsync(addRemoteSecret.Headers.Location!);
            Assert.Equal(HttpStatusCode.OK, followLocation.StatusCode);

            // Upstream secret-create error echoing base64 secret data over the remote agent must be sanitized.
            const string remoteEchoSecret = "remote-echo-sensitive-payload";
            var remoteEchoBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(remoteEchoSecret));
            engine.EchoPayloadInNextSecretCreateError = HttpStatusCode.BadRequest;
            using var sanitizedRemoteError = await client.PostAsJsonAsync(
                $"{prefix}/service/svc-1/secrets{scope}&version={engine.ServiceVersion}",
                new { name = "remote_sanitized", value = remoteEchoSecret });
            Assert.Equal(HttpStatusCode.BadRequest, sanitizedRemoteError.StatusCode);
            var sanitizedRemoteBody = await sanitizedRemoteError.Content.ReadAsStringAsync();
            Assert.DoesNotContain(remoteEchoSecret, sanitizedRemoteBody, StringComparison.Ordinal);
            Assert.DoesNotContain(remoteEchoBase64, sanitizedRemoteBody, StringComparison.Ordinal);
            Assert.Contains("Docker Swarm rejected the secret creation request.", sanitizedRemoteBody, StringComparison.Ordinal);

            using var inspect = await client.GetAsync($"{prefix}/service/svc-1{scope}");
            Assert.Equal(HttpStatusCode.OK, inspect.StatusCode);
            var inspectBody = await inspect.Content.ReadAsStringAsync();
            Assert.DoesNotContain(remoteSecretV1, inspectBody, StringComparison.Ordinal);
            Assert.DoesNotContain(remoteSecretV2, inspectBody, StringComparison.Ordinal);
            Assert.Contains("/run/secrets/remote_key", inspectBody, StringComparison.Ordinal);
            Assert.Contains("\"version\":2", inspectBody, StringComparison.Ordinal);

            using var removeSecret = await client.DeleteAsync(
                $"{prefix}/service/svc-1/secrets/remote_key{scope}&version={engine.ServiceVersion}");
            Assert.Equal(HttpStatusCode.OK, removeSecret.StatusCode);

            // Simulate an older remote agent that rejects /secrets with HTTP 400 (forbidden_path):
            // application removal (by service ID AND by intent ID) must fail BEFORE persisting Removing=true or deleting the remote service.
            engine.NextSecretListStatus = HttpStatusCode.BadRequest;
            using var incompatibleRemove = await client.DeleteAsync($"{prefix}/service/svc-1{scope}");
            Assert.Equal(HttpStatusCode.BadGateway, incompatibleRemove.StatusCode);
            var incompatibleBody = await incompatibleRemove.Content.ReadAsStringAsync();
            Assert.Contains("Upgrade the agent", incompatibleBody, StringComparison.OrdinalIgnoreCase);
            Assert.NotNull(engine.CurrentServiceSpec);

            string intentId;
            using (var checkScope = api.Services.CreateScope())
            {
                var appStore = checkScope.ServiceProvider.GetRequiredService<ISwarmApplicationStore>();
                var record = await appStore.FindAsync(ApplicationSettingsApiTests.SwarmId, "remote-app", CancellationToken.None);
                Assert.NotNull(record);
                Assert.False(record!.Removing);
                intentId = record.IntentId;
            }

            engine.NextSecretListStatus = HttpStatusCode.BadRequest;
            using var incompatibleRemoveByIntent = await client.DeleteAsync($"{prefix}/service/{intentId}{scope}");
            Assert.Equal(HttpStatusCode.BadGateway, incompatibleRemoveByIntent.StatusCode);
            var incompatibleByIntentBody = await incompatibleRemoveByIntent.Content.ReadAsStringAsync();
            Assert.Contains("Upgrade the agent", incompatibleByIntentBody, StringComparison.OrdinalIgnoreCase);
            Assert.NotNull(engine.CurrentServiceSpec);

            using (var checkScope = api.Services.CreateScope())
            {
                var appStore = checkScope.ServiceProvider.GetRequiredService<ISwarmApplicationStore>();
                var record = await appStore.FindByIntentIdAsync(ApplicationSettingsApiTests.SwarmId, intentId, CancellationToken.None);
                Assert.NotNull(record);
                Assert.False(record!.Removing);
            }

            using var listAfterBlockedRemove = await client.GetAsync($"{prefix}/services{scope}");
            Assert.Equal(HttpStatusCode.OK, listAfterBlockedRemove.StatusCode);
            var listJson = await listAfterBlockedRemove.Content.ReadAsStringAsync();
            Assert.DoesNotContain("\"removing\"", listJson, StringComparison.OrdinalIgnoreCase);

            // Clean up remote-app so we can also test a rejected secret-free deploy on an older remote agent
            // that rejects /secrets with HTTP 400: the rejected deploy must release its name instead of sticking in Removing.
            using var removeApp = await client.DeleteAsync($"{prefix}/service/svc-1{scope}");
            Assert.Equal(HttpStatusCode.NoContent, removeApp.StatusCode);

            // Verify remote agent deployment history, automatic recovery, and manual redeploy endpoints.
            using var remoteCreate = await client.PostAsJsonAsync($"{prefix}/service{scope}", new
            {
                name = "remote-deploy-app",
                kind = "web",
                image = $"{ApplicationSettingsApiTests.ImageRepo}@{ApplicationSettingsApiTests.Digest}",
                environmentVariables = new[] { new { name = "VER", value = "1" } }
            });
            Assert.Equal(HttpStatusCode.OK, remoteCreate.StatusCode);
            var deployJsonOpts = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
            using var remoteHistory1 = await client.GetAsync($"{prefix}/service/svc-1/deployments{scope}");
            Assert.Equal(HttpStatusCode.OK, remoteHistory1.StatusCode);
            Assert.Equal("no-store", remoteHistory1.Headers.CacheControl?.ToString());
            var history1 = await remoteHistory1.Content.ReadFromJsonAsync<Unhost.Application.Models.DTO.Response.ApplicationDeploymentHistoryResponse>(deployJsonOpts);
            Assert.NotNull(history1?.LastWorkingDeployment);
            Assert.Equal(1, history1!.LastWorkingDeployment!.ConfigVersion);

            using var remoteEnv2 = await client.PutAsJsonAsync(
                $"{prefix}/service/svc-1/env{scope}&version={engine.ServiceVersion}",
                new { variables = new[] { new { name = "VER", value = "2" } } });
            Assert.Equal(HttpStatusCode.OK, remoteEnv2.StatusCode);
            using var remoteHistory2 = await client.GetAsync($"{prefix}/service/svc-1/deployments{scope}");
            var history2 = await remoteHistory2.Content.ReadFromJsonAsync<Unhost.Application.Models.DTO.Response.ApplicationDeploymentHistoryResponse>(deployJsonOpts);
            Assert.Equal(2, history2!.LastWorkingDeployment!.ConfigVersion);

            using var remoteRedeploy1 = await client.PostAsJsonAsync(
                $"{prefix}/service/svc-1/deployments/{history1.LastWorkingDeployment.Id}/redeploy{scope}&version={engine.ServiceVersion}",
                new { keepCurrentSecrets = false });
            Assert.Equal(HttpStatusCode.OK, remoteRedeploy1.StatusCode);
            var redeployedRemote = await remoteRedeploy1.Content.ReadFromJsonAsync<Unhost.Application.Models.DTO.Response.RedeployDeploymentResponse>(deployJsonOpts);
            Assert.Equal(3, redeployedRemote!.Deployment.ConfigVersion);
            Assert.Equal(1, redeployedRemote.Deployment.SourceConfigVersion);

            using var removeRemoteDeployApp = await client.DeleteAsync($"{prefix}/service/svc-1{scope}");
            Assert.Equal(HttpStatusCode.NoContent, removeRemoteDeployApp.StatusCode);

            engine.NextCreateStatus = HttpStatusCode.BadRequest;
            engine.NextSecretListStatus = HttpStatusCode.BadRequest;
            using var rejectedCreate = await client.PostAsJsonAsync($"{prefix}/service{scope}", new
            {
                name = "retryable-legacy-app",
                kind = "worker",
                image = $"{ApplicationSettingsApiTests.ImageRepo}@{ApplicationSettingsApiTests.Digest}"
            });
            Assert.Equal(HttpStatusCode.BadRequest, rejectedCreate.StatusCode);
            // Secret list endpoint must not have been called for a fresh secret-free deployment.
            Assert.Equal(HttpStatusCode.BadRequest, engine.NextSecretListStatus);
            engine.NextSecretListStatus = HttpStatusCode.OK;

            using (var checkScope = api.Services.CreateScope())
            {
                var appStore = checkScope.ServiceProvider.GetRequiredService<ISwarmApplicationStore>();
                Assert.Null(await appStore.FindAsync(ApplicationSettingsApiTests.SwarmId, "retryable-legacy-app", CancellationToken.None));
            }

            using var retriedCreate = await client.PostAsJsonAsync($"{prefix}/service{scope}", new
            {
                name = "retryable-legacy-app",
                kind = "worker",
                image = $"{ApplicationSettingsApiTests.ImageRepo}@{ApplicationSettingsApiTests.Digest}"
            });
            Assert.Equal(HttpStatusCode.OK, retriedCreate.StatusCode);
        }
        finally
        {
            cts.Cancel();
            await running;
        }
    }

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static AgentRunner CreateRunner(
        TestGrpcControlPlane server,
        string dataDir,
        string? token,
        AgentCommandHandler? commandHandler = null) =>
        CreateRunner(
            server.GrpcAddress,
            dataDir,
            token,
            server.Ca.CaFingerprintSha256,
            commandHandler,
            Convert.ToBase64String(server.Ca.CaCertificate.RawData));

    private static AgentRunner CreateRunner(
        string url,
        string dataDir,
        string? token,
        string? fingerprint,
        AgentCommandHandler? commandHandler = null,
        string? caCertificateBase64 = null) =>
        new(new AgentOptions(
            ControlPlaneUrl: url,
            DataDirectory: dataDir,
            JoinToken: token,
            CaFingerprintSha256: fingerprint,
            DockerSocketPath: "/var/run/docker.sock",
            CaddyAdminSocketPath: "/run/unhost-caddy/admin.sock",
            AgentVersion: "0.1.0-test",
            CaCertificateBase64: caCertificateBase64),
            commandHandler);

    private sealed class FakeHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class TestGrpcControlPlane : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly TempDirectory _dataDir;

        private TestGrpcControlPlane(
            WebApplication app,
            TempDirectory dataDir,
            AgentCertificateAuthority ca,
            AgentSessionRegistry sessions,
            string grpcAddress)
        {
            _app = app;
            _dataDir = dataDir;
            Ca = ca;
            Sessions = sessions;
            GrpcAddress = grpcAddress;
        }

        public AgentCertificateAuthority Ca { get; }
        public AgentSessionRegistry Sessions { get; }
        public string GrpcAddress { get; }

        public async Task<IssuedJoinToken> CreateTokenAsync(string? label = null)
        {
            using var scope = _app.Services.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<IAgentEnrollmentStore>();
            return await store.CreateTokenAsync(label);
        }

        public async Task<bool> RevokeClusterAsync(string clusterId)
        {
            using var scope = _app.Services.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<IAgentEnrollmentStore>();
            return await store.RevokeClusterAsync(clusterId);
        }

        public async Task<IReadOnlyList<Unhost.Application.Models.Database.RemoteAgent>> ListEnrolledAsync()
        {
            using var scope = _app.Services.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<IAgentEnrollmentStore>();
            return await store.ListEnrolledAsync();
        }

        public static async Task<TestGrpcControlPlane> StartAsync()
        {
            var dataDir = new TempDirectory();
            var ca = new AgentCertificateAuthority(dataDir.Path);
            var sessions = new AgentSessionRegistry();

            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            var connectionString = builder.Services.AddUnhostDatabase(dataDir.Path);
            builder.Services.AddSingleton(ca);
            builder.Services.AddSingleton(sessions);
            builder.Services.AddGrpc();

            builder.WebHost.ConfigureKestrel(kestrel =>
            {
                kestrel.Listen(IPAddress.Loopback, 0, listen =>
                {
                    listen.Protocols = HttpProtocols.Http2;
                    listen.UseHttps(https =>
                    {
                        https.ServerCertificate = ca.ServerCertificate;
                        https.OnAuthenticate = (_, sslOptions) =>
                        {
                            sslOptions.ServerCertificateContext = ca.ServerCertificateContext;
                        };
                        https.ClientCertificateMode = ClientCertificateMode.AllowCertificate;
                        https.ClientCertificateValidation = (_, _, _) => true;
                    });
                });
            });

            var app = builder.Build();
            SqliteMigrations.Apply(connectionString);
            app.MapGrpcService<AgentControlGrpcService>();
            await app.StartAsync();

            var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>();
            var grpcAddress = addresses!.Addresses.Single();

            return new TestGrpcControlPlane(app, dataDir, ca, sessions, grpcAddress);
        }

        public async ValueTask DisposeAsync()
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
            Ca.Dispose();
            _dataDir.Dispose();
        }
    }

    private sealed class TempDirectory : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(),
            "unhost-agent-tests-" + Guid.NewGuid().ToString("N"));

        public TempDirectory() => Directory.CreateDirectory(Path);

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                {
                    Directory.Delete(Path, recursive: true);
                }
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }
}
