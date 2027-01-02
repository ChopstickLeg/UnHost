using System.Collections.Concurrent;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.Extensions.Logging.Abstractions;
using Unhost.Agent.V1;
using Unhost.Caddy;
using Unhost.Docker;

namespace Unhost.Agent;

public sealed record AgentOptions(
    string ControlPlaneUrl,
    string DataDirectory,
    string? JoinToken,
    string? CaFingerprintSha256,
    string DockerSocketPath,
    string CaddyAdminSocketPath,
    string AgentVersion,
    string? ImageDigest = null,
    string? CaCertificateBase64 = null,
    string? RegistryProxyListenAddress = null);

public sealed class AgentRunner(AgentOptions options, AgentCommandHandler? commandHandler = null)
{
    private const int MaxGrpcMessageBytes = 16 * 1024 * 1024;
    private static readonly TimeSpan RenewalCheckInterval = TimeSpan.FromHours(12);
    private int _registryProxyBoundPort;

    public int RegistryProxyBoundPort => Volatile.Read(ref _registryProxyBoundPort);

    public static Uri ValidateControlPlaneUrl(string rawUrl)
    {
        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment) ||
            (uri.AbsolutePath != "/" && !string.IsNullOrEmpty(uri.AbsolutePath)))
        {
            throw new InvalidOperationException(
                "UNHOST_CONTROL_PLANE_URL must be an absolute HTTPS origin without credentials, path, query, or fragment.");
        }

        return uri;
    }

    public async Task<AgentCredentials> EnsureEnrolledAsync(CancellationToken ct)
    {
        var controlPlaneUri = ValidateControlPlaneUrl(options.ControlPlaneUrl);

        if (AgentIdentity.TryLoad(options.DataDirectory, out var existing) && existing is not null)
        {
            return existing;
        }

        if (string.IsNullOrWhiteSpace(options.JoinToken))
        {
            throw new InvalidOperationException("UNHOST_JOIN_TOKEN is required when the agent is not yet enrolled.");
        }

        if (string.IsNullOrWhiteSpace(options.CaFingerprintSha256))
        {
            throw new InvalidOperationException("UNHOST_CA_FINGERPRINT is required when the agent is not yet enrolled.");
        }

        var (csrDer, privateKeyPem) = AgentIdentity.CreateCsr(Environment.MachineName);

        // Linux TLS stacks may omit the root from the presented chain.
        using var root = string.IsNullOrWhiteSpace(options.CaCertificateBase64)
            ? null
            : X509CertificateLoader.LoadCertificate(Convert.FromBase64String(options.CaCertificateBase64));
        if (root is not null && !AgentIdentity.FingerprintsEqual(
                AgentIdentity.ComputeSha256Fingerprint(root), options.CaFingerprintSha256))
            throw new InvalidOperationException("The supplied CA does not match the pinned fingerprint.");

        using var enrollHandler = new SocketsHttpHandler
        {
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, cert, chain, sslErrors) =>
                    root is not null
                        ? AgentIdentity.ValidateServerAgainstCa(cert, root, sslErrors)
                        : AgentIdentity.ValidateServerAgainstPinnedCaFingerprint(cert, chain, options.CaFingerprintSha256, sslErrors)
            }
        };

        using var channel = GrpcChannel.ForAddress(controlPlaneUri, new GrpcChannelOptions
        {
            HttpHandler = enrollHandler,
            MaxReceiveMessageSize = MaxGrpcMessageBytes,
            MaxSendMessageSize = MaxGrpcMessageBytes
        });

        var client = new AgentControl.AgentControlClient(channel);
        var response = await client.EnrollAsync(new EnrollRequest
        {
            JoinToken = options.JoinToken,
            CsrDer = ByteString.CopyFrom(csrDer),
            Hostname = Environment.MachineName,
            AgentVersion = options.AgentVersion
        }, cancellationToken: ct);

        var caBundlePem = response.CaBundlePem.IsEmpty ? null : response.CaBundlePem.ToStringUtf8();
        return AgentIdentity.Save(
            options.DataDirectory,
            response.ClusterId,
            response.CaCertificatePem.ToStringUtf8(),
            response.ClientCertificatePem.ToStringUtf8(),
            privateKeyPem,
            expectedCaFingerprintSha256: options.CaFingerprintSha256,
            caBundlePem: caBundlePem);
    }

    public async Task<AgentCredentials> RenewCertificateAsync(AgentCredentials current, CancellationToken ct)
    {
        var controlPlaneUri = ValidateControlPlaneUrl(options.ControlPlaneUrl);
        var (csrDer, privateKeyPem) = AgentIdentity.CreateCsr(Environment.MachineName);

        using var handler = CreateMtlsHandler(current);
        using var channel = GrpcChannel.ForAddress(controlPlaneUri, new GrpcChannelOptions
        {
            HttpHandler = handler,
            MaxReceiveMessageSize = MaxGrpcMessageBytes,
            MaxSendMessageSize = MaxGrpcMessageBytes
        });

        var client = new AgentControl.AgentControlClient(channel);
        var response = await client.RenewAsync(new RenewRequest
        {
            CsrDer = ByteString.CopyFrom(csrDer)
        }, cancellationToken: ct);

        // Renew() is authenticated over mTLS against the agent's current trust store, and still
        // enforces the overlap invariant so a rotated bundle must share at least one CA with the
        // currently trusted bundle ([old] -> [old, new] -> [new, old] -> [new]).
        var caBundlePem = response.CaBundlePem.IsEmpty ? null : response.CaBundlePem.ToStringUtf8();
        return AgentIdentity.Save(
            options.DataDirectory,
            response.ClusterId,
            response.CaCertificatePem.ToStringUtf8(),
            response.ClientCertificatePem.ToStringUtf8(),
            privateKeyPem,
            expectedCaFingerprintSha256: null,
            caBundlePem: caBundlePem,
            requiredOverlapFingerprints: current.TrustedCaFingerprints);
    }

    public async Task RunAsync(Action? onConnected = null, CancellationToken ct = default)
    {
        var controlPlaneUri = ValidateControlPlaneUrl(options.ControlPlaneUrl);
        var credentials = await EnsureEnrolledAsync(ct);

        using var docker = commandHandler is null ? new DockerService(options.DockerSocketPath) : null;
        using var caddy = commandHandler is null ? CaddyService.ConnectToSocket(options.CaddyAdminSocketPath) : null;
        var dispatcher = commandHandler ?? new AgentCommandHandler(docker!, caddy!, CaddyService.AdminDirectory, options.CaddyAdminSocketPath);
        var logStreams = new ServiceLogStreams(dispatcher.Docker, NullLogger<ServiceLogStreams>.Instance);

        AgentRegistryProxy? registryProxy = null;
        if (AgentRegistryProxy.TryParseListenEndPoint(options.RegistryProxyListenAddress, out var proxyEndPoint) &&
            proxyEndPoint is not null)
        {
            try
            {
                registryProxy = new AgentRegistryProxy(proxyEndPoint);
                Volatile.Write(ref _registryProxyBoundPort, registryProxy.BoundPort);
                Console.WriteLine($"Internal registry pull proxy listening on {proxyEndPoint.Address}:{registryProxy.BoundPort}.");
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Could not start internal registry pull proxy on {proxyEndPoint}: {ex.Message}");
            }
        }

        var backoff = TimeSpan.FromSeconds(1);
        var renewalBackoff = TimeSpan.FromSeconds(5);
        var nextForcedRenewalAllowedAt = DateTimeOffset.MinValue;
        var forceRenewal = false;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                if ((forceRenewal && DateTimeOffset.UtcNow >= nextForcedRenewalAllowedAt) ||
                    (!forceRenewal && AgentIdentity.NeedsRenewal(credentials.ClientCertificate) && DateTimeOffset.UtcNow >= nextForcedRenewalAllowedAt))
                {
                    try
                    {
                        var renewed = await RenewCertificateAsync(credentials, ct);
                        credentials.Dispose();
                        credentials = renewed;
                        forceRenewal = false;
                        renewalBackoff = TimeSpan.FromSeconds(5);
                        nextForcedRenewalAllowedAt = DateTimeOffset.MinValue;
                        Console.WriteLine($"Renewed agent client certificate for cluster '{credentials.ClusterId}'.");
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        nextForcedRenewalAllowedAt = DateTimeOffset.UtcNow.Add(renewalBackoff);
                        Console.Error.WriteLine(
                            $"Certificate renewal failed ({ex.GetType().Name}: {ex.Message}). Continuing with current certificate; next renewal retry after {renewalBackoff.TotalSeconds:0}s.");
                        renewalBackoff = TimeSpan.FromSeconds(Math.Min(renewalBackoff.TotalSeconds * 2, 300));
                        forceRenewal = false;
                    }
                }

                // Keep the credentials referenced by SocketsHttpHandler alive until both handler and channel are disposed.
                var connectionCredentials = credentials;
                AgentCredentials? updatedCredentials = null;
                var renewTriggered = false;

                try
                {
                    using var handler = CreateMtlsHandler(connectionCredentials);
                    using var channel = GrpcChannel.ForAddress(controlPlaneUri, new GrpcChannelOptions
                    {
                        HttpHandler = handler,
                        MaxReceiveMessageSize = MaxGrpcMessageBytes,
                        MaxSendMessageSize = MaxGrpcMessageBytes
                    });

                    var client = new AgentControl.AgentControlClient(channel);
                    using var connection = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    using var call = client.Connect(cancellationToken: connection.Token);
                    using var writeLock = new SemaphoreSlim(1, 1);

                    var hello = new HelloNotice
                    {
                        ClusterId = connectionCredentials.ClusterId,
                        AgentVersion = options.AgentVersion,
                        ImageDigest = options.ImageDigest ?? string.Empty,
                        Hostname = Environment.MachineName,
                        RegistryProxyEnabled = registryProxy is not null,
                        RegistryProxyPort = registryProxy?.BoundPort ?? 0
                    };
                    hello.TrustedCaFingerprints.AddRange(connectionCredentials.TrustedCaFingerprints);
                    registryProxy?.SetActiveChannel(channel);

                    await WriteAsync(call.RequestStream, writeLock, new AgentMessage { Hello = hello }, connection.Token);

                    var inFlight = new ConcurrentDictionary<Task, byte>();
                    var logs = new AgentLogStreams(
                        dispatcher.Docker,
                        logStreams,
                        message => WriteAsync(call.RequestStream, writeLock, message, connection.Token),
                        connection.Token);

                    var deferredRenewal = false;
                    var renewalWatcher = Task.Run(async () =>
                    {
                        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
                        var nextRegularCheck = DateTimeOffset.UtcNow.Add(RenewalCheckInterval);
                        while (await timer.WaitForNextTickAsync(connection.Token))
                        {
                            var now = DateTimeOffset.UtcNow;
                            if (Volatile.Read(ref deferredRenewal) && now >= nextForcedRenewalAllowedAt)
                            {
                                forceRenewal = true;
                                renewTriggered = true;
                                await connection.CancelAsync();
                                break;
                            }

                            if (now >= nextRegularCheck)
                            {
                                nextRegularCheck = now.Add(RenewalCheckInterval);
                                if (AgentIdentity.NeedsRenewal(connectionCredentials.ClientCertificate) &&
                                    now >= nextForcedRenewalAllowedAt)
                                {
                                    renewTriggered = true;
                                    await connection.CancelAsync();
                                    break;
                                }
                            }
                        }
                    }, CancellationToken.None);

                    try
                    {
                        await foreach (var command in call.ResponseStream.ReadAllAsync(connection.Token))
                        {
                            if (command.PayloadCase == ControlMessage.PayloadOneofCase.HelloAck)
                            {
                                backoff = TimeSpan.FromSeconds(1);
                                onConnected?.Invoke();
                                continue;
                            }

                            if (command.PayloadCase == ControlMessage.PayloadOneofCase.UpdateTrustBundle)
                            {
                                var update = command.UpdateTrustBundle;
                                var currentForUpdate = updatedCredentials ?? connectionCredentials;
                                try
                                {
                                    var nextCreds = AgentIdentity.UpdateTrustBundle(
                                        options.DataDirectory,
                                        currentForUpdate,
                                        update.CaBundlePem.ToStringUtf8());

                                    updatedCredentials?.Dispose();
                                    updatedCredentials = nextCreds;

                                    var shouldRenewNow = update.RenewClientCertificate &&
                                                         DateTimeOffset.UtcNow >= nextForcedRenewalAllowedAt;
                                    if (update.RenewClientCertificate && !shouldRenewNow)
                                    {
                                        // Keep the healthy stream open during renewal backoff and retry once the backoff window elapses.
                                        Volatile.Write(ref deferredRenewal, true);
                                    }

                                    var ack = new TrustBundleAck
                                    {
                                        RenewalScheduled = update.RenewClientCertificate
                                    };
                                    ack.TrustedCaFingerprints.AddRange(nextCreds.TrustedCaFingerprints);

                                    await WriteAsync(call.RequestStream, writeLock, new AgentMessage
                                    {
                                        RequestId = command.RequestId,
                                        TrustBundleAck = ack
                                    }, connection.Token);

                                    if (shouldRenewNow)
                                    {
                                        forceRenewal = true;
                                        renewTriggered = true;
                                        try { await call.RequestStream.CompleteAsync(); }
                                        catch { /* Best-effort graceful close so TrustBundleAck flushes before disconnect. */ }
                                        await connection.CancelAsync();
                                        break;
                                    }
                                }
                                catch (Exception ex) when (ex is not OperationCanceledException)
                                {
                                    await WriteAsync(call.RequestStream, writeLock, new AgentMessage
                                    {
                                        RequestId = command.RequestId,
                                        Error = new ErrorResponse
                                        {
                                            Code = "trust_bundle_update_failed",
                                            Message = ex.Message,
                                            StatusCode = 400
                                        }
                                    }, connection.Token);
                                }
                                continue;
                            }

                            if (command.FollowLogs is { } follow)
                            {
                                TrackTask(inFlight, logs.FollowAsync(command.RequestId, follow));
                            }
                            else if (command.PayloadCase == ControlMessage.PayloadOneofCase.StopLogs)
                            {
                                logs.Stop(command.StopLogs);
                            }
                            else
                            {
                                TrackTask(inFlight, DispatchAndReplyAsync(dispatcher, command, call.RequestStream, writeLock, connection.Token));
                            }
                        }
                    }
                    finally
                    {
                        await connection.CancelAsync();
                        try { await renewalWatcher; }
                        catch (OperationCanceledException) { }

                        var pending = inFlight.Keys.ToArray();
                        if (pending.Length > 0)
                        {
                            try { await Task.WhenAll(pending); }
                            catch { /* Individual tasks log/handle their own errors. */ }
                        }
                    }

                    if (!ct.IsCancellationRequested && !renewTriggered)
                    {
                        await Task.Delay(backoff, ct);
                        backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, 30));
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (RpcException ex) when (ex.StatusCode == StatusCode.Cancelled && ct.IsCancellationRequested)
                {
                    break;
                }
                catch (OperationCanceledException) when (renewTriggered)
                {
                    // Loop immediately to renew the certificate and reconnect.
                }
                catch (RpcException ex) when (ex.StatusCode == StatusCode.Cancelled && renewTriggered)
                {
                    // Loop immediately to renew the certificate and reconnect.
                }
                catch (RpcException ex) when (ex.StatusCode is StatusCode.Unauthenticated or StatusCode.PermissionDenied)
                {
                    var authDelay = TimeSpan.FromSeconds(Math.Clamp(backoff.TotalSeconds * 2, 30, 300));
                    Console.Error.WriteLine($"Agent authentication rejected ({ex.StatusCode}: {ex.Status.Detail}). Retrying in {authDelay.TotalSeconds:0}s.");
                    try { await Task.Delay(authDelay, ct); }
                    catch (OperationCanceledException) { break; }
                    backoff = authDelay;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"Agent stream disconnected ({ex.GetType().Name}: {ex.Message}). Retrying in {backoff.TotalSeconds:0}s.");
                    try { await Task.Delay(backoff, ct); }
                    catch (OperationCanceledException) { break; }
                    backoff = TimeSpan.FromSeconds(Math.Min(backoff.TotalSeconds * 2, 30));
                }
                finally
                {
                    registryProxy?.SetActiveChannel(null);
                    if (updatedCredentials is not null)
                    {
                        // Dispose the previous credentials now that channel + handler have exited scope.
                        credentials.Dispose();
                        credentials = updatedCredentials;
                    }
                }
            }
        }
        finally
        {
            if (registryProxy is not null)
            {
                Volatile.Write(ref _registryProxyBoundPort, 0);
                await registryProxy.DisposeAsync();
            }
            credentials.Dispose();
        }
    }

    private static SocketsHttpHandler CreateMtlsHandler(AgentCredentials credentials) =>
        new()
        {
            PooledConnectionIdleTimeout = Timeout.InfiniteTimeSpan,
            KeepAlivePingDelay = TimeSpan.FromSeconds(30),
            KeepAlivePingTimeout = TimeSpan.FromSeconds(10),
            EnableMultipleHttp2Connections = true,
            SslOptions = new SslClientAuthenticationOptions
            {
                ClientCertificates = new X509CertificateCollection { credentials.ClientCertificate },
                RemoteCertificateValidationCallback = (_, cert, _, sslErrors) =>
                    AgentIdentity.ValidateServerAgainstCas(cert, credentials.TrustedCaCertificates, sslErrors)
            }
        };

    private static void TrackTask(ConcurrentDictionary<Task, byte> inFlight, Task task)
    {
        inFlight.TryAdd(task, 0);
        _ = task.ContinueWith(
            static (completed, state) => ((ConcurrentDictionary<Task, byte>)state!).TryRemove(completed, out _),
            inFlight,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static async Task DispatchAndReplyAsync(
        AgentCommandHandler dispatcher,
        ControlMessage command,
        IClientStreamWriter<AgentMessage> writer,
        SemaphoreSlim writeLock,
        CancellationToken ct)
    {
        try
        {
            var reply = await dispatcher.HandleAsync(command, ct);
            await WriteAsync(writer, writeLock, reply, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Connection closed or agent shutting down.
        }
        catch (Exception ex) when (ex is IOException or RpcException or ObjectDisposedException or InvalidOperationException)
        {
            // Stream closed concurrently while replying.
        }
    }

    private static async Task WriteAsync(
        IClientStreamWriter<AgentMessage> writer,
        SemaphoreSlim writeLock,
        AgentMessage message,
        CancellationToken ct)
    {
        await writeLock.WaitAsync(ct);
        try
        {
            await writer.WriteAsync(message, ct);
        }
        finally
        {
            writeLock.Release();
        }
    }
}
