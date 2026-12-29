using System.Collections.Concurrent;
using System.Diagnostics;
using Unhost.Docker.Models;

namespace Unhost.Docker;

/// <summary>
/// Per-<see cref="DockerService"/> read coalescing (singleflight) and safe metadata caches.
/// Scoped to a single Docker endpoint (local daemon or individual remote agent session) so
/// state never leaks across clusters and is discarded automatically on disconnect or disposal.
/// </summary>
public sealed class DockerReadCache
{
    private const int MaxSecretCacheEntries = 4096;
    private static readonly TimeSpan DefaultCoalesceTimeout = TimeSpan.FromSeconds(15);
    private static readonly long SecretMetadataTtlStopwatchTicks = ToStopwatchTicks(TimeSpan.FromSeconds(30));
    private static readonly long NodeHostnameTtlStopwatchTicks = ToStopwatchTicks(TimeSpan.FromSeconds(30));

    private readonly ConcurrentDictionary<(string Key, long Generation), Lazy<Task<object?>>> _inFlight = new();
    private readonly Lock _secretLock = new();
    private readonly Dictionary<SecretCacheKey, CachedSecretEntry> _secrets = new();

    private long _mutationGeneration;
    private long _secretRevision;
    private NodeHostnameCacheEntry? _nodeHostnames;

    private readonly record struct SecretCacheKey(string SwarmId, string AppName, string IntentId, string SecretId);
    private readonly record struct CachedSecretEntry(DockerSecret Secret, long ExpiresAtStopwatchTicks);
    private sealed record NodeHostnameCacheEntry(string SwarmId, long ExpiresAtStopwatchTicks, Dictionary<string, string> HostnamesById);

    private static long ToStopwatchTicks(TimeSpan duration) =>
        (long)(duration.Ticks * ((double)Stopwatch.Frequency / TimeSpan.TicksPerSecond));

    public long Generation => Volatile.Read(ref _mutationGeneration);

    /// <summary>
    /// Advances the linearizability generation so any subsequent read cannot coalesce onto
    /// an in-flight read started before a mutation completed.
    /// </summary>
    public void NotifyMutation()
    {
        Interlocked.Increment(ref _mutationGeneration);
    }

    public void ClearAll()
    {
        Interlocked.Increment(ref _mutationGeneration);
        lock (_secretLock)
        {
            _secretRevision++;
            _secrets.Clear();
        }
        Volatile.Write(ref _nodeHostnames, null);
    }

    public long CaptureSecretRevision()
    {
        lock (_secretLock)
        {
            return _secretRevision;
        }
    }

    public void InvalidateNodeHostnames()
    {
        Volatile.Write(ref _nodeHostnames, null);
    }

    /// <summary>
    /// Coalesces concurrent identical read operations into a single live Docker call at the
    /// current mutation generation. Never caches completed results or errors.
    /// </summary>
    public async Task<T> CoalesceAsync<T>(
        string key,
        Func<CancellationToken, Task<T>> factory,
        CancellationToken cancellationToken,
        TimeSpan? upstreamTimeout = null)
    {
        var generation = Volatile.Read(ref _mutationGeneration);
        var compositeKey = (key, generation);
        var timeout = upstreamTimeout ?? DefaultCoalesceTimeout;

        var lazy = _inFlight.GetOrAdd(
            compositeKey,
            static (k, state) => new Lazy<Task<object?>>(
                () => state.Cache.ExecuteAndRemoveAsync(k, state.Factory, state.Timeout),
                LazyThreadSafetyMode.ExecutionAndPublication),
            (Cache: this, Factory: factory, Timeout: timeout));

        var result = await lazy.Value.WaitAsync(cancellationToken);
        return (T)result!;
    }

    private async Task<object?> ExecuteAndRemoveAsync<T>(
        (string Key, long Generation) compositeKey,
        Func<CancellationToken, Task<T>> factory,
        TimeSpan upstreamTimeout)
    {
        try
        {
            // Run the shared upstream call under an independent deadline so one cancelled waiter
            // cannot abort an active read shared by peers, while a stalled upstream body still
            // terminates and unregisters from _inFlight deterministically.
            using var timeoutCts = new CancellationTokenSource(upstreamTimeout);
            return await factory(timeoutCts.Token);
        }
        finally
        {
            _inFlight.TryRemove(compositeKey, out _);
        }
    }

    public bool TryGetManagedSecrets(
        string swarmId,
        string appName,
        string intentId,
        HashSet<string> requiredSecretIds,
        out Dictionary<string, DockerSecret> result)
    {
        if (requiredSecretIds.Count == 0)
        {
            result = new Dictionary<string, DockerSecret>(StringComparer.Ordinal);
            return true;
        }

        var now = Stopwatch.GetTimestamp();
        lock (_secretLock)
        {
            var map = new Dictionary<string, DockerSecret>(requiredSecretIds.Count, StringComparer.Ordinal);
            foreach (var secretId in requiredSecretIds)
            {
                var key = new SecretCacheKey(swarmId, appName, intentId, secretId);
                if (!_secrets.TryGetValue(key, out var entry) || now >= entry.ExpiresAtStopwatchTicks)
                {
                    if (entry.Secret is not null)
                        _secrets.Remove(key);
                    result = null!;
                    return false;
                }

                map[secretId] = entry.Secret;
            }

            result = map;
            return true;
        }
    }

