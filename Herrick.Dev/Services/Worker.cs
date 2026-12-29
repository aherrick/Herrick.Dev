namespace Herrick.Dev.Services;

/// <summary>Keeps the dashboard current for as long as the app runs.</summary>
public sealed class Worker(ConnectionService connections, SyncService sync, DashboardService dashboards, ILogger<Worker> log)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stopping)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        do
        {
            try
            {
                await Round(stopping);
            }
            // Keep the timer going whatever goes wrong, such as a full disk. The next round tries again.
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.LogError(e, "A sync round failed.");
            }
        }
        while (await timer.WaitForNextTickAsync(stopping));
    }

    /// <summary>Takes in changes to the settings file, syncs what's due, then sees which dismissed alerts have gone away.</summary>
    public async Task Round(CancellationToken ct)
    {
        await connections.Follow(ct);
        await sync.SyncDue(ct);
        await dashboards.ForgetDismissed(ct);
    }
}
