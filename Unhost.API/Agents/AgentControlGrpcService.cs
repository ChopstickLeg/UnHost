using Google.Protobuf;
using Grpc.Core;
using Unhost.Agent.V1;
using Unhost.Application;

namespace Unhost.API.Agents;

public sealed class AgentControlGrpcService(
    AgentCertificateAuthority ca,
    IServiceScopeFactory scopeFactory,
    AgentSessionRegistry sessions,
    ILogger<AgentControlGrpcService> logger) : AgentControl.AgentControlBase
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

        var signed = ca.SignValidatedCsr(parsedCsr, consumed.ClusterId);

        // Use CancellationToken.None once the single-use token is consumed so a client disconnect
        // cannot burn the token without persisting the enrollment record.
        await enrollmentStore.RecordEnrollmentAsync(
            consumed.ClusterId,
            request.Hostname ?? string.Empty,
            request.AgentVersion ?? string.Empty,
            signed.SerialNumber,
            signed.ExpiresAt,
            consumed.Label,
            CancellationToken.None);

        logger.LogInformation("Enrolled remote agent for cluster {ClusterId} ({Hostname}, version {Version}).",
            consumed.ClusterId, request.Hostname, request.AgentVersion);

        return new EnrollResponse
        {
            ClusterId = consumed.ClusterId,
            ClientCertificatePem = ByteString.CopyFromUtf8(signed.CertificatePem),
            CaCertificatePem = ByteString.CopyFromUtf8(ca.CaCertificatePem)
        };
    }

    public override async Task<EnrollResponse> Renew(RenewRequest request, ServerCallContext context)
    {
        var clientCert = context.GetHttpContext().Connection.ClientCertificate;
        if (!ca.ValidateClientCertificate(clientCert, out var clusterId, out var error))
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

        var signed = ca.SignValidatedCsr(parsedCsr, clusterId);
        if (!await enrollmentStore.RenewCertificateAsync(
                clusterId,
                clientCert.SerialNumber,
                signed.SerialNumber,
                signed.ExpiresAt,
                context.CancellationToken))
        {
            throw new RpcException(new Status(StatusCode.PermissionDenied, "Agent certificate was revoked or superseded during renewal."));
        }

        logger.LogInformation("Renewed client certificate for cluster {ClusterId} (expires {ExpiresAt:O}).",
            clusterId, signed.ExpiresAt);

        return new EnrollResponse
        {
            ClusterId = clusterId,
            ClientCertificatePem = ByteString.CopyFromUtf8(signed.CertificatePem),
            CaCertificatePem = ByteString.CopyFromUtf8(ca.CaCertificatePem)
        };
    }

    public override async Task Connect(
        IAsyncStreamReader<AgentMessage> requestStream,
        IServerStreamWriter<ControlMessage> responseStream,
        ServerCallContext context)
    {
        var httpContext = context.GetHttpContext();
        var clientCert = httpContext.Connection.ClientCertificate;

        if (!ca.ValidateClientCertificate(clientCert, out var clusterId, out var error))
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
            if (!await ActivateCertificateAsync(clusterId, certSerial, context.CancellationToken))
            {
                throw new RpcException(new Status(StatusCode.PermissionDenied, "Agent certificate is not active or has been revoked."));
            }

            session = sessions.Register(clusterId, responseStream);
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
                            using (var metaScope = scopeFactory.CreateScope())
                            {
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

    private async Task<bool> ActivateCertificateAsync(string clusterId, string certSerial, CancellationToken ct)
    {
        using var scope = scopeFactory.CreateScope();
        var enrollmentStore = scope.ServiceProvider.GetRequiredService<IAgentEnrollmentStore>();
        return await enrollmentStore.ActivateCertificateAsync(clusterId, certSerial, ct);
    }
}
