using System.Threading.Channels;
using Unhost.Infrastructure.Docker;

namespace Unhost.API.Endpoints;

internal sealed class ServiceLogStreams(DockerService docker, ILogger<ServiceLogStreams> logger)
{
    public const int MaximumTail = 1000;
    private const int MaximumReplayCharacters = 256 * 1024;
    private readonly object _gate = new();
    private readonly Dictionary<(string SwarmId, string Id, int Tail), Feed> _feeds = [];

    public async Task<Subscription> SubscribeAsync(string swarmId, string id, int tail, CancellationToken cancellationToken)
    {
        var key = (swarmId, id, tail);
        var channel = Channel.CreateBounded<DockerLogEntry>(MaximumTail + 64);
        Feed feed;
        bool start;
        lock (_gate)
        {
            start = !_feeds.TryGetValue(key, out var existing);
            feed = existing ?? new Feed();
            if (start)
            {
                _feeds.Add(key, feed);
            }
            foreach (var entry in feed.Replay)
            {
                channel.Writer.TryWrite(entry);
            }
            feed.Viewers.Add(channel.Writer);
        }

        var subscription = new Subscription(channel.Reader, () =>
        {
            lock (_gate)
            {
                channel.Writer.TryComplete();
                feed.Viewers.Remove(channel.Writer);
                if (feed.Viewers.Count == 0 && _feeds.GetValueOrDefault(key) == feed)
                {
                    _feeds.Remove(key);
                    feed.Stop.Cancel();
                }
            }
        });

        if (start)
        {
            _ = PumpAsync(key, feed);
        }
        try
        {
            if (await feed.Opened.Task.WaitAsync(cancellationToken) is { } failure)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
            }
            return subscription;
        }
        catch
        {
            subscription.Dispose();
            throw;
        }
    }

    private async Task PumpAsync((string SwarmId, string Id, int Tail) key, Feed feed)
    {
        try
        {
            var cancellationToken = feed.Stop.Token;
            using var response = await docker.OpenServiceLogsAsync(key.Id, key.Tail, cancellationToken);
            try
            {
                await DockerService.EnsureSuccessAsync(response, cancellationToken);
            }
            catch (HttpRequestException error) when (error.StatusCode == System.Net.HttpStatusCode.NotImplemented ||
                error.Message.Contains("logging driver", StringComparison.OrdinalIgnoreCase))
            {
                throw new HttpRequestException(
                    "Docker cannot read logs with this logging driver. Configure the application to use local, json-file, or journald.",
                    error, System.Net.HttpStatusCode.NotImplemented);
            }
            var multiplexed = response.Content.Headers.ContentType?.MediaType switch
            {
                "application/vnd.docker.multiplexed-stream" => true,
                "application/vnd.docker.raw-stream" => false,
                _ => throw new HttpRequestException("Docker returned an unexpected service log format.")
            };
            await using var body = await response.Content.ReadAsStreamAsync(cancellationToken);
            feed.Opened.TrySetResult(null);

            await foreach (var entry in DockerLogReader.ReadAsync(body, multiplexed, cancellationToken))
            {
                lock (_gate)
                {
                    if (key.Tail > 0)
                    {
                        feed.Replay.Enqueue(entry);
                        feed.ReplayCharacters += entry.Text.Length;
                        while (feed.Replay.Count > key.Tail || feed.ReplayCharacters > MaximumReplayCharacters)
                        {
                            feed.ReplayCharacters -= feed.Replay.Dequeue().Text.Length;
                        }
                    }
                    feed.Viewers.RemoveWhere(viewer =>
                    {
                        if (viewer.TryWrite(entry))
                        {
                            return false;
                        }
                        viewer.TryComplete();
                        return true;
                    });
                    if (feed.Viewers.Count == 0)
                    {
                        if (_feeds.GetValueOrDefault(key) == feed)
                        {
                            _feeds.Remove(key);
                        }
                        break;
                    }
                }
            }
        }
        catch (Exception error)
        {
            if (!feed.Opened.TrySetResult(error) && !feed.Stop.IsCancellationRequested)
            {
                logger.LogWarning(error, "Docker service log stream ended for {ServiceId}", key.Id);
                var message = string.IsNullOrWhiteSpace(error.Message)
                    ? "Docker reported an error while reading service logs."
                    : error.Message;
                lock (_gate)
                {
                    foreach (var viewer in feed.Viewers)
                    {
                        viewer.TryWrite(new DockerLogEntry("error", message));
                    }
                }
            }
        }
        finally
        {
            lock (_gate)
            {
                if (_feeds.GetValueOrDefault(key) == feed)
                {
                    _feeds.Remove(key);
                }
                foreach (var viewer in feed.Viewers)
                {
                    viewer.TryComplete();
                }
                feed.Viewers.Clear();
                feed.Stop.Dispose();
            }
        }
    }

    private sealed class Feed
    {
        public CancellationTokenSource Stop { get; } = new();
        public TaskCompletionSource<Exception?> Opened { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public HashSet<ChannelWriter<DockerLogEntry>> Viewers { get; } = [];
        public Queue<DockerLogEntry> Replay { get; } = new();
        public int ReplayCharacters { get; set; }
    }

    internal sealed class Subscription(ChannelReader<DockerLogEntry> reader, Action unsubscribe) : IDisposable
    {
        public ChannelReader<DockerLogEntry> Reader { get; } = reader;
        public void Dispose() => unsubscribe();
    }
}
