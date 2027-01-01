using System.Collections.Concurrent;
using Herrick.Dev.Data;
using Herrick.Dev.Providers;
using Microsoft.EntityFrameworkCore;

namespace Herrick.Dev.Services;

/// <summary>What came of asking a provider for one source: its data, or why there is none.</summary>
public sealed record Outcome(SourceData Data, Problem Problem = Problem.None, string Error = null, TimeSpan? RetryAfter = null);

/// <summary>
/// Brings connected accounts up to date. Each source has its own schedule and its own failures, and keeps its last good
/// result until a newer one replaces it.
/// </summary>
public sealed class SyncService(IDbContextFactory<AppDb> databases, IEnumerable<Provider> providers, SettingsFile settings,
    TimeProvider time, Clock clock, ILogger<SyncService> log)
{
    static readonly TimeSpan LongestWait = TimeSpan.FromHours(1);

    readonly ConcurrentDictionary<int, Gate> gates = [];
    // For each account that's syncing, the sources that aren't back yet.
    readonly ConcurrentDictionary<int, List<Source>> pending = [];

    /// <summary>Raised when something on the dashboard may have changed, on whichever thread changed it.</summary>
    public event Action Changed;

    public void NotifyChanged() => Changed?.Invoke();

    /// <summary>Whether a source is being asked now, or is next in line.</summary>
    public bool IsSyncing(Connection connection, Source source) =>
        pending.TryGetValue(connection.Id, out var sources) && sources.Exists(other => other.Id == source.Id);

    /// <summary>Syncs what's due, which after a restart is whatever came due in the meantime.</summary>
    public Task SyncDue(CancellationToken ct) => Sync(IsDue, ct);

    // Once a key is rejected, the account waits for the user to replace it instead of being asked again. A sign-in can come
    // back without this app, so that's worth another look.
    public bool IsDue(Connection connection, Source source) =>
        (ProviderOf(connection).SignsIn
            || !connection.Snapshots.Exists(s => s.Problem == Problem.SignIn && s.AttemptedAt >= connection.ConnectedAt))
        && !(connection.Snapshots.Find(s => s.Source == source.Id)?.NextAttemptAt > time.GetUtcNow());

    /// <summary>Syncs the sources asked for now, whenever they were due.</summary>
    public async Task Sync(Func<Connection, Source, bool> wanted, CancellationToken ct)
    {
        await using var db = await databases.CreateDbContextAsync(ct);
        var active = await db.Connections.Where(c => c.DisconnectedAt == null).Select(c => c.Id).ToListAsync(ct);
        await Task.WhenAll(active.Select(id => SyncConnection(id, wanted, ct)));
    }

    async Task SyncConnection(int id, Func<Connection, Source, bool> wanted, CancellationToken ct)
    {
        using var gate = await Lock(id, ct);
        await using var db = await databases.CreateDbContextAsync(ct);
        var connection = await db.Connections.Include(c => c.Snapshots).SingleOrDefaultAsync(c => c.Id == id && c.DisconnectedAt == null, ct);
        if (connection is null)
        {
            return;
        }
        var provider = ProviderOf(connection);
        // What was just put in the settings file may be another account's, so it isn't used before that's been checked.
        if (connection.SettingsMark != SettingsFile.Mark(settings.Read(provider)))
        {
            return;
        }

        var access = Open(provider, connection);
        var sources = provider.SourcesFor(connection.Settings).Where(source => wanted(connection, source)).ToList();
        try
        {
            while (sources is [var source, ..])
            {
                pending[id] = sources;
                NotifyChanged();
                var outcome = await Fetch(provider, source, access, ct);
                await Record(db, connection, source, outcome, ct);
                await db.SaveChangesAsync(ct);
                sources = outcome.Problem == Problem.SignIn ? [] : sources[1..];
            }
        }
        finally
        {
            if (pending.TryRemove(id, out _))
            {
                NotifyChanged();
            }
        }
    }

    Provider ProviderOf(Connection connection) => providers.Single(provider => provider.Id == connection.Provider);

    /// <summary>What a provider needs to answer for a saved account.</summary>
    public Access Open(Provider provider, Connection connection) => new()
    {
        Settings = connection.Settings,
        Secrets = Access.From(provider, settings.Read(provider)).Secrets,
        Tracked = connection.Tracked
    };

    /// <summary>Holds off any other sync of an account until the result is disposed of.</summary>
    public Task<IDisposable> Lock(int connectionId, CancellationToken ct) => gates.GetOrAdd(connectionId, _ => new()).Enter(ct);

    /// <summary>
    /// Asks for one source. What goes wrong comes back as a problem with no data, so nothing can take a failure for an empty
    /// answer.
    /// </summary>
    public async Task<Outcome> Fetch(Provider provider, Source source, Access access, CancellationToken ct)
    {
        try
        {
            return new(await source.Fetch(access, ct));
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            var failure = Explain(e, provider, source.Name, access);
            return new(null, failure.Problem, failure.Message, failure.RetryAfter);
        }
    }

    /// <summary>Logs what went wrong, and words it for the user. Neither gives away a key.</summary>
    public ProviderException Explain(Exception exception, Provider provider, string task, Access access)
    {
        if (exception is ProviderException known)
        {
            var message = access.Redact(known.Message);
            log.LogWarning("{Provider} {Task}: {Problem}. {Error}", provider.Name, task, known.Problem, message);
            return new(known.Problem, message) { RetryAfter = known.RetryAfter };
        }
        log.LogError("{Provider} {Task}: {Exception}", provider.Name, task, access.Redact(exception.ToString()));
        return new(Problem.Setup, $"{provider.Name} sent an answer Herrick.Dev doesn't understand.");
    }

    /// <summary>Notes how a source went. Only a success replaces its data, clears its problem and adds to its history.</summary>
    public async Task Record(AppDb db, Connection connection, Source source, Outcome outcome, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var snapshot = connection.Snapshots.Find(s => s.Source == source.Id);
        if (snapshot is null)
        {
            snapshot = new() { Source = source.Id };
            connection.Snapshots.Add(snapshot);
        }
        snapshot.AttemptedAt = now;
        snapshot.Problem = outcome.Problem;
        snapshot.Error = outcome.Error;
        if (outcome.Problem != Problem.None)
        {
            snapshot.Failures++;
            snapshot.NextAttemptAt = now + Backoff(source, snapshot.Failures, outcome);
            return;
        }

        await RecordHistory(db, connection, source, snapshot.Data, outcome.Data, now, ct);
        snapshot.NextAttemptAt = Next(source, outcome.Data, snapshot.SucceededAt, now);
        snapshot.Data = outcome.Data;
        snapshot.SucceededAt = now;
        snapshot.Failures = 0;
    }

    // When to ask again after an answer. The one before it was at the time given, if there was one.
    DateTimeOffset Next(Source source, SourceData data, DateTimeOffset? before, DateTimeOffset now)
    {
        // An app in review is watched more closely.
        var isInReview = data.Apps.Exists(app => app.State is ReleaseState.WaitingForReview or ReleaseState.InReview);
        var next = now + (isInReview ? TimeSpan.FromMinutes(10) : source.Every);
        if (source.Section != Section.Spending)
        {
            return next;
        }
        // What a new month costs is asked for as soon as it begins. There's hardly anything to tell by then, so the usual
        // check still comes at its own time.
        if (before < clock.StartOf(clock.MonthStart) && before + source.Every is { } usual && usual > now)
        {
            return usual;
        }
        var month = clock.StartOf(clock.MonthStart.AddMonths(1));
        return month < next ? month : next;
    }

    // One minute, then two, four and so on, up to the source's usual interval or an hour. A provider that asks for longer
    // gets it. Missing access won't fix itself in a minute, so that goes straight to the longest wait.
    static TimeSpan Backoff(Source source, int failures, Outcome outcome)
    {
        var longest = source.Every < LongestWait ? source.Every : LongestWait;
        var wait = outcome.Problem is Problem.Temporary or Problem.Offline
            ? TimeSpan.FromMinutes(Math.Min(Math.Pow(2, failures - 1), longest.TotalMinutes))
            : longest;
        return outcome.RetryAfter > wait ? outcome.RetryAfter.Value : wait;
    }

    static async Task RecordHistory(AppDb db, Connection connection, Source source, SourceData before, SourceData after,
        DateTimeOffset now, CancellationToken ct)
    {
        if (source.Id == Source.Spending)
        {
            db.DailyCosts.RemoveRange(await db.DailyCosts
                .Where(c => c.ConnectionId == connection.Id && c.Date >= after.CostsSince).ToListAsync(ct));
            db.DailyCosts.AddRange(after.Costs.Select(cost => new DailyCost
            {
                ConnectionId = connection.Id,
                Date = cost.Date,
                Item = cost.Item,
                Resource = cost.Resource,
                Amount = cost.Amount,
                Currency = cost.Currency
            }));
        }
        if (after.Balance is { } balance && balance != before?.Balance)
        {
            db.Balances.Add(new() { ConnectionId = connection.Id, At = now, Amount = balance.Amount, Currency = balance.Currency });
        }
        // The first look isn't a change. After it, any difference in what's live or pending is one.
        if (before is not null)
        {
            db.ReleaseChanges.AddRange(after.Apps
                .Where(app => before.Apps.Find(old => old.Id == app.Id && old.Store == app.Store) is not { } old
                    || (old.Live, old.Next, old.State) != (app.Live, app.Next, app.State))
                .Select(app => new ReleaseChange
                {
                    ConnectionId = connection.Id,
                    At = now,
                    App = app.Name,
                    Store = app.Store,
                    Live = app.Live,
                    Next = app.Next,
                    State = app.State
                }));
        }
    }
}
