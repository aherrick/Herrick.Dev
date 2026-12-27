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
        // In the first days of March, the last 30 days go back further than last month.
        DateOnly[] firstDays = [clock.LastMonthStart, clock.Today.AddDays(-30)];
        var firstDay = firstDays.Min();
        var start = clock.StartOf(firstDay);
        var earlier = await db.Balances.AsNoTracking().Where(b => b.At < start)
            .GroupBy(b => b.ConnectionId).Select(group => group.OrderByDescending(b => b.At).First()).ToListAsync();
        return new(
            await db.Connections.AsNoTracking().Include(c => c.Snapshots).OrderBy(c => c.Id).ToListAsync(),
            providers,
            await db.DailyCosts.AsNoTracking().Where(c => c.Date >= firstDay).ToListAsync(),
            [.. earlier, .. await db.Balances.AsNoTracking().Where(b => b.At >= start).ToListAsync()],
            await db.ReleaseChanges.AsNoTracking().Where(r => db.Connections.Any(c => c.Id == r.ConnectionId && c.DisconnectedAt == null))
                .OrderByDescending(r => r.At).Take(ReleasesShown).ToListAsync(),
            connections.Alerts,
            await db.MutedAlerts.Select(muted => muted.Key).ToHashSetAsync(),
            clock);
    }

    /// <summary>Keeps an alert out of the way, also when it comes back, until it's unmuted.</summary>
    public async Task Mute(Alert alert, bool isMuted)
    {
        await using var db = await databases.CreateDbContextAsync();
        // Saying it twice, as with a double click, changes nothing.
        await (isMuted
            ? db.Database.ExecuteSqlAsync($"INSERT OR IGNORE INTO MutedAlerts VALUES ({alert.Key})")
            : db.MutedAlerts.Where(muted => muted.Key == alert.Key).ExecuteDeleteAsync());
        sync.NotifyChanged();
    }
}
