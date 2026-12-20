using System.Collections.Concurrent;
using Unhost.Agent.V1;
using Unhost.Docker;

namespace Unhost.Agent;

// Lifetime is one Connect call. A reconnect must never resume a previous viewer's stream.
internal sealed class AgentLogStreams(
    DockerService docker,
    ServiceLogStreams streams,
    Func<AgentMessage, Task> send,
    CancellationToken connection)
{
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _active = new();

    public void Stop(string id)
    {
        if (!_active.TryRemove(id, out var stop)) return;
        try { stop.Cancel(); }
        catch (ObjectDisposedException) { } // The Docker stream ended concurrently.
    }

    public async Task FollowAsync(string id, FollowLogsRequest request)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(connection);
        if (!_active.TryAdd(id, stop)) return;
        var ct = stop.Token;
        try
        {
            if (SwarmIngress.EngineState(await docker.GetInfoAsync(ct)) != "manager" ||
                (await docker.GetSwarmAsync(ct)).Id != request.SwarmId)
                throw new HttpRequestException("The agent is no longer managing the selected swarm.",
                    null, System.Net.HttpStatusCode.Conflict);

            var service = await docker.InspectServiceAsync(request.ServiceId, ct);
            using var subscription = await streams.SubscribeAsync(request.SwarmId, service.Id, request.Tail, ct);
            await send(new AgentMessage { RequestId = id, Empty = new EmptyResponse() });
            await foreach (var entry in subscription.Reader.ReadAllAsync(ct))
            {
                ct.ThrowIfCancellationRequested();
                await send(new AgentMessage
                {
                    RequestId = id,
                    LogEntry = new ServiceLogLine { Stream = entry.Stream, Message = entry.Text }
                });
            }
            await send(new AgentMessage { RequestId = id, LogsEnded = true });
        }
        catch (Exception error)
        {
            if (ct.IsCancellationRequested) return;
            var status = error switch
            {
                HttpRequestException { StatusCode: { } code } => (int)code,
                DockerOperationException operation => operation.StatusCode,
                _ => 502
            };
            try
            {
                await send(new AgentMessage
                {
                    RequestId = id,
                    Error = new ErrorResponse { Code = "service_logs", Message = error.Message, StatusCode = status }
                });
            }
            catch (Exception writeError)
            {
                Console.Error.WriteLine($"Could not report log stream failure: {writeError.Message}");
            }
        }
        finally
        {
            _active.TryRemove(id, out _);
        }
    }
}
