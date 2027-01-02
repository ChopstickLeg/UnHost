using System.Buffers;
using Google.Protobuf;
using Grpc.Core;
using Unhost.Agent.V1;
using Unhost.Application;
using Unhost.Registry;

namespace Unhost.API.Agents;

public sealed class AgentControlGrpcService(
    AgentCertificateAuthority ca,
    IServiceScopeFactory scopeFactory,
    AgentSessionRegistry sessions,
    ILogger<AgentControlGrpcService> logger,
    AgentPkiCoordinator? pkiCoordinator = null,
    ApplicationMutationGate? mutationGate = null) : AgentControl.AgentControlBase
{
    public override async Task<EnrollResponse> Enroll(EnrollRequest request, ServerCallContext context)
    {
        // Validate CSR before consuming the single-use join token so a malformed CSR cannot burn it.
        System.Security.Cryptography.X509Certificates.CertificateRequest parsedCsr;
        try
        {
            parsedCsr = ca.ParseAndValidateCsr(request.CsrDer.Span);
        }
        catch (ArgumentException ex)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, ex.Message));
        }

        using var scope = scopeFactory.CreateScope();
        var enrollmentStore = scope.ServiceProvider.GetRequiredService<IAgentEnrollmentStore>();

        var consumed = await enrollmentStore.TryConsumeTokenAsync(request.JoinToken, context.CancellationToken);
        if (!consumed.Succeeded)
        {
            throw new RpcException(new Status(StatusCode.Unauthenticated, consumed.FailureReason));
        }

        SignedAgentCertificate signed;
        AgentPkiSnapshot snapshot;
        if (mutationGate is not null) await mutationGate.AgentPkiGate.WaitAsync(CancellationToken.None);
        try
        {
            signed = ca.SignValidatedCsr(parsedCsr, consumed.ClusterId);
            snapshot = ca.GetSnapshot();

            // Use CancellationToken.None once the single-use token is consumed so a client disconnect
            // cannot burn the token without persisting the enrollment record.
            // Do NOT pre-populate TrustedCaFingerprints here: only confirm trust from HelloNotice or TrustBundleAck
            // so legacy agents that ignore ca_bundle_pem are never falsely treated as staged-CA ready.
            await enrollmentStore.RecordEnrollmentAsync(
                consumed.ClusterId,
                request.Hostname ?? string.Empty,
                request.AgentVersion ?? string.Empty,
                signed.SerialNumber,
                signed.ExpiresAt,
                consumed.Label,
                CancellationToken.None,
                certificateIssuerFingerprint: signed.IssuerCaFingerprintSha256,
                trustedCaFingerprints: null);
        }
        finally
        {
            mutationGate?.AgentPkiGate.Release();
        }

        logger.LogInformation("Enrolled remote agent for cluster {ClusterId} ({Hostname}, version {Version}).",
            consumed.ClusterId, request.Hostname, request.AgentVersion);

        return new EnrollResponse
        {
            ClusterId = consumed.ClusterId,
            ClientCertificatePem = ByteString.CopyFromUtf8(signed.CertificatePem),
            CaCertificatePem = ByteString.CopyFromUtf8(snapshot.ActiveCaCertificatePem),
            CaBundlePem = ByteString.CopyFromUtf8(snapshot.TrustBundlePem)
        };
    }

    public override async Task<EnrollResponse> Renew(RenewRequest request, ServerCallContext context)
    {
        var clientCert = context.GetHttpContext().Connection.ClientCertificate;
        if (!ca.ValidateClientCertificate(clientCert, out var clusterId, out _, out var error))
        {
            throw new RpcException(new Status(StatusCode.Unauthenticated, error ?? "Invalid client certificate."));
        }

        System.Security.Cryptography.X509Certificates.CertificateRequest parsedCsr;
        try
        {
            parsedCsr = ca.ParseAndValidateCsr(request.CsrDer.Span);
        }
        catch (ArgumentException ex)
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, ex.Message));
        }

        using var scope = scopeFactory.CreateScope();
        var enrollmentStore = scope.ServiceProvider.GetRequiredService<IAgentEnrollmentStore>();
        if (!await enrollmentStore.IsActiveCertificateAsync(clusterId, clientCert!.SerialNumber, context.CancellationToken))
        {
            throw new RpcException(new Status(StatusCode.PermissionDenied, "Agent certificate is no longer active."));
        }

        SignedAgentCertificate signed;
        AgentPkiSnapshot snapshot;
        if (mutationGate is not null) await mutationGate.AgentPkiGate.WaitAsync(context.CancellationToken);
        try
        {
            signed = ca.SignValidatedCsr(parsedCsr, clusterId);
            if (!await enrollmentStore.RenewCertificateAsync(
                    clusterId,
                    clientCert.SerialNumber,
                    signed.SerialNumber,
                    signed.ExpiresAt,
                    context.CancellationToken,
                    newIssuerFingerprint: signed.IssuerCaFingerprintSha256))
            {
                throw new RpcException(new Status(StatusCode.PermissionDenied, "Agent certificate was revoked or superseded during renewal."));
            }

            snapshot = ca.GetSnapshot();
        }
        finally
        {
            mutationGate?.AgentPkiGate.Release();
        }
        logger.LogInformation("Renewed client certificate for cluster {ClusterId} (expires {ExpiresAt:O}, issuer={Issuer}).",
            clusterId, signed.ExpiresAt, signed.IssuerCaFingerprintSha256);

        return new EnrollResponse
        {
            ClusterId = clusterId,
            ClientCertificatePem = ByteString.CopyFromUtf8(signed.CertificatePem),
            CaCertificatePem = ByteString.CopyFromUtf8(snapshot.ActiveCaCertificatePem),
            CaBundlePem = ByteString.CopyFromUtf8(snapshot.TrustBundlePem)
        };
    }

    public override async Task Connect(
        IAsyncStreamReader<AgentMessage> requestStream,
        IServerStreamWriter<ControlMessage> responseStream,
        ServerCallContext context)
    {
        var httpContext = context.GetHttpContext();
        var clientCert = httpContext.Connection.ClientCertificate;

        if (!ca.ValidateClientCertificate(clientCert, out var clusterId, out var issuerCaFingerprint, out var error))
        {
            throw new RpcException(new Status(StatusCode.Unauthenticated, error ?? "Invalid client certificate."));
        }

        var certSerial = clientCert!.SerialNumber;
        AgentSession session;
        var clusterLock = sessions.GetClusterLock(clusterId);
        await clusterLock.WaitAsync(context.CancellationToken);
        try
        {
            // Serialize certificate activation + session registration with concurrent renewals and revocations
            // so a superseded or revoked credential can never displace an authenticated session.
            if (!await ActivateCertificateAsync(clusterId, certSerial, issuerCaFingerprint, context.CancellationToken))
            {
                throw new RpcException(new Status(StatusCode.PermissionDenied, "Agent certificate is not active or has been revoked."));
            }

            session = sessions.Register(clusterId, responseStream, issuerCaFingerprint);
        }
        finally
        {
            clusterLock.Release();
        }

        using var sessionLifetime = session;
        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, session.DisconnectedToken);
            logger.LogInformation("Remote agent connected for cluster {ClusterId}.", clusterId);

            try
            {
                await session.SendHelloAckAsync(linkedCts.Token);

                await foreach (var message in requestStream.ReadAllAsync(linkedCts.Token))
                {
                    switch (message.PayloadCase)
                    {
                        case AgentMessage.PayloadOneofCase.Hello:
                            session.ApplyHello(message.Hello);
                            // Serialize Hello trust-state persistence under clusterLock and verify session ownership
                            // so a superseded session's delayed Hello can never overwrite a newer session's state.
                            await clusterLock.WaitAsync(CancellationToken.None);
                            try
                            {
                                if (sessions.IsCurrent(clusterId, session))
                                {
                                    using var trustScope = scopeFactory.CreateScope();
                                    var trustStore = trustScope.ServiceProvider.GetRequiredService<IAgentEnrollmentStore>();
                                    if (message.Hello.TrustedCaFingerprints.Count == 0)
                                    {
                                        await trustStore.ClearTrustedCaFingerprintsAsync(
                                            clusterId,
                                            CancellationToken.None);
                                    }
                                    else
                                    {
                                        await trustStore.UpdateTrustedCaFingerprintsAsync(
                                            clusterId,
                                            message.Hello.TrustedCaFingerprints,
                                            CancellationToken.None);
                                    }
                                }
                            }
                            finally
                            {
                                clusterLock.Release();
                            }

                            if (!linkedCts.IsCancellationRequested && sessions.IsCurrent(clusterId, session))
                            {
                                using var metaScope = scopeFactory.CreateScope();
                                var store = metaScope.ServiceProvider.GetRequiredService<IAgentEnrollmentStore>();
                                await store.UpdateMetadataAsync(
                                    clusterId,
                                    message.Hello.Hostname,
                                    message.Hello.AgentVersion,
                                    message.Hello.ImageDigest,
                                    cancellationToken: linkedCts.Token);
                            }

                            logger.LogInformation(
                                "Remote agent hello for cluster {ClusterId}: host={Hostname}, version={Version}.",
                                clusterId, message.Hello.Hostname, message.Hello.AgentVersion);

                            // Push any pending trust bundle update or CA-rotation renewal asynchronously
                            // so we do not block this stream's reader loop waiting for the agent's ack.
                            if (pkiCoordinator is not null)
                            {
                                _ = SyncSessionOnConnectAsync(pkiCoordinator, session, linkedCts.Token);
                            }
                            break;

                        default:
                            session.TryCompleteResponse(message);
                            break;
                    }
                }
            }
            catch (Exception ex) when (linkedCts.IsCancellationRequested &&
                ex is OperationCanceledException or IOException or ObjectDisposedException)
            {
                // Normal shutdown, client disconnect, or revocation.
            }
        }
        finally
        {
            sessions.Unregister(clusterId, session);
            logger.LogInformation("Remote agent disconnected for cluster {ClusterId}.", clusterId);
        }
    }

    public override async Task ProxyRegistry(
        RegistryProxyRequest request,
        IServerStreamWriter<RegistryProxyChunk> responseStream,
        ServerCallContext context)
    {
        var clientCert = context.GetHttpContext().Connection.ClientCertificate;
        if (!ca.ValidateClientCertificate(clientCert, out var clusterId, out _, out var error))
        {
            throw new RpcException(new Status(StatusCode.Unauthenticated, error ?? "Invalid client certificate."));
        }

        using var scope = scopeFactory.CreateScope();
        var enrollmentStore = scope.ServiceProvider.GetRequiredService<IAgentEnrollmentStore>();
        if (!await enrollmentStore.IsActiveCertificateAsync(clusterId, clientCert!.SerialNumber, context.CancellationToken))
        {
            throw new RpcException(new Status(StatusCode.PermissionDenied, "Agent certificate is not active or has been revoked."));
        }

        var method = request.Method?.Trim().ToUpperInvariant() ?? string.Empty;
        if (method is not ("GET" or "HEAD"))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Only GET and HEAD methods are permitted on the internal registry pull tunnel."));
        }

        if (!InternalRegistryClient.IsSafeV2Path(request.PathAndQuery))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Invalid OCI Distribution /v2/ path."));
        }

        var internalRegistry = scope.ServiceProvider.GetService<InternalRegistryService>();
        if (internalRegistry is null)
        {
            throw new RpcException(new Status(StatusCode.Unavailable, "Internal container registry service is not configured."));
        }

        var proxyGate = sessions.GetRegistryProxyGate(clusterId);
        if (!await proxyGate.WaitAsync(TimeSpan.FromSeconds(5), context.CancellationToken))
        {
            throw new RpcException(new Status(StatusCode.ResourceExhausted, "Too many concurrent internal registry pull streams for this agent."));
        }

        try
        {
            HttpResponseMessage upstream;
            try
            {
                var headers = new Dictionary<string, string>(request.Headers, StringComparer.OrdinalIgnoreCase);
                upstream = await internalRegistry.OpenProxyReadStreamAsync(
                    method, request.PathAndQuery, headers, context.CancellationToken);
            }
            catch (ApplicationProblem ex)
            {
                var statusCode = ex.StatusCode == 400 ? StatusCode.InvalidArgument : StatusCode.Unavailable;
                throw new RpcException(new Status(statusCode, ex.Message));
            }
            catch (HttpRequestException ex)
            {
                throw new RpcException(new Status(StatusCode.Unavailable, $"Internal registry upstream error: {ex.Message}"));
            }

            using (upstream)
            {
                var firstChunk = new RegistryProxyChunk
                {
                    StatusCode = (int)upstream.StatusCode,
                    ContentLength = upstream.Content.Headers.ContentLength ?? -1
                };

                CopyProxyResponseHeaders(upstream, firstChunk);

                if (method == "HEAD")
                {
                    await responseStream.WriteAsync(firstChunk, context.CancellationToken);
                    return;
                }

                await using var bodyStream = await upstream.Content.ReadAsStreamAsync(context.CancellationToken);
                var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
                try
                {
                    var firstSent = false;
                    while (true)
                    {
                        int read;
                        using (var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken))
                        {
                            readTimeout.CancelAfter(TimeSpan.FromSeconds(60));
                            read = await bodyStream.ReadAsync(buffer.AsMemory(0, buffer.Length), readTimeout.Token);
                        }

                        if (read == 0)
                        {
                            if (!firstSent)
                            {
                                await responseStream.WriteAsync(firstChunk, context.CancellationToken);
                            }
                            break;
                        }

                        if (!firstSent)
                        {
                            firstChunk.Data = ByteString.CopyFrom(buffer, 0, read);
                            await responseStream.WriteAsync(firstChunk, context.CancellationToken);
                            firstSent = true;
                        }
                        else
                        {
                            await responseStream.WriteAsync(new RegistryProxyChunk
                            {
                                Data = ByteString.CopyFrom(buffer, 0, read)
                            }, context.CancellationToken);
                        }
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }
            }
        }
        finally
        {
            proxyGate.Release();
        }
    }

    private static void CopyProxyResponseHeaders(HttpResponseMessage upstream, RegistryProxyChunk chunk)
    {
        foreach (var header in upstream.Headers)
        {
            if (IsAllowedProxyResponseHeader(header.Key))
                chunk.Headers[header.Key] = string.Join(", ", header.Value);
        }

        foreach (var header in upstream.Content.Headers)
        {
            if (IsAllowedProxyResponseHeader(header.Key))
                chunk.Headers[header.Key] = string.Join(", ", header.Value);
        }
    }

    private static bool IsAllowedProxyResponseHeader(string name) =>
        name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Docker-Content-Digest", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Docker-Distribution-Api-Version", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("WWW-Authenticate", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("ETag", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Accept-Ranges", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Content-Range", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Cache-Control", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Location", StringComparison.OrdinalIgnoreCase);

    private async Task SyncSessionOnConnectAsync(
        AgentPkiCoordinator coordinator,
        AgentSession session,
        CancellationToken ct)
    {
        try
        {
            await coordinator.SyncSessionAsync(session, ct);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
            // Session ended before sync finished.
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to synchronize CA trust bundle for newly connected cluster {ClusterId}.", session.ClusterId);
        }
    }

    private async Task<bool> ActivateCertificateAsync(
        string clusterId,
        string certSerial,
        string issuerCaFingerprint,
        CancellationToken ct)
    {
        if (mutationGate is not null) await mutationGate.AgentPkiGate.WaitAsync(ct);
        try
        {
            using var scope = scopeFactory.CreateScope();
            var enrollmentStore = scope.ServiceProvider.GetRequiredService<IAgentEnrollmentStore>();
            return await enrollmentStore.ActivateCertificateAsync(clusterId, certSerial, ct, issuerCaFingerprint);
        }
        finally
        {
            mutationGate?.AgentPkiGate.Release();
        }
    }
}
