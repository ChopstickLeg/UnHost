namespace Unhost.API.Agents;

public sealed class AgentPkiRotationService(
    AgentPkiCoordinator coordinator,
    AgentPkiOptions options,
    ILogger<AgentPkiRotationService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var interval = options.RotationCheckInterval > TimeSpan.Zero
            ? options.RotationCheckInterval
            : TimeSpan.FromHours(24);

        // Run an initial check on startup so any pending rotation or near-expiry certificate is handled promptly.
        await RunSafelyAsync(stoppingToken);

        using var timer = new PeriodicTimer(interval, options.TimeProvider);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!await timer.WaitForNextTickAsync(stoppingToken))
                {
                    break;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }

            await RunSafelyAsync(stoppingToken);
        }
    }

    private async Task RunSafelyAsync(CancellationToken stoppingToken)
    {
        try
        {
            await coordinator.RunMaintenanceTickAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown.
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Agent PKI rotation background check failed.");
        }
    }
}
