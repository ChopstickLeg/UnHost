extern alias AgentApp;

using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using AgentApp::Unhost.Agent;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Unhost.Agent.V1;
using Unhost.API.Agents;
using Unhost.API.Recovery;
using Unhost.Application;
using Unhost.Caddy;
using Unhost.Database;
using Unhost.Docker;

namespace Unhost.Tests.Integration;

[Trait("Category", "Integration")]
public sealed class AgentPkiRotationTests
{
    [Fact]
    public void ServerCertificate_RenewsWithinWindow_PreservesSans_AndUsesRestrictedMode()
    {
        using var dataDir = new TempDirectory();
        var clock = new MutableTimeProvider(DateTimeOffset.UtcNow);
        var options = new AgentPkiOptions
        {
            ServerCertificateLifetime = TimeSpan.FromDays(60),
            ServerCertificateRenewalWindow = TimeSpan.FromDays(30),
            TimeProvider = clock
        };

        using var ca = new AgentCertificateAuthority(dataDir.Path, ["cp.example.com"], options);
        var initialSerial = ca.ServerCertificate.SerialNumber;
        Assert.False(ca.NeedsServerCertificateRenewal());
        Assert.False(ca.RenewServerCertificateIfNeeded());

        // Advance into the 30-day renewal window (35 days elapsed -> 25 days left).
        clock.Advance(TimeSpan.FromDays(35));
        Assert.True(ca.NeedsServerCertificateRenewal());
        Assert.True(ca.RenewServerCertificateIfNeeded());

        var rotatedSerial = ca.ServerCertificate.SerialNumber;
        Assert.NotEqual(initialSerial, rotatedSerial);
        Assert.Contains("cp.example.com", ca.GetSnapshot().ServerCertificateSans);
        Assert.False(ca.NeedsServerCertificateRenewal());

        if (!OperatingSystem.IsWindows())
        {
            var serverPemPath = Path.Combine(dataDir.Path, "agent-pki", AgentCertificateAuthority.ServerBundleFileName);
            const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            Assert.Equal(ownerOnly, File.GetUnixFileMode(serverPemPath));
        }

        // Reloading from disk keeps the newly rotated server certificate and SANs.
        using var reloaded = new AgentCertificateAuthority(dataDir.Path, options: options);
        Assert.Equal(rotatedSerial, reloaded.ServerCertificate.SerialNumber);
        Assert.Contains("cp.example.com", reloaded.GetSnapshot().ServerCertificateSans);
    }

    [Fact]
    public void CaRotation_CrashRecovery_CompletesInterruptedPromoteAndCleansOrphanStage()
    {
        using var dataDir = new TempDirectory();
        string stagedNextFp;
        string oldActiveFp;

        using (var ca = new AgentCertificateAuthority(dataDir.Path))
        {
            oldActiveFp = ca.CaFingerprintSha256;
            Assert.True(ca.StageNextCa());
            stagedNextFp = ca.GetSnapshot().NextCaFingerprintSha256!;

            // Simulate a crash partway through PromoteNextCa: ca-prev.crt was written and ca.crt was
            // overwritten with ca-next.crt, leaving ca.key still holding the old key while ca-next.* remain.
            var pkiDir = Path.Combine(dataDir.Path, "agent-pki");
            File.Copy(Path.Combine(pkiDir, "ca.crt"), Path.Combine(pkiDir, "ca-prev.crt"), overwrite: true);
            File.Copy(Path.Combine(pkiDir, "ca-next.crt"), Path.Combine(pkiDir, "ca.crt"), overwrite: true);
        }

        using (var recovered = new AgentCertificateAuthority(dataDir.Path))
        {
            var snap = recovered.GetSnapshot();
            Assert.Equal(AgentCaRotationPhase.Transitioning, snap.RotationPhase);
            Assert.Equal(stagedNextFp, snap.ActiveCaFingerprintSha256);
            Assert.Equal(oldActiveFp, snap.PreviousCaFingerprintSha256);
            Assert.Null(snap.NextCaFingerprintSha256);

            // Server cert must have been regenerated under the new active CA.
            Assert.True(AgentIdentity.ValidateServerAgainstCa(recovered.ServerCertificate, recovered.CaCertificate));
        }
    }

    [Fact]
    public void AgentIdentity_UpdateTrustBundle_RejectsDisjointBundle()
    {
        using var caDir1 = new TempDirectory();
        using var caDir2 = new TempDirectory();
        using var agentDir = new TempDirectory();

        using var ca1 = new AgentCertificateAuthority(caDir1.Path);
        using var ca2 = new AgentCertificateAuthority(caDir2.Path);

        var (csrDer, keyPem) = AgentIdentity.CreateCsr("agent-a");
        var signed = ca1.SignAgentCsr(csrDer, "cluster-1");
        using var creds = AgentIdentity.Save(
            agentDir.Path,
            "cluster-1",
            ca1.CaCertificatePem,
            signed.CertificatePem,
            keyPem,
            expectedCaFingerprintSha256: ca1.CaFingerprintSha256);

        Assert.Throws<CryptographicException>(() =>
            AgentIdentity.UpdateTrustBundle(agentDir.Path, creds, ca2.TrustBundlePem));

        // Renew path (AgentIdentity.Save with requiredOverlapFingerprints) must enforce the same overlap invariant.
        var (csr2, key2) = AgentIdentity.CreateCsr("agent-a");
        var signedByCa2 = ca2.SignAgentCsr(csr2, "cluster-1");
        Assert.Throws<CryptographicException>(() =>
            AgentIdentity.Save(
                agentDir.Path,
                "cluster-1",
                ca2.CaCertificatePem,
                signedByCa2.CertificatePem,
                key2,
                expectedCaFingerprintSha256: null,
                caBundlePem: ca2.TrustBundlePem,
                requiredOverlapFingerprints: creds.TrustedCaFingerprints));
    }

