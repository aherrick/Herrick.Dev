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
            await db.MutedAlerts.Select(muted => muted.Key).ToHashSetAsync(),
            clock);
    }

    /// <summary>Keeps an alert out of the way until it goes away or is unmuted.</summary>
    public async Task Mute(Alert alert, bool isMuted)
    {
        await using var db = await databases.CreateDbContextAsync();
        // Saying it twice, as with a double click, changes nothing.
        await (isMuted
            ? db.Database.ExecuteSqlAsync($"INSERT OR IGNORE INTO MutedAlerts VALUES ({alert.Key})")
            : db.MutedAlerts.Where(muted => muted.Key == alert.Key).ExecuteDeleteAsync());
        sync.NotifyChanged();
    }

    /// <summary>Unmutes what has gone away, so that it's new if it comes back.</summary>
    public async Task EndMutes(CancellationToken ct)
    {
        await using var db = await databases.CreateDbContextAsync(ct);
        if (await db.MutedAlerts.AnyAsync(ct) && (await Load()).Over is { Count: > 0 } over)
        {
            await db.MutedAlerts.Where(muted => over.Contains(muted.Key)).ExecuteDeleteAsync(ct);
        }
    }
}
