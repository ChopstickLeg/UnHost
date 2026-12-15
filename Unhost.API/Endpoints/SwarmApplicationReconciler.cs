using Unhost.Application;

namespace Unhost.API.Endpoints;

internal sealed class SwarmApplicationReconciler(
    IServiceScopeFactory scopes, ILogger<SwarmApplicationReconciler> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(10));
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<SwarmApplications>().ReconcileAsync(logger, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception error)
            {
                logger.LogDebug(error, "Swarm application reconciliation could not run");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
