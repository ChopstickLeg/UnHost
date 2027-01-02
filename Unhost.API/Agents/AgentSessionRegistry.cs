using System.Collections.Concurrent;
using System.Threading.Channels;
using Grpc.Core;
using Unhost.Caddy;
using Unhost.Docker;
using Unhost.Agent.V1;

namespace Unhost.API.Agents;

public sealed class AgentSessionRegistry
{
    private readonly ConcurrentDictionary<string, AgentSession> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _clusterLocks = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _registryProxyGates = new(StringComparer.Ordinal);

    public SemaphoreSlim GetClusterLock(string clusterId) =>
        _clusterLocks.GetOrAdd(clusterId, static _ => new SemaphoreSlim(1, 1));

    public SemaphoreSlim GetRegistryProxyGate(string clusterId) =>
        _registryProxyGates.GetOrAdd(clusterId, static _ => new SemaphoreSlim(32, 32));

    public AgentSession Register(string clusterId, IServerStreamWriter<ControlMessage> streamWriter, string? clientCertIssuerFingerprint = null)
    {
        var session = new AgentSession(clusterId, streamWriter, clientCertIssuerFingerprint);
        while (true)
        {
            if (_sessions.TryAdd(clusterId, session))
            {
                return session;
            }

            if (_sessions.TryGetValue(clusterId, out var existing) &&
                _sessions.TryUpdate(clusterId, session, existing))
            {
                existing.ForceDisconnect("Superseded by a newer agent connection.");
                return session;
            }
        }
    }

    public bool TryGet(string clusterId, out AgentSession? session) =>
        _sessions.TryGetValue(clusterId, out session);

    public bool IsCurrent(string clusterId, AgentSession session) =>
        _sessions.TryGetValue(clusterId, out var current) && ReferenceEquals(current, session);

    public void Unregister(string clusterId, AgentSession session)
    {
        if (_sessions.TryRemove(new KeyValuePair<string, AgentSession>(clusterId, session)))
        {
            session.FailPending("Agent disconnected.");
        }
    }

    public void Disconnect(string clusterId, string reason)
    {
        if (_sessions.TryRemove(clusterId, out var session))
        {
            session.ForceDisconnect(reason);
        }
    }

    public IReadOnlyCollection<AgentSession> ListConnected() => _sessions.Values.ToArray();
}

public sealed class AgentSession : IDisposable
{
    private readonly IServerStreamWriter<ControlMessage> _streamWriter;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<AgentMessage>> _pending = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, LogSubscription> _logs = new();
    private readonly CancellationTokenSource _disconnectCts = new();
    private long _lastSeenUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private int _disposed;

    public AgentSession(string clusterId, IServerStreamWriter<ControlMessage> streamWriter, string? clientCertIssuerFingerprint = null)
    {
        ClusterId = clusterId;
        _streamWriter = streamWriter;
        ClientCertIssuerFingerprint = clientCertIssuerFingerprint ?? string.Empty;
        DisconnectedToken = _disconnectCts.Token;
        Docker = new DockerService(new AgentHttpMessageHandler(this, "docker"));
        Caddy = new CaddyService(new Uri("http://localhost"), new AgentHttpMessageHandler(this, "caddy"));
    }

