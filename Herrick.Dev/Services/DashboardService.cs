using Herrick.Dev.Data;
using Herrick.Dev.Providers;
using Microsoft.EntityFrameworkCore;

namespace Herrick.Dev.Services;

/// <summary>Reads what the pages show from the database.</summary>
public sealed class DashboardService(IDbContextFactory<AppDb> databases, IEnumerable<Provider> providers, ConnectionService connections,
    SyncService sync, Clock clock)
{
    const int ReleasesShown = 50;

    public async Task<Dashboard> Load()
    {
        await using var db = await databases.CreateDbContextAsync();
        var start = clock.StartOf(clock.HistoryStart);
        var earlier = await db.Balances.AsNoTracking().Where(b => b.At < start)
            .GroupBy(b => b.ConnectionId).Select(group => group.OrderByDescending(b => b.At).First()).ToListAsync();
        return new(
            await db.Connections.AsNoTracking().Include(c => c.Snapshots).OrderBy(c => c.Id).ToListAsync(),
            providers,
            await db.DailyCosts.AsNoTracking().Where(c => c.Date >= clock.HistoryStart).ToListAsync(),
            [.. earlier, .. await db.Balances.AsNoTracking().Where(b => b.At >= start).ToListAsync()],
            await db.ReleaseChanges.AsNoTracking().Where(r => db.Connections.Any(c => c.Id == r.ConnectionId && c.DisconnectedAt == null))
                .OrderByDescending(r => r.At).Take(ReleasesShown).ToListAsync(),
            connections.Alerts,
            await db.DismissedAlerts.Select(dismissed => dismissed.Key).ToHashSetAsync(),
            clock);
    }

    /// <summary>Takes alerts off the dashboard for good. What happens again after that is new.</summary>
    public async Task Dismiss(params IEnumerable<Alert> alerts)
    {
        await using var db = await databases.CreateDbContextAsync();
        foreach (var alert in alerts)
        {
            // Saying it twice, as with a double click, changes nothing.
            await db.Database.ExecuteSqlAsync($"INSERT OR IGNORE INTO DismissedAlerts VALUES ({alert.Key})");
        }
        sync.NotifyChanged();
    }

    /// <summary>Forgets what was dismissed and has gone away, so that it's new if it comes back.</summary>
    public async Task ForgetDismissed(CancellationToken ct)
    {
        await using var db = await databases.CreateDbContextAsync(ct);
        if (await db.DismissedAlerts.AnyAsync(ct) && (await Load()).Over is { Count: > 0 } over)
        {
            await db.DismissedAlerts.Where(dismissed => over.Contains(dismissed.Key)).ExecuteDeleteAsync(ct);
        }
    }
}