    [Fact]
    public void LeafCertificates_NearCaExpiry_ClampValidityToIssuerExpiryInsteadOfThrowing()
    {
        using var dataDir = new TempDirectory();
        var start = DateTimeOffset.UtcNow.AddYears(-9);
        var clock = new MutableTimeProvider(start);
        var options = new AgentPkiOptions
        {
            CaCertificateLifetime = TimeSpan.FromDays(365 * 10),
            ServerCertificateLifetime = TimeSpan.FromDays(365 * 2),
            ServerCertificateRenewalWindow = TimeSpan.FromDays(30),
            TimeProvider = clock
        };

        using var ca = new AgentCertificateAuthority(dataDir.Path, options: options);
        var caExpiry = ca.CaCertificate.NotAfter.ToUniversalTime();

        // Advance to year 9.5 (only ~6 months left on the 10-year CA, far less than 2-year server cert lifetime).
        clock.Advance(TimeSpan.FromDays(365 * 9 + 180));
        Assert.True(ca.RenewServerCertificateIfNeeded(force: true));
        Assert.True(ca.ServerCertificate.NotAfter.ToUniversalTime() <= caExpiry);

        // Advance to 10 days before CA expiry (less than 90-day client cert lifetime).
        clock.Advance(TimeSpan.FromDays(175));
        var (csrDer, _) = AgentIdentity.CreateCsr("agent-near-expiry");
        var signed = ca.SignAgentCsr(csrDer, "cluster-near-expiry");
        Assert.True(signed.ExpiresAt <= caExpiry);
    }

    [Fact]
    public async Task AutomaticExpiryDrivenCaRotation_ConvergesThroughAllThreePhasesViaMaintenanceTicks()
    {
        // Create a CA starting 40 days ago with a 60-day lifetime and 30-day renewal window:
        // initially 20 days remain at wall-clock UtcNow -> within the 30-day CA renewal window,
        // and both initial and newly staged CAs + leaves are valid at wall-clock UtcNow.
        var start = DateTimeOffset.UtcNow.AddDays(-40);
        var clock = new MutableTimeProvider(start);
        var options = new AgentPkiOptions
        {
            CaCertificateLifetime = TimeSpan.FromDays(60),
            CaCertificateRenewalWindow = TimeSpan.FromDays(30),
            ServerCertificateLifetime = TimeSpan.FromDays(50),
            ServerCertificateRenewalWindow = TimeSpan.FromDays(15),
            TimeProvider = clock
        };

        await using var server = await RotationTestControlPlane.StartAsync(options);
        using var agentDir = new TempDirectory();
        using var dummyDocker = new DockerService("/nonexistent/docker.sock");
        using var dummyCaddy = CaddyService.ConnectToSocket("/nonexistent/caddy.sock");

        var originalCaFp = server.Ca.CaFingerprintSha256;
        var token = await server.CreateTokenAsync("auto-rotate-cluster");
        var runner = CreateRunner(server, agentDir.Path, token.Token, new AgentCommandHandler(dummyDocker, dummyCaddy));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var running = runner.RunAsync(ct: cts.Token);
        try
        {
            await WaitForConnectedSessionAsync(server, token.ClusterId, cts.Token);

            // Move clock to UtcNow (CA has 20 days remaining <= 30-day CA renewal window).
            clock.Advance(TimeSpan.FromDays(40));

            // First maintenance tick stages the new CA, pushes dual-CA bundle, and promotes automatically once synced.
            await server.Coordinator.RunMaintenanceTickAsync(cts.Token);
            Assert.Equal(AgentCaRotationPhase.Transitioning, server.Ca.RotationPhase);
            var newCaFp = server.Ca.CaFingerprintSha256;
            Assert.NotEqual(originalCaFp, newCaFp);

            // Wait for the agent to renew onto the newly promoted CA and reconnect.
            await WaitUntilAsync(async () =>
            {
                var ov = await server.Coordinator.GetOverviewAsync(cts.Token);
                return ov.ReadyToRetire;
            }, cts.Token);

            // Second maintenance tick automatically retires the expiring previous CA without manual intervention.
            await server.Coordinator.RunMaintenanceTickAsync(cts.Token);
            Assert.Equal(AgentCaRotationPhase.Steady, server.Ca.RotationPhase);
            Assert.Equal(newCaFp, server.Ca.CaFingerprintSha256);
            Assert.Null(server.Ca.GetSnapshot().PreviousCaFingerprintSha256);
        }
        finally
        {
            cts.Cancel();
            await running;
        }
    }

    [Fact]
    public async Task EnrollmentDuringStagedPhase_DoesNotPreConfirmTrustUntilAgentConfirms()
    {
        await using var server = await RotationTestControlPlane.StartAsync();
        using var agentDir = new TempDirectory();
        using var dummyDocker = new DockerService("/nonexistent/docker.sock");
        using var dummyCaddy = CaddyService.ConnectToSocket("/nonexistent/caddy.sock");

        await server.Coordinator.StageNextCaAsync(CancellationToken.None);

        var token = await server.CreateTokenAsync("legacy-enroll");
        var runner = CreateRunner(server, agentDir.Path, token.Token, new AgentCommandHandler(dummyDocker, dummyCaddy));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var enrolled = await runner.EnsureEnrolledAsync(cts.Token);
        Assert.Equal(token.ClusterId, enrolled.ClusterId);

        // Before the agent connects and confirms via Hello/TrustBundleAck, it must NOT be treated as staged-CA ready.
        var overview = await server.Coordinator.GetOverviewAsync(cts.Token);
        var agentStatus = Assert.Single(overview.Agents);
        Assert.False(agentStatus.HasStagedCa);
        Assert.False(overview.ReadyToPromote);
        await Assert.ThrowsAsync<AgentPkiRotationBlockedException>(() =>
            server.Coordinator.PromoteNextCaAsync(force: false, cts.Token));
    }