    public string ClusterId { get; }
    public DockerService Docker { get; }
    public CaddyService Caddy { get; }
    public CancellationToken DisconnectedToken { get; }
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;
    public DateTimeOffset ConnectedAt { get; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastSeenAt => DateTimeOffset.FromUnixTimeMilliseconds(Volatile.Read(ref _lastSeenUnixMs));
    public string Hostname { get; private set; } = string.Empty;
    public string AgentVersion { get; private set; } = string.Empty;
    public string ImageDigest { get; private set; } = string.Empty;
    public string ClientCertIssuerFingerprint { get; }
    public IReadOnlyList<string> TrustedCaFingerprints => Volatile.Read(ref _trustedCaFingerprints);
    public bool HelloReceived => Volatile.Read(ref _helloReceived) != 0;
    public bool SupportsTrustBundleSync => Volatile.Read(ref _supportsTrustBundleSync) != 0;
    public bool RegistryProxyEnabled => Volatile.Read(ref _registryProxyEnabled) != 0;
    public int RegistryProxyPort => Volatile.Read(ref _registryProxyPort);
    private string[] _trustedCaFingerprints = [];
    private int _helloReceived;
    private int _supportsTrustBundleSync;
    private int _registryProxyEnabled;
    private int _registryProxyPort;

    public void ApplyHello(HelloNotice hello)
    {
        Hostname = hello.Hostname;
        AgentVersion = hello.AgentVersion;
        ImageDigest = hello.ImageDigest;
        Volatile.Write(ref _registryProxyEnabled, hello.RegistryProxyEnabled ? 1 : 0);
        Volatile.Write(ref _registryProxyPort, hello.RegistryProxyPort);
        Volatile.Write(ref _helloReceived, 1);
        if (hello.TrustedCaFingerprints.Count > 0)
        {
            UpdateTrustedCaFingerprints(hello.TrustedCaFingerprints);
        }
        Touch();
    }

    public void UpdateTrustedCaFingerprints(IEnumerable<string> fingerprints)
    {
        var normalized = fingerprints
            .Where(static f => !string.IsNullOrWhiteSpace(f))
            .Select(static f => f.Replace(":", string.Empty, StringComparison.Ordinal).Trim().ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .OrderBy(static f => f, StringComparer.Ordinal)
            .ToArray();
        if (normalized.Length > 0)
        {
            Volatile.Write(ref _supportsTrustBundleSync, 1);
            Volatile.Write(ref _trustedCaFingerprints, normalized);
        }
    }

    public void Touch() => Volatile.Write(ref _lastSeenUnixMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    public Task SendHelloAckAsync(CancellationToken cancellationToken) =>
        WriteAsync(new ControlMessage { HelloAck = new HelloAck { ClusterId = ClusterId } }, TimeSpan.FromSeconds(10), cancellationToken);

    public async Task<AgentMessage> SendCommandAsync(
        ControlMessage command,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new IOException("Agent session closed.");
        }

        var requestId = string.IsNullOrWhiteSpace(command.RequestId)
            ? Guid.NewGuid().ToString("N")
            : command.RequestId;
        command.RequestId = requestId;

        var tcs = new TaskCompletionSource<AgentMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_pending.TryAdd(requestId, tcs))
        {
            throw new InvalidOperationException($"Duplicate pending agent request ID '{requestId}'.");
        }

        CancellationTokenSource timeoutCts;
        try
        {
            timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, DisconnectedToken);
        }
        catch (ObjectDisposedException)
        {
            _pending.TryRemove(requestId, out _);
            throw new IOException("Agent session closed.");
        }

        using (timeoutCts)
        {
            timeoutCts.CancelAfter(timeout);

            try
            {
                await WriteAsync(command, timeout, timeoutCts.Token);
                return await tcs.Task.WaitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException) when (DisconnectedToken.IsCancellationRequested)
            {
                throw new IOException("Agent session closed.");
            }
            catch (ObjectDisposedException)
            {
                throw new IOException("Agent session closed.");
            }
            finally
            {
                _pending.TryRemove(requestId, out _);
            }
        }
    }

