using Herrick.Dev.Data;
using Herrick.Dev.Providers;
using Microsoft.EntityFrameworkCore;

namespace Herrick.Dev.Services;

/// <summary>
/// Adds, repairs and removes connections. A provider's part of the settings file is one account, connected for as long as
/// it's filled in, so when the user changes the file or the connection, the other follows. One the user signs in to isn't in
/// the file, so that's only connected and disconnected in the app.
/// </summary>
public sealed class ConnectionService(IDbContextFactory<AppDb> databases, IEnumerable<Provider> providers, SettingsFile settings,
    SyncService sync, TimeProvider time)
{
    static readonly TimeSpan Pause = TimeSpan.FromMinutes(1);

    // One change at a time, so that following the file can't meet a change made in the app halfway.
    readonly Gate gate = new();
    readonly Dictionary<string, Refusal> refusals = [];

    /// <summary>What's wrong with the settings the user gave, for the dashboard to show.</summary>
    public List<Alert> Alerts { get; private set; } = [];

    /// <summary>Settings that don't work, and when to try them again unless they change first.</summary>
    sealed record Refusal(string Mark, Alert Alert, DateTimeOffset RetryAt);

    /// <summary>Connects what the user filled in in the settings file, and disconnects what they emptied.</summary>
    public async Task Follow(CancellationToken ct)
    {
        using var turn = await gate.Enter(ct);
        settings.Refresh();
        await using var db = await databases.CreateDbContextAsync(ct);
        var connected = await db.Connections.AsNoTracking().Where(c => c.DisconnectedAt == null).ToListAsync(ct);
        foreach (var provider in providers.Where(provider => !provider.SignsIn))
        {
            await Follow(provider, connected.Find(c => c.Provider == provider.Id), ct);
        }

        List<Alert> alerts = [.. refusals.Values.Select(refusal => refusal.Alert)];
        if (settings.Problem is { } problem)
        {
            alerts.Add(new(true, problem, "Until it's fixed, what it said before still counts.", null, null)
            {
                Again = "the next time something's wrong with the file"
            });
        }
        if (!alerts.SequenceEqual(Alerts))
        {
            Alerts = alerts;
            sync.NotifyChanged();
        }
    }

    async Task Follow(Provider provider, Connection connection, CancellationToken ct)
    {
        var values = settings.Read(provider);
        var mark = SettingsFile.Mark(values);
        if (values.Count == 0)
        {
            if (connection is not null)
            {
                await Stop(connection.Id, ct);
            }
        }
        else if (connection?.SettingsMark != mark)
        {
            if (refusals.GetValueOrDefault(provider.Id) is { } refusal && refusal.Mark == mark && refusal.RetryAt > time.GetUtcNow())
            {
                return;
            }
            try
            {
                await Connect(provider, values, ct);
            }
            catch (ProviderException e)
            {
                // Only an outage passes by itself. Other settings that don't work either are something new.
                refusals[provider.Id] = new(mark, Refused(provider, connection, e) with { Key = $"{provider.Name} {mark}" },
                    e.Problem is Problem.Temporary or Problem.Offline ? time.GetUtcNow() + (e.RetryAfter ?? Pause) : DateTimeOffset.MaxValue);
                return;
            }
        }
        refusals.Remove(provider.Id);
    }

    static Alert Refused(Provider provider, Connection connection, ProviderException reason)
    {
        var detail = reason.Problem == Problem.SignIn ? $"{provider.Rejected} {reason.Message}" : reason.Message;
        var again = "if you change the settings and they still don't work";
        return connection is null
            ? new(false, $"{provider.Name} isn't connected yet.", detail, $"Connect {provider.Name}", $"/connections/add/{provider.Id}") { Again = again }
            : new(true, $"{provider.Name} isn't connected with its new settings yet.", detail, provider.Replace, $"/connections/{connection.Id}/reconnect") { Again = again };
    }

    async Task Connect(Provider provider, Dictionary<string, string> values, CancellationToken ct)
    {
        var access = Access.From(provider, values);
        var account = await Verify(provider, access, ct);
        await using var db = await databases.CreateDbContextAsync(ct);
        access.Tracked = await db.Connections.Where(c => c.Provider == provider.Id && c.AccountId == account.Id)
            .Select(c => c.Tracked).SingleOrDefaultAsync(ct) ?? [];
        await Connect(provider, account, access, [], ct);
    }

    /// <summary>
    /// Saves an account with the results of its access test, so that nothing is asked twice. An account that's known
    /// already, even a disconnected one, is updated and keeps its history.
    /// </summary>
    public async Task<int> Save(Provider provider, Account account, Access access, Dictionary<Source, Outcome> tests, CancellationToken ct)
    {
        using var turn = await gate.Enter(ct);
        settings.Write(provider, access);
        return await Connect(provider, account, access, tests, ct);
    }

    async Task<int> Connect(Provider provider, Account account, Access access, Dictionary<Source, Outcome> tests, CancellationToken ct)
    {
        await using var db = await databases.CreateDbContextAsync(ct);
        // The file has room for one account of each provider, so this one takes the place of any other.
        var others = db.Connections.Where(c => c.Provider == provider.Id && c.AccountId != account.Id && c.DisconnectedAt == null);
        foreach (var other in await others.Select(c => c.Id).ToListAsync(ct))
        {
            await Stop(other, ct);
        }

        var id = await FindOrAdd(db, provider, account, ct);
        using var turn = await sync.Lock(id, ct);
        var connection = await db.Connections.Include(c => c.Snapshots).SingleAsync(c => c.Id == id, ct);
        var now = time.GetUtcNow();
        connection.AccountName = account.Name;
        connection.Settings = access.Settings;
        connection.SettingsMark = SettingsFile.Mark(settings.Read(provider));
        connection.Tracked = access.Tracked;
        connection.ConnectedAt = now;
        connection.DisconnectedAt = null;
        // Everything is due again, and its warnings stay until that succeeds.
        foreach (var snapshot in connection.Snapshots)
        {
            snapshot.NextAttemptAt = now;
        }
        foreach (var (source, outcome) in tests)
        {
            await sync.Record(db, connection, source, outcome, ct);
        }
        await db.SaveChangesAsync(ct);
        sync.NotifyChanged();
        return id;
    }

    // A new account counts as disconnected until everything about it is saved, so that no sync starts too early.
    async Task<int> FindOrAdd(AppDb db, Provider provider, Account account, CancellationToken ct)
    {
        var known = await db.Connections.Where(c => c.Provider == provider.Id && c.AccountId == account.Id)
            .Select(c => (int?)c.Id).SingleOrDefaultAsync(ct);
        if (known is { } id)
        {
            return id;
        }
        var connection = new Connection { Provider = provider.Id, AccountId = account.Id, DisconnectedAt = time.GetUtcNow() };
        db.Connections.Add(connection);
        await db.SaveChangesAsync(ct);
        return connection.Id;
    }

    /// <summary>Replaces the key or sign-in of an account, then syncs it.</summary>
    public async Task Reconnect(int id, Account account, Access access, CancellationToken ct)
    {
        using (await gate.Enter(ct))
        {
            await using var db = await databases.CreateDbContextAsync(ct);
            var connection = await db.Connections.AsNoTracking().SingleAsync(c => c.Id == id, ct);
            if (connection.AccountId != account.Id)
            {
                throw new ProviderException(Problem.Setup,
                    $"That belongs to {account.Name}, but this connection is for {connection.AccountName}. Disconnect this one first to switch.");
            }
            var provider = ProviderOf(connection);
            access.Tracked = connection.Tracked;
            settings.Write(provider, access);
            await Connect(provider, account, access, [], ct);
        }
        await sync.Sync((connection, source) => connection.Id == id && sync.IsDue(connection, source), ct);
    }

    /// <summary>Changes what doesn't depend on the key, such as the list of sites, then syncs the account.</summary>
    public async Task Change(Connection connection, Dictionary<string, string> changes, CancellationToken ct)
    {
        var provider = ProviderOf(connection);
        var values = settings.Read(provider);
        foreach (var (key, value) in changes)
        {
            values[key] = value;
        }
        var access = Access.From(provider, values);
        await Reconnect(connection.Id, await Verify(provider, access, ct), access, ct);
    }

    /// <summary>Confirms whose key or sign-in it is. Whatever goes wrong comes out worded for the user.</summary>
    public async Task<Account> Verify(Provider provider, Access access, CancellationToken ct)
    {
        try
        {
            return await provider.Verify(access, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw sync.Explain(e, provider, "account", access);
        }
    }

    /// <summary>Lists what a connection can track.</summary>
    public async Task<List<Choice>> Choices(Connection connection, CancellationToken ct)
    {
        var provider = ProviderOf(connection);
        return (await Verify(provider, sync.Open(provider, connection), ct)).Choices;
    }

    /// <summary>Runs a failed build again, then looks how it's doing.</summary>
    public async Task RunAgain(Connection connection, Build build, CancellationToken ct)
    {
        var provider = ProviderOf(connection);
        var access = sync.Open(provider, connection);
        try
        {
            await provider.RunAgain(build, access, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw sync.Explain(e, provider, "build", access);
        }
        await sync.Sync((candidate, source) => candidate.Id == connection.Id && source.Section == Section.GitHub, ct);
    }

    Provider ProviderOf(Connection connection) => providers.Single(provider => provider.Id == connection.Provider);

    public async Task Track(int id, List<string> tracked, CancellationToken ct)
    {
        await Update(id, connection => connection.Tracked = tracked, ct);
        await sync.Sync((connection, _) => connection.Id == id, ct);
    }

    public Task WarnBelow(int id, decimal balance, CancellationToken ct) =>
        Update(id, connection => connection.LowBalance = balance, ct);

    public Task WarnAbove(int id, decimal budget, CancellationToken ct) =>
        Update(id, connection => connection.Budget = budget, ct);

    async Task Update(int id, Action<Connection> change, CancellationToken ct)
    {
        await using var db = await databases.CreateDbContextAsync(ct);
        change(await db.Connections.SingleAsync(c => c.Id == id, ct));
        await db.SaveChangesAsync(ct);
        sync.NotifyChanged();
    }

    /// <summary>Stops syncing an account and removes its keys. Its history stays until it's cleared.</summary>
    public async Task Disconnect(int id, CancellationToken ct)
    {
        using var turn = await gate.Enter(ct);
        await using var db = await databases.CreateDbContextAsync(ct);
        settings.Write(ProviderOf(await db.Connections.AsNoTracking().SingleAsync(c => c.Id == id, ct)), new());
        await Stop(id, ct);
    }

    async Task Stop(int id, CancellationToken ct)
    {
        // A sync that's under way finishes first, so that nothing is recorded after this.
        using var turn = await sync.Lock(id, ct);
        await Update(id, connection =>
        {
            connection.DisconnectedAt = time.GetUtcNow();
            connection.SettingsMark = null;
        }, ct);
    }

    /// <summary>Removes a disconnected account and everything recorded for it.</summary>
    public async Task ClearHistory(int id, CancellationToken ct)
    {
        await using var db = await databases.CreateDbContextAsync(ct);
        await db.Connections.Where(c => c.Id == id && c.DisconnectedAt != null).ExecuteDeleteAsync(ct);
        sync.NotifyChanged();
    }
}