    [Fact]
    public async Task DowngradedLegacyAgent_EmptyHelloInvalidatesPersistedTrustAndBlocksPromotion()
    {
        await using var server = await RotationTestControlPlane.StartAsync();
        using var agentDir = new TempDirectory();
        using var dummyDocker = new DockerService("/nonexistent/docker.sock");
        using var dummyCaddy = CaddyService.ConnectToSocket("/nonexistent/caddy.sock");

        var token = await server.CreateTokenAsync("downgrade-cluster");
        var runner = CreateRunner(server, agentDir.Path, token.Token, new AgentCommandHandler(dummyDocker, dummyCaddy));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        using var run1Cts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
        var run1 = runner.RunAsync(ct: run1Cts.Token);
        try
        {
            await WaitForConnectedSessionAsync(server, token.ClusterId, cts.Token);

            // Stage next CA while the upgraded agent is connected so dual-CA trust is persisted in SQLite.
            var staged = await server.Coordinator.StageNextCaAsync(cts.Token);
            Assert.True(staged.ReadyToPromote);
            Assert.True(Assert.Single(staged.Agents).HasStagedCa);
        }
        finally
        {
            run1Cts.Cancel();
            await run1;
        }

        // Wait for the upgraded session to unregister, then reconnect presenting an empty legacy HelloNotice.
        await WaitUntilAsync(() => !server.Sessions.TryGet(token.ClusterId, out _), cts.Token);
        Assert.True(AgentIdentity.TryLoad(agentDir.Path, out var creds));
        Assert.NotNull(creds);
        using (creds)
        {
            using var handler = new SocketsHttpHandler
            {
                SslOptions = new SslClientAuthenticationOptions
                {
                    ClientCertificates = new X509CertificateCollection { creds.ClientCertificate },
                    RemoteCertificateValidationCallback = (_, cert, _, sslErrors) =>
                        AgentIdentity.ValidateServerAgainstCas(cert, creds.TrustedCaCertificates, sslErrors)
                }
            };
            using var channel = GrpcChannel.ForAddress(server.GrpcAddress, new GrpcChannelOptions { HttpHandler = handler });
            var client = new AgentApp::Unhost.Agent.V1.AgentControl.AgentControlClient(channel);
            using var stream = client.Connect(cancellationToken: cts.Token);

            // Legacy Hello omits TrustedCaFingerprints completely.
            await stream.RequestStream.WriteAsync(new AgentApp::Unhost.Agent.V1.AgentMessage
            {
                Hello = new AgentApp::Unhost.Agent.V1.HelloNotice
                {
                    ClusterId = creds.ClusterId,
                    AgentVersion = "0.0.1-legacy",
                    Hostname = "legacy-host"
                }
            }, cts.Token);

            // Wait until the server processes Hello and invalidates persisted trust confirmation.
            await WaitUntilAsync(async () =>
            {
                var ov = await server.Coordinator.GetOverviewAsync(cts.Token);
                return ov.Agents.Count == 1 && !ov.Agents[0].SupportsTrustBundleSync && !ov.Agents[0].HasStagedCa;
            }, cts.Token);

            var overview = await server.Coordinator.GetOverviewAsync(cts.Token);
            Assert.False(overview.ReadyToPromote);
            await Assert.ThrowsAsync<AgentPkiRotationBlockedException>(() =>
                server.Coordinator.PromoteNextCaAsync(force: false, cts.Token));

            // Even after the legacy agent disconnects, the invalidated DB confirmation must stay cleared.
            await stream.RequestStream.CompleteAsync();
        }

        await WaitUntilAsync(() => !server.Sessions.TryGet(token.ClusterId, out _), cts.Token);
        var postDisconnect = await server.Coordinator.GetOverviewAsync(cts.Token);
        Assert.False(postDisconnect.ReadyToPromote);
        Assert.False(Assert.Single(postDisconnect.Agents).HasStagedCa);
    }

    [Fact]
    public async Task DowngradedLegacyAgent_AbruptDisconnectDuringHelloStillClearsPersistedTrust()
    {
        await using var server = await RotationTestControlPlane.StartAsync();
        using var agentDir = new TempDirectory();
        using var dummyDocker = new DockerService("/nonexistent/docker.sock");
        using var dummyCaddy = CaddyService.ConnectToSocket("/nonexistent/caddy.sock");

        var token = await server.CreateTokenAsync("abrupt-downgrade");
        var runner = CreateRunner(server, agentDir.Path, token.Token, new AgentCommandHandler(dummyDocker, dummyCaddy));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        using var run1Cts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
        var run1 = runner.RunAsync(ct: run1Cts.Token);
        try
        {
            await WaitForConnectedSessionAsync(server, token.ClusterId, cts.Token);
            var staged = await server.Coordinator.StageNextCaAsync(cts.Token);
            Assert.True(staged.ReadyToPromote);
        }
        finally
        {
            run1Cts.Cancel();
            await run1;
        }

        await WaitUntilAsync(() => !server.Sessions.TryGet(token.ClusterId, out _), cts.Token);
        Assert.True(AgentIdentity.TryLoad(agentDir.Path, out var creds));
        Assert.NotNull(creds);
        AgentSession? legacySession;
        using (creds)
        {
            using var handler = new SocketsHttpHandler
            {
                SslOptions = new SslClientAuthenticationOptions
                {
                    ClientCertificates = new X509CertificateCollection { creds.ClientCertificate },
                    RemoteCertificateValidationCallback = (_, cert, _, sslErrors) =>
                        AgentIdentity.ValidateServerAgainstCas(cert, creds.TrustedCaCertificates, sslErrors)
                }
            };
            using var channel = GrpcChannel.ForAddress(server.GrpcAddress, new GrpcChannelOptions { HttpHandler = handler });
            var client = new AgentApp::Unhost.Agent.V1.AgentControl.AgentControlClient(channel);
            using var abruptCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
            using var stream = client.Connect(cancellationToken: abruptCts.Token);

            // Wait for HelloAck so the stream is active on the server, then send an empty legacy Hello.
            Assert.True(await stream.ResponseStream.MoveNext(cts.Token));
            Assert.Equal(AgentApp::Unhost.Agent.V1.ControlMessage.PayloadOneofCase.HelloAck, stream.ResponseStream.Current.PayloadCase);
            Assert.True(server.Sessions.TryGet(token.ClusterId, out legacySession));

            // Hold clusterLock briefly so we can prove the server received the empty legacy Hello
            // BEFORE abruptly cancelling the client stream, then release it so the CancellationToken.None
            // clear still commits despite the dead connection.
            var clusterLock = server.Sessions.GetClusterLock(token.ClusterId);
            await clusterLock.WaitAsync(cts.Token);
            try
            {
                await stream.RequestStream.WriteAsync(new AgentApp::Unhost.Agent.V1.AgentMessage
                {
                    Hello = new AgentApp::Unhost.Agent.V1.HelloNotice
                    {
                        ClusterId = creds.ClusterId,
                        AgentVersion = "0.0.1-legacy",
                        Hostname = "abrupt-legacy-host"
                    }
                }, cts.Token);

                // Deterministic barrier: server has read Hello and is waiting on clusterLock.
                await WaitUntilAsync(() => legacySession!.HelloReceived, cts.Token);

                // Abruptly cancel the gRPC stream BEFORE the server writes the clear to SQLite.
                abruptCts.Cancel();
            }
            finally
            {
                clusterLock.Release();
            }
        }

        await WaitUntilAsync(() => legacySession!.IsDisposed && !server.Sessions.TryGet(token.ClusterId, out _), cts.Token);
        var postDisconnect = await server.Coordinator.GetOverviewAsync(cts.Token);
        Assert.False(postDisconnect.ReadyToPromote);
        Assert.False(Assert.Single(postDisconnect.Agents).HasStagedCa);
        await Assert.ThrowsAsync<AgentPkiRotationBlockedException>(() =>
            server.Coordinator.PromoteNextCaAsync(force: false, cts.Token));
    }