    private async Task WriteAsync(ControlMessage command, TimeSpan timeout, CancellationToken cancellation)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new IOException("Agent session closed.");
        }

        try
        {
            await _writeLock.WaitAsync(cancellation);
        }
        catch (ObjectDisposedException)
        {
            throw new IOException("Agent session closed.");
        }

        try
        {
            if (Volatile.Read(ref _disposed) != 0 || DisconnectedToken.IsCancellationRequested)
            {
                throw new IOException("Agent session closed.");
            }

            // Once _streamWriter.WriteAsync starts, do not abandon it on an individual HTTP caller's
            // cancellation token; only session disconnect or the write timeout may interrupt it so
            // gRPC's single-pending-write invariant is never violated.
            var writeTask = _streamWriter.WriteAsync(command);
            try
            {
                await writeTask.WaitAsync(timeout, DisconnectedToken);
            }
            catch (TimeoutException)
            {
                ForceDisconnect("Agent stream write timed out.");
                throw new TimeoutException("Agent stream write timed out.");
            }
            catch (OperationCanceledException) when (DisconnectedToken.IsCancellationRequested)
            {
                throw new IOException("Agent session closed.");
            }
            catch (ObjectDisposedException)
            {
                throw new IOException("Agent session closed.");
            }
        }
        finally
        {
            try { _writeLock.Release(); }
            catch (ObjectDisposedException) { }
        }
    }

    public LogSubscription SubscribeLogs()
    {
        var subscription = new LogSubscription(this);
        _logs[subscription.Id] = subscription;
        return subscription;
    }

    public sealed class LogSubscription(AgentSession session) : IAsyncDisposable
    {
        private readonly Channel<DockerLogEntry> _entries =
            Channel.CreateBounded<DockerLogEntry>(ServiceLogStreams.MaximumTail + 64);
        private string? _failure;

        public string Id { get; } = Guid.NewGuid().ToString("N");
        public ChannelReader<DockerLogEntry> Reader => _entries.Reader;
        public string? Failure => Volatile.Read(ref _failure);

        internal void Receive(AgentMessage message)
        {
            if (message.LogEntry is { } entry)
            {
                if (!_entries.Writer.TryWrite(new(entry.Stream, entry.Message)))
                {
                    Complete("Log output exceeded the viewer buffer. Reconnect to resume.");
                    _ = DisposeAsync();
                }
            }
            else
            {
                Complete(message.Error?.Message);
            }
        }

        internal void Complete(string? reason)
        {
            if (reason is not null)
            {
                Interlocked.CompareExchange(ref _failure, reason, null);
            }
            _entries.Writer.TryComplete();
        }

        public async ValueTask DisposeAsync()
        {
            if (!session._logs.TryRemove(Id, out _)) return;
            _entries.Writer.TryComplete();
            if (Volatile.Read(ref session._disposed) != 0) return;
            try
            {
                await session.WriteAsync(
                    new ControlMessage { StopLogs = Id },
                    TimeSpan.FromSeconds(5),
                    session.DisconnectedToken);
            }
            catch (Exception ex) when (ex is OperationCanceledException or TimeoutException or IOException or RpcException or InvalidOperationException or ObjectDisposedException)
            {
                // The connection also owns and cancels every subscription on disconnect.
            }
        }
    }

    public bool TryCompleteResponse(AgentMessage response)
    {
        Touch();
        if (string.IsNullOrWhiteSpace(response.RequestId))
        {
            return false;
        }

        if (_pending.TryRemove(response.RequestId, out var tcs))
        {
            return tcs.TrySetResult(response);
        }

        if (_logs.TryGetValue(response.RequestId, out var subscription))
        {
            subscription.Receive(response);
            return true;
        }

        return false;
    }

    public void FailPending(string reason)
    {
        foreach (var pair in _logs)
        {
            if (_logs.TryRemove(pair.Key, out var subscription))
                subscription.Complete(reason);
        }
        foreach (var pair in _pending)
        {
            if (_pending.TryRemove(pair.Key, out var tcs))
            {
                tcs.TrySetException(new IOException(reason));
            }
        }
    }

    public void ForceDisconnect(string reason)
    {
        FailPending(reason);
        try { _disconnectCts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        FailPending("Agent session closed.");
        try { _disconnectCts.Cancel(); }
        catch (ObjectDisposedException) { }
        Docker.Dispose();
        Caddy.Dispose();
        _disconnectCts.Dispose();
        _writeLock.Dispose();
    }
}
