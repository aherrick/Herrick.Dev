using Herrick.Dev.Providers;

namespace Herrick.Dev.Data;

/// <summary>An account the user connected. Its keys are in the <see cref="Services.SettingsFile"/>, never here.</summary>
public sealed class Connection
{
    public int Id { get; set; }

    public string Provider { get; set; }

    /// <summary>The provider's own ID for the account, so that reconnecting can't switch to another one.</summary>
    public string AccountId { get; set; }

    public string AccountName { get; set; }

    /// <summary>What isn't secret, such as the sites to check or the Azure directory.</summary>
    public Dictionary<string, string> Settings { get; set; } = [];

    /// <summary>Stands for what the settings file said when this was connected, to notice when it says something else.</summary>
    public string SettingsMark { get; set; }

    /// <summary>The subscriptions, apps or repositories to show. Empty shows them all, new ones included.</summary>
    public List<string> Tracked { get; set; } = [];

    /// <summary>A prepaid balance under this needs attention. Zero turns the warning off.</summary>
    public decimal LowBalance { get; set; } = 5;

    /// <summary>Charges over this in one month need attention. Zero turns the warning off.</summary>
    public decimal Budget { get; set; }

    public DateTimeOffset ConnectedAt { get; set; }

    /// <summary>Set once disconnected, while the account's history is kept.</summary>
    public DateTimeOffset? DisconnectedAt { get; set; }

    public List<Snapshot> Snapshots { get; set; } = [];
}

/// <summary>The last successful result of one source, and how the latest attempt went.</summary>
public sealed class Snapshot
{
    public int Id { get; set; }

    public int ConnectionId { get; set; }

    public string Source { get; set; }

    /// <summary>What the last successful sync found. Null until one succeeds, and kept when a later one fails.</summary>
    public SourceData Data { get; set; }

    public DateTimeOffset? SucceededAt { get; set; }

    public DateTimeOffset? AttemptedAt { get; set; }

    public DateTimeOffset NextAttemptAt { get; set; }

    public Problem Problem { get; set; }

    /// <summary>What the provider said went wrong, without any credentials.</summary>
    public string Error { get; set; }

    public int Failures { get; set; }
}

/// <summary>What one resource, project or product cost on one day.</summary>
public sealed class DailyCost
{
    public int Id { get; set; }

    public int ConnectionId { get; set; }

    public DateOnly Date { get; set; }

    public string Item { get; set; }

    /// <summary>The ID of the resource it's for, where the provider names one.</summary>
    public string Resource { get; set; }

    public decimal Amount { get; set; }

    public string Currency { get; set; }
}

/// <summary>A prepaid balance when it changed.</summary>
public sealed class BalanceReading
{
    public int Id { get; set; }

    public int ConnectionId { get; set; }

    public DateTimeOffset At { get; set; }

    public decimal Amount { get; set; }

    public string Currency { get; set; }
}

/// <summary>A change in what a store has live or pending, when it was first seen.</summary>
public sealed class ReleaseChange
{
    public int Id { get; set; }

    public int ConnectionId { get; set; }

    public DateTimeOffset At { get; set; }

    public string App { get; set; }

    public string Store { get; set; }

    public string Live { get; set; }

    public string Next { get; set; }

    public ReleaseState State { get; set; }
}

public enum Repeats
{
    Never,
    Monthly,
    Yearly
}

/// <summary>An expense or renewal the user added by hand, for what no provider reports.</summary>
public sealed class ManualEntry
{
    public int Id { get; set; }

    public string Name { get; set; }

    /// <summary>Null for something that only expires.</summary>
    public decimal? Amount { get; set; }

    public string Currency { get; set; } = "USD";

    /// <summary>A date it's charged or expires on. When it repeats, the others are counted forward from this one.</summary>
    public DateOnly Date { get; set; }

    public Repeats Repeats { get; set; }

    public string Url { get; set; }

    /// <summary>The date of a charge or expiry, counting from zero for <see cref="Date"/> itself.</summary>
    DateOnly Occurrence(int index) => Repeats == Repeats.Yearly ? Date.AddYears(index) : Date.AddMonths(index);

    /// <summary>The first date on or after <paramref name="today"/>, or <see cref="Date"/> itself if it doesn't repeat.</summary>
    public DateOnly Next(DateOnly today) => Repeats == Repeats.Never
        ? Date
        : Enumerable.Range(0, int.MaxValue).Select(Occurrence).First(date => date >= today);

    /// <summary>How often it was charged between two dates, both included.</summary>
    public int Charges(DateOnly from, DateOnly to) => Repeats == Repeats.Never
        ? Date >= from && Date <= to ? 1 : 0
        : Enumerable.Range(0, int.MaxValue).Select(Occurrence).TakeWhile(date => date <= to).Count(date => date >= from);
}