    [Fact]
    public async Task SupersededSessionDelayedHello_CannotRestoreTrustAfterLegacyReplacementClearsIt()
    {
        await using var server = await RotationTestControlPlane.StartAsync();
        using var agentDir = new TempDirectory();
        using var dummyDocker = new DockerService("/nonexistent/docker.sock");
        using var dummyCaddy = CaddyService.ConnectToSocket("/nonexistent/caddy.sock");

        var token = await server.CreateTokenAsync("overlap-cluster");
        var runner = CreateRunner(server, agentDir.Path, token.Token, new AgentCommandHandler(dummyDocker, dummyCaddy));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        // Enroll and sync dual-CA trust first so the agent has both CAs on disk and persisted in SQLite.
        using (var initCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token))
        {
            var runInit = runner.RunAsync(ct: initCts.Token);
            try
            {
                await WaitForConnectedSessionAsync(server, token.ClusterId, cts.Token);
                var staged = await server.Coordinator.StageNextCaAsync(cts.Token);
                Assert.True(staged.ReadyToPromote);
            }
            finally
            {
                initCts.Cancel();
                await runInit;
            }
        }

        await WaitUntilAsync(() => !server.Sessions.TryGet(token.ClusterId, out _), cts.Token);
        Assert.True(AgentIdentity.TryLoad(agentDir.Path, out var creds));
        Assert.NotNull(creds);
        using (creds)
        {
            using var h1 = new SocketsHttpHandler
            {
                SslOptions = new SslClientAuthenticationOptions
                {
                    ClientCertificates = new X509CertificateCollection { creds.ClientCertificate },
                    RemoteCertificateValidationCallback = (_, cert, _, sslErrors) =>
                        AgentIdentity.ValidateServerAgainstCas(cert, creds.TrustedCaCertificates, sslErrors)
                }
            };
            using var c1 = GrpcChannel.ForAddress(server.GrpcAddress, new GrpcChannelOptions { HttpHandler = h1 });
            var client1 = new AgentApp::Unhost.Agent.V1.AgentControl.AgentControlClient(c1);

            // Open session 1 (upgraded) and wait for HelloAck.
            using var stream1 = client1.Connect(cancellationToken: cts.Token);
            Assert.True(await stream1.ResponseStream.MoveNext(cts.Token));
            Assert.True(server.Sessions.TryGet(token.ClusterId, out var session1));

            // Deterministic barrier: hold clusterLock while session 1 delivers its dual-CA Hello,
            // then supersede session 1 and clear persisted trust before releasing clusterLock so
            // session 1's delayed Hello executes the sessions.IsCurrent(...) == false guard.
            var clusterLock = server.Sessions.GetClusterLock(token.ClusterId);
            await clusterLock.WaitAsync(cts.Token);
            try
            {
                var delayedHello = new AgentApp::Unhost.Agent.V1.HelloNotice
                {
                    ClusterId = creds.ClusterId,
                    AgentVersion = "0.2.0-upgraded",
                    Hostname = "superseded-host"
                };
                delayedHello.TrustedCaFingerprints.AddRange(creds.TrustedCaFingerprints);
                await stream1.RequestStream.WriteAsync(new AgentApp::Unhost.Agent.V1.AgentMessage { Hello = delayedHello }, cts.Token);

                // Prove session 1 received Hello on the server and is now parked waiting on clusterLock.
                await WaitUntilAsync(() => session1!.HelloReceived, cts.Token);

                // Supersede session 1 and clear persisted trust (as a downgraded legacy replacement does).
                server.Sessions.Disconnect(token.ClusterId, "Superseded by legacy replacement.");
                await server.ClearTrustedCaFingerprintsAsync(token.ClusterId);
            }
            finally
            {
                clusterLock.Release();
            }

            // Wait until session 1 finishes unwinding Connect() after acquiring clusterLock and seeing IsCurrent == false.
            await WaitUntilAsync(() => session1!.IsDisposed, cts.Token);
            Assert.True(session1!.DisconnectedToken.IsCancellationRequested);
        }

