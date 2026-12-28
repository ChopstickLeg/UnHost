using Unhost.Application;

namespace Unhost.API.Recovery;

internal sealed class BackupRestartTrigger(
    IHostApplicationLifetime lifetime,
    IWebHostEnvironment environment,
    ILogger<BackupRestartTrigger> logger) : IBackupRestartTrigger
{
    public bool TriggersProcessRestart => !environment.IsEnvironment("Testing");

    public void ScheduleRestart()
    {
        if (!TriggersProcessRestart)
        {
            logger.LogInformation("Backup restore staged in Testing environment; skipping automatic process shutdown.");
            return;
        }

        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(350));
            logger.LogInformation("Stopping UnHost to activate the staged control-plane backup restore.");
            lifetime.StopApplication();
        });
    }
}
