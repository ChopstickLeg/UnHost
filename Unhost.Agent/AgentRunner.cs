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
    string? CaCertificateBase64 = null);

public sealed class AgentRunner(AgentOptions options, AgentCommandHandler? commandHandler = null)
{
    private const int MaxGrpcMessageBytes = 16 * 1024 * 1024;
    private static readonly TimeSpan RenewalCheckInterval = TimeSpan.FromHours(12);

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

        return AgentIdentity.Save(
            options.DataDirectory,
            response.ClusterId,
            response.CaCertificatePem.ToStringUtf8(),
            response.ClientCertificatePem.ToStringUtf8(),
            privateKeyPem,
            options.CaFingerprintSha256);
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

        var expectedFingerprint = AgentIdentity.ComputeSha256Fingerprint(current.CaCertificate);
        return AgentIdentity.Save(
            options.DataDirectory,
            response.ClusterId,
            response.CaCertificatePem.ToStringUtf8(),
            response.ClientCertificatePem.ToStringUtf8(),
            privateKeyPem,
            expectedFingerprint);
    }

    public async Task RunAsync(Action? onConnected = null, CancellationToken ct = default)
    {
        var controlPlaneUri = ValidateControlPlaneUrl(options.ControlPlaneUrl);
        var credentials = await EnsureEnrolledAsync(ct);

        using var docker = commandHandler is null ? new DockerService(options.DockerSocketPath) : null;
        using var caddy = commandHandler is null ? CaddyService.ConnectToSocket(options.CaddyAdminSocketPath) : null;
        var dispatcher = commandHandler ?? new AgentCommandHandler(docker!, caddy!, CaddyService.AdminDirectory, options.CaddyAdminSocketPath);
        var logStreams = new ServiceLogStreams(dispatcher.Docker, NullLogger<ServiceLogStreams>.Instance);

        var backoff = TimeSpan.FromSeconds(1);

        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (AgentIdentity.NeedsRenewal(credentials.ClientCertificate))
                {
                    try
                    {
                        var renewed = await RenewCertificateAsync(credentials, ct);
                        credentials.Dispose();
                        credentials = renewed;
                        Console.WriteLine($"Renewed agent client certificate for cluster '{credentials.ClusterId}'.");
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        break;
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine($"Certificate renewal failed ({ex.GetType().Name}: {ex.Message}). Continuing with current certificate.");
                    }
                }

                using var handler = CreateMtlsHandler(credentials);
                using var channel = GrpcChannel.ForAddress(controlPlaneUri, new GrpcChannelOptions
                {
                    HttpHandler = handler,
                    MaxReceiveMessageSize = MaxGrpcMessageBytes,
                    MaxSendMessageSize = MaxGrpcMessageBytes
                });

                var client = new AgentControl.AgentControlClient(channel);
                var renewTriggered = false;

                try
                {
                    using var connection = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    using var call = client.Connect(cancellationToken: connection.Token);
                    using var writeLock = new SemaphoreSlim(1, 1);

                    await WriteAsync(call.RequestStream, writeLock, new AgentMessage
                    {
                        Hello = new HelloNotice
                        {
                            ClusterId = credentials.ClusterId,
                            AgentVersion = options.AgentVersion,
                            ImageDigest = options.ImageDigest ?? string.Empty,
                            Hostname = Environment.MachineName
                        }
                    }, connection.Token);

                    var inFlight = new ConcurrentDictionary<Task, byte>();
                    var logs = new AgentLogStreams(
                        dispatcher.Docker,
                        logStreams,
                        message => WriteAsync(call.RequestStream, writeLock, message, connection.Token),
                        connection.Token);

                    var renewalWatcher = Task.Run(async () =>
                    {
                        using var timer = new PeriodicTimer(RenewalCheckInterval);
                        while (await timer.WaitForNextTickAsync(connection.Token))
                        {
                            if (AgentIdentity.NeedsRenewal(credentials.ClientCertificate))
                            {
                                renewTriggered = true;
                                await connection.CancelAsync();
                                break;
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
            }
        }
        finally
        {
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
                    AgentIdentity.ValidateServerAgainstCa(cert, credentials.CaCertificate, sslErrors)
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