    /// <summary>
    /// Authoritatively replaces all cached secret metadata for the given application intent,
    /// removing any previously cached secret IDs that are absent from the fresh Docker response.
    /// Rejects stale publications whose captured revision was superseded by a concurrent mutation,
    /// eviction, or newer authoritative replacement.
    /// </summary>
    public bool ReplaceApplicationSecrets(
        string swarmId,
        string appName,
        string intentId,
        IReadOnlyDictionary<string, DockerSecret> secrets,
        long? expectedRevision = null)
    {
        var expiresAt = Stopwatch.GetTimestamp() + SecretMetadataTtlStopwatchTicks;
        lock (_secretLock)
        {
            if (expectedRevision is { } expected && _secretRevision != expected)
                return false;

            _secretRevision++;
            RemoveApplicationEntriesLocked(swarmId, appName, intentId);

            if (secrets.Count == 0 || secrets.Count > MaxSecretCacheEntries)
                return true;

            if (_secrets.Count + secrets.Count > MaxSecretCacheEntries)
                _secrets.Clear();

            foreach (var (secretId, secret) in secrets)
            {
                _secrets[new SecretCacheKey(swarmId, appName, intentId, secretId)] =
                    new CachedSecretEntry(secret, expiresAt);
            }

            return true;
        }
    }

    public void CacheManagedSecret(string swarmId, string appName, string intentId, DockerSecret secret)
    {
        var expiresAt = Stopwatch.GetTimestamp() + SecretMetadataTtlStopwatchTicks;
        lock (_secretLock)
        {
            _secretRevision++;
            var key = new SecretCacheKey(swarmId, appName, intentId, secret.Id);
            if (!_secrets.ContainsKey(key) && _secrets.Count >= MaxSecretCacheEntries)
                _secrets.Clear();

            _secrets[key] = new CachedSecretEntry(secret, expiresAt);
        }
    }

    public void EvictSecret(string secretId)
    {
        lock (_secretLock)
        {
            _secretRevision++;
            List<SecretCacheKey>? toRemove = null;
            foreach (var key in _secrets.Keys)
            {
                if (string.Equals(key.SecretId, secretId, StringComparison.Ordinal))
                    (toRemove ??= []).Add(key);
            }

            if (toRemove is not null)
            {
                foreach (var key in toRemove)
                    _secrets.Remove(key);
            }
        }
    }

    public void EvictApplicationSecrets(string swarmId, string appName, string intentId)
    {
        lock (_secretLock)
        {
            _secretRevision++;
            RemoveApplicationEntriesLocked(swarmId, appName, intentId);
        }
    }

    private void RemoveApplicationEntriesLocked(string swarmId, string appName, string intentId)
    {
        List<SecretCacheKey>? toRemove = null;
        foreach (var key in _secrets.Keys)
        {
            if (string.Equals(key.SwarmId, swarmId, StringComparison.Ordinal) &&
                string.Equals(key.AppName, appName, StringComparison.Ordinal) &&
                string.Equals(key.IntentId, intentId, StringComparison.Ordinal))
            {
                (toRemove ??= []).Add(key);
            }
        }

        if (toRemove is not null)
        {
            foreach (var key in toRemove)
                _secrets.Remove(key);
        }
    }

    public bool TryGetNodeHostnames(
        string swarmId,
        DockerSwarmTask[] tasks,
        out Dictionary<string, string>? hostnamesById)
    {
        var entry = Volatile.Read(ref _nodeHostnames);
        if (entry is null ||
            !string.Equals(entry.SwarmId, swarmId, StringComparison.Ordinal) ||
            Stopwatch.GetTimestamp() >= entry.ExpiresAtStopwatchTicks)
        {
            hostnamesById = null;
            return false;
        }

        foreach (var task in tasks)
        {
            if (!string.IsNullOrWhiteSpace(task.NodeId) && !entry.HostnamesById.ContainsKey(task.NodeId))
            {
                hostnamesById = null;
                return false;
            }
        }

        hostnamesById = entry.HostnamesById;
        return true;
    }

    public Dictionary<string, string> CacheNodeHostnames(string swarmId, DockerNodeResponse[] nodes)
    {
        var map = new Dictionary<string, string>(nodes.Length, StringComparer.Ordinal);
        foreach (var node in nodes)
        {
            if (!string.IsNullOrWhiteSpace(node.Id) && !string.IsNullOrWhiteSpace(node.Description?.Hostname))
                map[node.Id] = node.Description.Hostname;
        }

        var expiresAt = Stopwatch.GetTimestamp() + NodeHostnameTtlStopwatchTicks;
        Volatile.Write(ref _nodeHostnames, new NodeHostnameCacheEntry(swarmId, expiresAt, map));
        return map;
    }
}