        var finalOverview = await server.Coordinator.GetOverviewAsync(cts.Token);
        Assert.False(finalOverview.ReadyToPromote);
        Assert.False(Assert.Single(finalOverview.Agents).HasStagedCa);
        await Assert.ThrowsAsync<AgentPkiRotationBlockedException>(() =>
            server.Coordinator.PromoteNextCaAsync(force: false, cts.Token));
    }

    [Fact]
    public void AgentSession_DisconnectedToken_RemainsReadableAfterDispose()
    {
        var session = new AgentSession("cluster-disposed", new NoOpServerStreamWriter());
        Assert.False(session.IsDisposed);
        Assert.False(session.DisconnectedToken.IsCancellationRequested);

        session.Dispose();

        Assert.True(session.IsDisposed);
        Assert.True(session.DisconnectedToken.IsCancellationRequested);
    }

    [Fact]
    public void PromoteNextCa_WhenServerCertPersistenceFails_PreservesStagedFilesAndSucceedsOnRetryWithoutRestart()
    {
        using var dataDir = new TempDirectory();
        using var ca = new AgentCertificateAuthority(dataDir.Path);
        var originalCaFp = ca.CaFingerprintSha256;
        var originalServerSerial = ca.ServerCertificate.SerialNumber;

        Assert.True(ca.StageNextCa());
        var stagedNextFp = ca.GetSnapshot().NextCaFingerprintSha256!;

        // Inject an I/O failure right before server.pem persistence.
        Assert.Throws<IOException>(() =>
            ca.PromoteNextCa(phase =>
            {
                if (phase == "before-server-persist")
                {
                    throw new IOException("Simulated disk full while writing server.pem.");
                }
            }));

        // In-memory state stays Staged, live server cert is unchanged, and ca-next.* remain intact on disk.
        Assert.Equal(AgentCaRotationPhase.Staged, ca.RotationPhase);
        Assert.Equal(originalCaFp, ca.CaFingerprintSha256);
        Assert.Equal(originalServerSerial, ca.ServerCertificate.SerialNumber);
        var pkiDir = Path.Combine(dataDir.Path, "agent-pki");
        Assert.True(File.Exists(Path.Combine(pkiDir, AgentCertificateAuthority.NextCaCertFileName)));
        Assert.True(File.Exists(Path.Combine(pkiDir, AgentCertificateAuthority.NextCaKeyFileName)));

        // Retrying PromoteNextCa on the same instance (without restart) succeeds cleanly and converges disk + memory.
        Assert.True(ca.PromoteNextCa());
        var snap = ca.GetSnapshot();
        Assert.Equal(AgentCaRotationPhase.Transitioning, snap.RotationPhase);
        Assert.Equal(stagedNextFp, snap.ActiveCaFingerprintSha256);
        Assert.Equal(originalCaFp, snap.PreviousCaFingerprintSha256);
        Assert.NotEqual(originalServerSerial, snap.ServerCertificateSerial);
        Assert.False(File.Exists(Path.Combine(pkiDir, AgentCertificateAuthority.NextCaCertFileName)));
        Assert.False(File.Exists(Path.Combine(pkiDir, AgentCertificateAuthority.NextCaKeyFileName)));
        Assert.True(AgentIdentity.ValidateServerAgainstCa(ca.ServerCertificate, ca.CaCertificate));
    }

    [Fact]
    public async Task LiveServerCertRotation_ConnectedAgentStaysConnected_AndNewHandshakesSeeRotatedCert()
    {
        // Start 35 days in the past with a 60-day cert so both initial and rotated certs are valid at real wall-clock UTC now.
        var clock = new MutableTimeProvider(DateTimeOffset.UtcNow.AddDays(-35));
        var pkiOptions = new AgentPkiOptions
        {
            ServerCertificateLifetime = TimeSpan.FromDays(60),
            ServerCertificateRenewalWindow = TimeSpan.FromDays(30),
            RotationCheckInterval = TimeSpan.FromMilliseconds(100),
            TimeProvider = clock
        };

        await using var server = await RotationTestControlPlane.StartAsync(pkiOptions);
        using var agent1Dir = new TempDirectory();
        using var agent2Dir = new TempDirectory();
        using var dummyDocker = new DockerService("/nonexistent/docker.sock");
        using var dummyCaddy = CaddyService.ConnectToSocket("/nonexistent/caddy.sock");

        var token1 = await server.CreateTokenAsync("cluster-1");
        var runner1 = CreateRunner(server, agent1Dir.Path, token1.Token, new AgentCommandHandler(dummyDocker, dummyCaddy));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var run1 = runner1.RunAsync(ct: cts.Token);
        Task? run2 = null;
        try
        {
            await WaitForConnectedSessionAsync(server, token1.ClusterId, cts.Token);

            var initialPresentedSerial = await ProbePresentedServerCertSerialAsync(server.GrpcAddress, cts.Token);
            Assert.Equal(server.Ca.ServerCertificate.SerialNumber, initialPresentedSerial);

            // Advance the clock to UtcNow (25 days left -> inside the 30-day renewal window) and run a maintenance tick.
            clock.Advance(TimeSpan.FromDays(35));
            await server.Coordinator.RunMaintenanceTickAsync(cts.Token);

            var rotatedSerial = server.Ca.ServerCertificate.SerialNumber;
            Assert.NotEqual(initialPresentedSerial, rotatedSerial);

            // Existing connected agent stays connected and continues serving RPCs.
            Assert.True(server.Sessions.TryGet(token1.ClusterId, out var session1));
            var pong = await session1!.SendCommandAsync(
                new ControlMessage { Ping = new PingRequest { UnixTimeMs = 12345 } },
                TimeSpan.FromSeconds(5),
                cts.Token);
            Assert.Equal(AgentMessage.PayloadOneofCase.Pong, pong.PayloadCase);
            Assert.True(pong.Pong.UnixTimeMs > 0);

            // New TLS handshakes receive the rotated server certificate without restarting Kestrel,
            // served directly through Kestrel's dynamic ServerCertificateSelector callback.
            var newPresentedSerial = await ProbePresentedServerCertSerialAsync(server.GrpcAddress, cts.Token);
            Assert.Equal(rotatedSerial, newPresentedSerial);
            Assert.True(server.SelectorInvocations >= 2, $"Expected ServerCertificateSelector to be invoked across handshakes, got {server.SelectorInvocations}.");

            // A second agent enrolls and connects seamlessly against the rotated server certificate.
            var token2 = await server.CreateTokenAsync("cluster-2");
            var runner2 = CreateRunner(server, agent2Dir.Path, token2.Token, new AgentCommandHandler(dummyDocker, dummyCaddy));
            run2 = runner2.RunAsync(ct: cts.Token);
            await WaitForConnectedSessionAsync(server, token2.ClusterId, cts.Token);

            Assert.True(server.Sessions.TryGet(token2.ClusterId, out var session2));
            var pong2 = await session2!.SendCommandAsync(
                new ControlMessage { Ping = new PingRequest { UnixTimeMs = 67890 } },
                TimeSpan.FromSeconds(5),
                cts.Token);
            Assert.Equal(AgentMessage.PayloadOneofCase.Pong, pong2.PayloadCase);
            Assert.True(pong2.Pong.UnixTimeMs > 0);
        }
        finally
        {
            cts.Cancel();
            await run1;
            if (run2 is not null)
            {
                await run2;
            }
        }
    }

    [Fact]
    public async Task ZeroDowntimeCaRotation_ConnectedAgentMigratesThroughAllThreePhasesWithoutReenrollment()
    {
        await using var server = await RotationTestControlPlane.StartAsync();
        using var agentDir = new TempDirectory();
        using var dummyDocker = new DockerService("/nonexistent/docker.sock");
        using var dummyCaddy = CaddyService.ConnectToSocket("/nonexistent/caddy.sock");

        var originalCaFp = server.Ca.CaFingerprintSha256;
        var token = await server.CreateTokenAsync("prod-swarm");
        var runner = CreateRunner(server, agentDir.Path, token.Token, new AgentCommandHandler(dummyDocker, dummyCaddy));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var running = runner.RunAsync(ct: cts.Token);
        try
        {
            await WaitForConnectedSessionAsync(server, token.ClusterId, cts.Token);

            // Capture a copy of the original CA #1 client credential before rotation to prove it is rejected after Retire.
            Assert.True(AgentIdentity.TryLoad(agentDir.Path, out var preRotationCreds));
            using var staleOldCaCreds = preRotationCreds!;

            // Phase 1: Stage next CA -> dual-CA bundle pushed live to connected agent.
            var stagedOverview = await server.Coordinator.StageNextCaAsync(cts.Token);
            Assert.Equal(AgentCaRotationPhase.Staged, stagedOverview.Snapshot.RotationPhase);
            var nextCaFp = stagedOverview.Snapshot.NextCaFingerprintSha256!;
            Assert.NotEqual(originalCaFp, nextCaFp);
            Assert.True(stagedOverview.ReadyToPromote);
            Assert.Single(stagedOverview.Agents);
            Assert.True(stagedOverview.Agents[0].HasStagedCa);

            // Verify agent persisted both CAs to disk.
            Assert.True(AgentIdentity.TryLoad(agentDir.Path, out var dualCreds));
            Assert.NotNull(dualCreds);
            using (dualCreds)
            {
                Assert.Equal(2, dualCreds.TrustedCaCertificates.Count);
                Assert.Contains(originalCaFp, dualCreds.TrustedCaFingerprints);
                Assert.Contains(nextCaFp, dualCreds.TrustedCaFingerprints);
            }

            // Phase 2: Promote next CA -> server cert rotates under CA #2, agent renews client cert under CA #2 and reconnects.
            var serverSerialBeforePromote = server.Ca.ServerCertificate.SerialNumber;
            var promotedOverview = await server.Coordinator.PromoteNextCaAsync(force: false, cts.Token);
            Assert.Equal(AgentCaRotationPhase.Transitioning, promotedOverview.Snapshot.RotationPhase);
            Assert.Equal(nextCaFp, promotedOverview.Snapshot.ActiveCaFingerprintSha256);
            Assert.Equal(originalCaFp, promotedOverview.Snapshot.PreviousCaFingerprintSha256);
            Assert.NotEqual(serverSerialBeforePromote, promotedOverview.Snapshot.ServerCertificateSerial);

            // Wait for the agent to complete Renew() + Connect() with its new CA #2 client certificate.
            await WaitUntilAsync(async () =>
            {
                var ov = await server.Coordinator.GetOverviewAsync(cts.Token);
                return ov.ReadyToRetire && ov.Agents.All(a => a.Connected && a.UsingActiveCa);
            }, cts.Token);

            // Verify live Ping works on the rotated connection.
            Assert.True(server.Sessions.TryGet(token.ClusterId, out var rotatedSession));
            var pong = await rotatedSession!.SendCommandAsync(
                new ControlMessage { Ping = new PingRequest { UnixTimeMs = 4242 } },
                TimeSpan.FromSeconds(5),
                cts.Token);
            Assert.Equal(AgentMessage.PayloadOneofCase.Pong, pong.PayloadCase);
            Assert.True(pong.Pong.UnixTimeMs > 0);

            // Phase 3: Retire previous CA -> trust pruned to [CA #2], old-CA client cert rejected.
            var retiredOverview = await server.Coordinator.RetirePreviousCaAsync(force: false, cts.Token);
            Assert.Equal(AgentCaRotationPhase.Steady, retiredOverview.Snapshot.RotationPhase);
            Assert.Equal(nextCaFp, retiredOverview.Snapshot.ActiveCaFingerprintSha256);
            Assert.Null(retiredOverview.Snapshot.PreviousCaFingerprintSha256);

            // Verify agent pruned its on-disk ca.crt to only the new active CA.
            Assert.True(AgentIdentity.TryLoad(agentDir.Path, out var finalCreds));
            Assert.NotNull(finalCreds);
            using (finalCreds)
            {
                Assert.Single(finalCreds.TrustedCaCertificates);
                Assert.Equal(nextCaFp, finalCreds.TrustedCaFingerprints[0]);
            }

            // Confirm the stale client cert signed by retired CA #1 is now rejected by ValidateClientCertificate and Renew().
            Assert.False(server.Ca.ValidateClientCertificate(staleOldCaCreds.ClientCertificate, out _, out _, out var err));
            Assert.NotNull(err);

            using var staleHandler = new SocketsHttpHandler
            {
                SslOptions = new SslClientAuthenticationOptions
                {
                    ClientCertificates = new X509CertificateCollection { staleOldCaCreds.ClientCertificate },
                    RemoteCertificateValidationCallback = (_, _, _, _) => true
                }
            };
            using var staleChannel = GrpcChannel.ForAddress(server.GrpcAddress, new GrpcChannelOptions { HttpHandler = staleHandler });
            var staleClient = new AgentApp::Unhost.Agent.V1.AgentControl.AgentControlClient(staleChannel);
            var (csrDer, _) = AgentIdentity.CreateCsr("stale-agent");
            var rpcEx = await Assert.ThrowsAsync<RpcException>(() =>
                staleClient.RenewAsync(new AgentApp::Unhost.Agent.V1.RenewRequest { CsrDer = Google.Protobuf.ByteString.CopyFrom(csrDer) }, cancellationToken: cts.Token).ResponseAsync);
            Assert.Equal(StatusCode.Unauthenticated, rpcEx.StatusCode);
        }
        finally
        {
            cts.Cancel();
            await running;
        }
    }

    [Fact]
    public async Task CaRotation_OfflineAgentBlocksPromoteUntilReconnectsAndSyncs()
    {
        await using var server = await RotationTestControlPlane.StartAsync();
        using var agent1Dir = new TempDirectory();
        using var agent2Dir = new TempDirectory();
        using var dummyDocker = new DockerService("/nonexistent/docker.sock");
        using var dummyCaddy = CaddyService.ConnectToSocket("/nonexistent/caddy.sock");

        var token1 = await server.CreateTokenAsync("online-agent");
        var token2 = await server.CreateTokenAsync("offline-agent");
        var runner1 = CreateRunner(server, agent1Dir.Path, token1.Token, new AgentCommandHandler(dummyDocker, dummyCaddy));
        var runner2 = CreateRunner(server, agent2Dir.Path, token2.Token, new AgentCommandHandler(dummyDocker, dummyCaddy));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        // Enroll agent2 once, then keep it offline during StageNextCa.
        using (var enrolled2 = await runner2.EnsureEnrolledAsync(cts.Token))
        {
            Assert.Equal(token2.ClusterId, enrolled2.ClusterId);
        }

        var run1 = runner1.RunAsync(ct: cts.Token);
        Task? run2 = null;
        try
        {
            await WaitForConnectedSessionAsync(server, token1.ClusterId, cts.Token);

            // Stage next CA while agent2 is offline.
            var staged = await server.Coordinator.StageNextCaAsync(cts.Token);
            Assert.False(staged.ReadyToPromote);
            Assert.Contains(staged.Agents, a => a.ClusterId == token1.ClusterId && a.HasStagedCa);
            Assert.Contains(staged.Agents, a => a.ClusterId == token2.ClusterId && !a.HasStagedCa);

            // Non-forced promotion is blocked to protect the offline agent from lockout.
            await Assert.ThrowsAsync<AgentPkiRotationBlockedException>(() =>
                server.Coordinator.PromoteNextCaAsync(force: false, cts.Token));

            // Bring agent2 online: Connect() automatically pushes the dual-CA trust bundle.
            run2 = runner2.RunAsync(ct: cts.Token);
            await WaitUntilAsync(async () =>
            {
                var ov = await server.Coordinator.GetOverviewAsync(cts.Token);
                return ov.ReadyToPromote;
            }, cts.Token);

            // Now Promote succeeds cleanly and both agents converge onto the new CA.
            await server.Coordinator.PromoteNextCaAsync(force: false, cts.Token);
            await WaitUntilAsync(async () =>
            {
                var ov = await server.Coordinator.GetOverviewAsync(cts.Token);
                return ov.ReadyToRetire && ov.Agents.Count == 2 && ov.Agents.All(a => a.UsingActiveCa);
            }, cts.Token);

            var retired = await server.Coordinator.RetirePreviousCaAsync(force: false, cts.Token);
            Assert.Equal(AgentCaRotationPhase.Steady, retired.Snapshot.RotationPhase);
        }
        finally
        {
            cts.Cancel();
            await run1;
            if (run2 is not null)
            {
                await run2;
            }
        }
    }

    [Fact]
    public async Task AgentPkiEndpoints_RenewAndThreeStageRotation_EnforcePhaseGuards()
    {
        using var factory = new ApiFactory { DeploymentPollIntervalMs = 60_000 };
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        await DockerApiTests.SignInAsync(client);

        using var initialResp = await client.GetAsync("/api/agents/pki");
        Assert.Equal(HttpStatusCode.OK, initialResp.StatusCode);
        Assert.True(initialResp.Headers.CacheControl?.NoStore);
        var initial = await initialResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("steady", initial.GetProperty("rotationPhase").GetString());
        var initialSerial = initial.GetProperty("serverCertificateSerial").GetString()!;
        var initialCaFp = initial.GetProperty("activeCaFingerprintSha256").GetString()!;

        // Out-of-phase promote and retire return 409 Conflict.
        using var badPromote = await client.PostAsJsonAsync("/api/agents/pki/ca/promote", new { force = false });
        Assert.Equal(HttpStatusCode.Conflict, badPromote.StatusCode);
        using var badRetire = await client.PostAsJsonAsync("/api/agents/pki/ca/retire", new { force = false });
        Assert.Equal(HttpStatusCode.Conflict, badRetire.StatusCode);

        // Force-renew server certificate rotates serial immediately.
        using var renewResp = await client.PostAsync("/api/agents/pki/server-certificate/renew", null);
        Assert.Equal(HttpStatusCode.OK, renewResp.StatusCode);
        var renewed = await renewResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.NotEqual(initialSerial, renewed.GetProperty("serverCertificateSerial").GetString());

        // Stage -> Promote -> Retire with zero enrolled agents succeeds cleanly.
        using var stageResp = await client.PostAsync("/api/agents/pki/ca/stage", null);
        Assert.Equal(HttpStatusCode.OK, stageResp.StatusCode);
        var staged = await stageResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("staged", staged.GetProperty("rotationPhase").GetString());
        Assert.True(staged.GetProperty("readyToPromote").GetBoolean());
        var nextCaFp = staged.GetProperty("nextCaFingerprintSha256").GetString()!;
        Assert.NotEqual(initialCaFp, nextCaFp);

        using var promoteResp = await client.PostAsJsonAsync("/api/agents/pki/ca/promote", new { force = false });
        Assert.Equal(HttpStatusCode.OK, promoteResp.StatusCode);
        var promoted = await promoteResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("transitioning", promoted.GetProperty("rotationPhase").GetString());
        Assert.Equal(nextCaFp, promoted.GetProperty("activeCaFingerprintSha256").GetString());
        Assert.Equal(initialCaFp, promoted.GetProperty("previousCaFingerprintSha256").GetString());
        Assert.True(promoted.GetProperty("readyToRetire").GetBoolean());

        // Staging again while transitioning returns 409 Conflict.
        using var badStage = await client.PostAsync("/api/agents/pki/ca/stage", null);
        Assert.Equal(HttpStatusCode.Conflict, badStage.StatusCode);

        using var retireResp = await client.PostAsJsonAsync("/api/agents/pki/ca/retire", new { force = false });
        Assert.Equal(HttpStatusCode.OK, retireResp.StatusCode);
        var retired = await retireResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("steady", retired.GetProperty("rotationPhase").GetString());
        Assert.Equal(nextCaFp, retired.GetProperty("activeCaFingerprintSha256").GetString());
    }

    [Fact]
    public async Task ControlPlaneBackup_MidCaRotation_PreservesStagedCaAndRestrictedPermissions()
    {
        using var targetDir = new TempDirectory();
        string activeFp;
        string nextFp;
        byte[] archiveBytes;
        const string passphrase = "correct-horse-battery-staple-42";

        using (var sourceFactory = new ApiFactory { DeploymentPollIntervalMs = 60_000 })
        {
            using var sourceClient = sourceFactory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
            await DockerApiTests.SignInAsync(sourceClient);
            var sourceCa = sourceFactory.Services.GetRequiredService<AgentCertificateAuthority>();
            Assert.True(sourceCa.StageNextCa());
            var snap = sourceCa.GetSnapshot();
            activeFp = snap.ActiveCaFingerprintSha256;
            nextFp = snap.NextCaFingerprintSha256!;

            var archiveService = sourceFactory.Services.GetRequiredService<IControlPlaneBackupArchive>();
            var created = await archiveService.CreateEncryptedArchiveAsync(passphrase, CancellationToken.None);
            archiveBytes = created.EncryptedBytes;
        }

        using (var targetFactory = new ApiFactory(targetDir.Path) { DeploymentPollIntervalMs = 60_000 })
        {
            using var _ = targetFactory.CreateClient();
            var targetArchiveService = targetFactory.Services.GetRequiredService<IControlPlaneBackupArchive>();
            await targetArchiveService.StageEncryptedArchiveAsync(archiveBytes, passphrase, CancellationToken.None);
        }

        var applied = ControlPlaneBackupApplier.ApplyPendingRestoreIfPresent(targetDir.Path);
        Assert.True(applied);

        var restoredNextKey = Path.Combine(targetDir.Path, "agent-pki", AgentCertificateAuthority.NextCaKeyFileName);
        Assert.True(File.Exists(restoredNextKey));
        if (!OperatingSystem.IsWindows())
        {
            const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            Assert.Equal(ownerOnly, File.GetUnixFileMode(restoredNextKey));
        }

        using var restoredCa = new AgentCertificateAuthority(targetDir.Path);
        var restoredSnap = restoredCa.GetSnapshot();
        Assert.Equal(AgentCaRotationPhase.Staged, restoredSnap.RotationPhase);
        Assert.Equal(activeFp, restoredSnap.ActiveCaFingerprintSha256);
        Assert.Equal(nextFp, restoredSnap.NextCaFingerprintSha256);
    }

    private static AgentRunner CreateRunner(
        RotationTestControlPlane server,
        string dataDir,
        string joinToken,
        AgentCommandHandler handler) =>
        new(new AgentOptions(
            ControlPlaneUrl: server.GrpcAddress,
            DataDirectory: dataDir,
            JoinToken: joinToken,
            CaFingerprintSha256: server.Ca.CaFingerprintSha256,
            DockerSocketPath: "/nonexistent/docker.sock",
            CaddyAdminSocketPath: "/nonexistent/caddy.sock",
            AgentVersion: "0.1.0-test",
            CaCertificateBase64: Convert.ToBase64String(server.Ca.ExportActiveCaRawData())),
            handler);

    private static async Task<string> ProbePresentedServerCertSerialAsync(string grpcAddress, CancellationToken ct)
    {
        var uri = new Uri(grpcAddress);
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(uri.Host, uri.Port, ct);
        string? serial = null;
        await using var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false, (_, cert, _, _) =>
        {
            if (cert is not null)
            {
                using var x509 = X509CertificateLoader.LoadCertificate(cert.GetRawCertData());
                serial = x509.SerialNumber;
            }
            return true;
        });
        await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = uri.Host,
            ApplicationProtocols = [SslApplicationProtocol.Http2]
        }, ct);

        Assert.NotNull(serial);
        return serial!;
    }

    private static Task WaitForConnectedSessionAsync(
        RotationTestControlPlane server,
        string clusterId,
        CancellationToken ct) =>
        WaitUntilAsync(() => server.Sessions.TryGet(clusterId, out var session) && session is { HelloReceived: true }, ct);

    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken ct)
    {
        while (!condition())
        {
            await Task.Delay(50, ct);
        }
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, CancellationToken ct)
    {
        while (!await condition())
        {
            await Task.Delay(50, ct);
        }
    }

    private sealed class NoOpServerStreamWriter : IServerStreamWriter<ControlMessage>
    {
        public WriteOptions? WriteOptions { get; set; }
        public Task WriteAsync(ControlMessage message) => Task.CompletedTask;
    }

    private sealed class MutableTimeProvider(DateTimeOffset initialUtc) : TimeProvider
    {
        private DateTimeOffset _now = initialUtc;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    private sealed class RotationTestControlPlane : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly TempDirectory _dataDir;
        private readonly Func<int> _getSelectorInvocations;

        private RotationTestControlPlane(
            WebApplication app,
            TempDirectory dataDir,
            AgentCertificateAuthority ca,
            AgentSessionRegistry sessions,
            AgentPkiCoordinator coordinator,
            string grpcAddress,
            Func<int> getSelectorInvocations)
        {
            _app = app;
            _dataDir = dataDir;
            Ca = ca;
            Sessions = sessions;
            Coordinator = coordinator;
            GrpcAddress = grpcAddress;
            _getSelectorInvocations = getSelectorInvocations;
        }

        public AgentCertificateAuthority Ca { get; }
        public AgentSessionRegistry Sessions { get; }
        public AgentPkiCoordinator Coordinator { get; }
        public string GrpcAddress { get; }
        public int SelectorInvocations => _getSelectorInvocations();

        public async Task<IssuedJoinToken> CreateTokenAsync(string? label = null)
        {
            using var scope = _app.Services.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<IAgentEnrollmentStore>();
            return await store.CreateTokenAsync(label);
        }

        public async Task ClearTrustedCaFingerprintsAsync(string clusterId)
        {
            using var scope = _app.Services.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<IAgentEnrollmentStore>();
            await store.ClearTrustedCaFingerprintsAsync(clusterId);
        }

        public static async Task<RotationTestControlPlane> StartAsync(AgentPkiOptions? pkiOptions = null)
        {
            var dataDir = new TempDirectory();
            var options = pkiOptions ?? new AgentPkiOptions();
            var ca = new AgentCertificateAuthority(dataDir.Path, options: options);
            var sessions = new AgentSessionRegistry();

            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            var connectionString = builder.Services.AddUnhostDatabase(dataDir.Path);
            builder.Services.AddSingleton(options);
            builder.Services.AddSingleton(ca);
            builder.Services.AddSingleton(sessions);
            builder.Services.AddSingleton<AgentPkiCoordinator>();
            builder.Services.AddGrpc();

            var selectorInvocations = 0;
            builder.WebHost.ConfigureKestrel(kestrel =>
            {
                kestrel.Listen(IPAddress.Loopback, 0, listen =>
                {
                    listen.Protocols = HttpProtocols.Http2;
                    listen.UseHttps(https =>
                    {
                        https.ServerCertificateSelector = (_, _) =>
                        {
                            Interlocked.Increment(ref selectorInvocations);
                            return ca.ServerCertificate;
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
            var coordinator = app.Services.GetRequiredService<AgentPkiCoordinator>();

            return new RotationTestControlPlane(app, dataDir, ca, sessions, coordinator, grpcAddress, () => Volatile.Read(ref selectorInvocations));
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
            "unhost-pki-tests-" + Guid.NewGuid().ToString("N"));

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
