using Herrick.Dev.Data;
using Herrick.Dev.Providers;
using Microsoft.EntityFrameworkCore;

namespace Herrick.Dev.Services;

/// <summary>What a resource, project or product cost this month and last.</summary>
/// <param name="Resource">The ID of the resource, where the provider names one.</param>
public sealed record ItemCost(string Item, string Resource, Money ThisMonth, Money LastMonth);

/// <summary>What was recorded for one account over time, newest first.</summary>
public sealed record History(List<ItemCost> Costs, List<BalanceReading> Balances, List<ReleaseChange> Releases);

/// <summary>Reads what the pages show from the database.</summary>
public sealed class DashboardService(IDbContextFactory<AppDb> databases, IEnumerable<Provider> providers, ConnectionService connections,
    Clock clock)
{
    const int HistoryShown = 50;

    public async Task<Dashboard> Load()
    {
        await using var db = await databases.CreateDbContextAsync();
        // That's this month too, even on its 31st.
        var firstDay = clock.Today.AddDays(-30);
        var start = clock.StartOf(firstDay);
        var earlier = await db.Balances.AsNoTracking().Where(b => b.At < start)
            .GroupBy(b => b.ConnectionId).Select(group => group.OrderByDescending(b => b.At).First()).ToListAsync();
        return new(
            await db.Connections.AsNoTracking().Include(c => c.Snapshots).OrderBy(c => c.Id).ToListAsync(),
            providers,
            await db.DailyCosts.AsNoTracking().Where(c => c.Date >= firstDay).ToListAsync(),
            [.. earlier, .. await db.Balances.AsNoTracking().Where(b => b.At >= start).ToListAsync()],
            await db.ManualEntries.AsNoTracking().OrderBy(e => e.Name).ToListAsync(),
            connections.Alerts,
            clock);
    }

    public async Task<History> LoadHistory(int connectionId)
    {
        await using var db = await databases.CreateDbContextAsync();
        var (thisMonth, lastMonth) = (clock.MonthStart, clock.MonthStart.AddMonths(-1));
        var costs = await db.DailyCosts.AsNoTracking().Where(c => c.ConnectionId == connectionId && c.Date >= lastMonth).ToListAsync();
        return new(
            [.. costs.GroupBy(cost => (cost.Item, cost.Resource, cost.Currency))
                .Select(group => new ItemCost(group.Key.Item, group.Key.Resource,
                    new(group.Where(cost => cost.Date >= thisMonth).Sum(cost => cost.Amount), group.Key.Currency),
                    new(group.Where(cost => cost.Date < thisMonth).Sum(cost => cost.Amount), group.Key.Currency)))
                .OrderByDescending(item => item.ThisMonth.Amount).ThenByDescending(item => item.LastMonth.Amount)],
            await db.Balances.AsNoTracking().Where(b => b.ConnectionId == connectionId).OrderByDescending(b => b.At).Take(HistoryShown).ToListAsync(),
            await db.ReleaseChanges.AsNoTracking().Where(r => r.ConnectionId == connectionId).OrderByDescending(r => r.At).Take(HistoryShown).ToListAsync());
    }
}
