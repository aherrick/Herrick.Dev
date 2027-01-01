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
            await db.SeenAlerts.Select(seen => seen.Key).ToHashSetAsync(),
            clock)
        {
            Closed = await db.ClosedCards.Select(card => card.Title).ToHashSetAsync()
        };
    }

    /// <summary>Notes that the user opened or closed a card on the Home page, by its title.</summary>
    public async Task Fold(string title, bool isOpen)
    {
        await using var db = await databases.CreateDbContextAsync();
        // It can be the same on two pages at once.
        await db.Database.ExecuteSqlAsync(isOpen
            ? $"DELETE FROM ClosedCards WHERE Title = {title}"
            : (FormattableString)$"INSERT OR IGNORE INTO ClosedCards VALUES ({title})");
        sync.NotifyChanged();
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

    /// <summary>Notes that the user has seen alerts, so that they're no longer new. They stay on the dashboard.</summary>
    public async Task See(IEnumerable<Alert> alerts)
    {
        await using var db = await databases.CreateDbContextAsync();
        foreach (var alert in alerts)
        {
            // It can be on two pages at once.
            await db.Database.ExecuteSqlAsync($"INSERT OR IGNORE INTO SeenAlerts VALUES ({alert.Key})");
        }
        sync.NotifyChanged();
    }

    /// <summary>Forgets what was seen or dismissed and has gone away, so that it's new if it comes back.</summary>
    public async Task ForgetWhatsOver(CancellationToken ct)
    {
        if ((await Load()).Over is { Count: > 0 } over)
        {
            await using var db = await databases.CreateDbContextAsync(ct);
            await db.DismissedAlerts.Where(dismissed => over.Contains(dismissed.Key)).ExecuteDeleteAsync(ct);
            await db.SeenAlerts.Where(seen => over.Contains(seen.Key)).ExecuteDeleteAsync(ct);
        }
    }
}
