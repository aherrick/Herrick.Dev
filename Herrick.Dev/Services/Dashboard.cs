using Herrick.Dev.Data;
using Herrick.Dev.Providers;

namespace Herrick.Dev.Services;

/// <summary>One source of one account, with its latest sync. The snapshot is null until its first attempt.</summary>
public sealed record Feed(Connection Connection, Provider Provider, Source Source, Snapshot Snapshot)
{
    /// <summary>It has never synced, so there's nothing to show, not even zero.</summary>
    public bool IsUnknown => Snapshot?.SucceededAt is null;

    public bool HasProblem => Snapshot is { Problem: not Problem.None };

    /// <summary>The latest attempt failed, so what's shown is from an earlier one.</summary>
    public bool IsStale => HasProblem && !IsUnknown;
}

/// <summary>Something on the dashboard, with where it came from.</summary>
public sealed record Row<T>(T Item, Feed Feed);

/// <summary>Something to act on: what's wrong, what that means, and the one thing to do next.</summary>
/// <param name="Url">Where to do it, or null when the details have to say.</param>
public sealed record Alert(bool IsCritical, string Title, string Detail, string Action, string Url)
{
    /// <summary>What it is when nothing's wrong and the user may only want to know, such as "GitHub notification".</summary>
    public string Info { get; init; }

    public bool IsInfo => Info is not null;

    /// <summary>What it's about, for an alert whose title changes while that stays the same, or the other way around.</summary>
    public string Key { get => field ?? Title; init; }

    /// <summary>When it shows again once it's dismissed, to complete "Shows again".</summary>
    public required string Again { get; init; }

    /// <summary>The user hasn't seen it yet.</summary>
    public bool IsNew { get; init; }

    /// <summary>The sources to sync again, when trying again is the thing to do.</summary>
    public Func<Connection, Source, bool> Retry { get; init; }

    /// <summary>The failed build it's about, which can be run again.</summary>
    public Row<Build> Build { get; init; }
}

/// <summary>What can cause an <see cref="Alert"/> about an account.</summary>
/// <param name="What">What it is in general, such as "A build failed".</param>
/// <param name="Again">The same as in the alert.</param>
public sealed record Cause(string What, string Again);

/// <summary>Something that was paid for, such as a resource or a product.</summary>
/// <param name="Resource">The ID of the resource, where the provider names one.</param>
/// <param name="Months">What it cost in each of <see cref="Dashboard.Months"/>, which is zero for one that its account doesn't know.</param>
public sealed record Charge(string Item, string Resource, List<Money> Months)
{
    public Money ThisMonth => Months[^1];

    public Money LastMonth => Months[^2];

    public decimal Total => Months.Sum(month => month.Amount);

    /// <summary>What it cost when, in those months.</summary>
    public List<(DateOnly Date, Money Amount)> Days { get; init; } = [];

    /// <summary>The resource isn't there anymore.</summary>
    public bool IsDeleted { get; init; }
}

/// <param name="Months">What each of <see cref="Dashboard.Months"/> came to: null for a past one that isn't known, and empty for one without
/// charges. This one counts as one without until it's been checked. Null altogether when it never synced.</param>
/// <param name="Missing">What this month leaves out, or null when it's complete.</param>
/// <param name="Url">The page to change it on.</param>
public sealed record SpendingLine(string Name, List<List<Money>> Months, string Missing, string Url)
{
    public List<Money> ThisMonth => Months?[^1];

    public List<Money> LastMonth => Months?[^2];

    /// <summary>What was spent when, in this month and in each one before that's known from its first day.</summary>
    public List<(DateOnly Date, Money Amount)> Days { get; init; } = [];

    /// <summary>What a month can cost before it needs attention. Zero when there's no limit.</summary>
    public decimal Budget { get; init; }

    /// <summary>What it's made of: what's still there, then what's deleted, each with the most expensive first. Empty when that isn't known.</summary>
    public List<Charge> Charges { get; init; } = [];
}

/// <summary>What was spent by the end of each day of a month, from the first. This month's days go up to today.</summary>
public sealed record MonthByDay(DateOnly Start, List<Money> Days)
{
    public Money Total => Days[^1];
}

/// <summary>How spending went, for all accounts together or for one of them or its services.</summary>
/// <param name="Months">Those that are known, from the first one with charges up to this one. Last month is there without any, too.</param>
public sealed record Trend(List<MonthByDay> Months)
{
    public List<Money> ThisMonth => Months[^1].Days;

    /// <summary>Empty when it isn't known.</summary>
    public List<Money> LastMonth => Months.Find(month => month.Start == Months[^1].Start.AddMonths(-1))?.Days ?? [];
}

public sealed record BalanceLine(string Name, Money Amount, Feed Feed, bool IsLow)
{
    /// <summary>What was spent lately, and over which period, such as "in the last 7 days".</summary>
    public List<(Money Amount, string Period)> Spent { get; init; } = [];

    /// <summary>How long it lasts at that rate, or null when that can't be said.</summary>
    public int? DaysLeft { get; init; }
}

/// <param name="Kind">What it is, such as "Domain".</param>
/// <param name="Impact">What it means when the day comes.</param>
/// <param name="Action">What's at the address, to put on a button.</param>
public sealed record RenewalLine(string Name, string Kind, string Impact, DateOnly Date, string Action, string Url);

/// <summary>What the pages show, worked out from what's saved. Nothing here contacts a provider.</summary>
public sealed class Dashboard
{
    const int Month = 30;
    const int Week = 7;
    const int ReadingsShown = 50;

    /// <summary>The percentage of a plan's minutes that needs attention. GitHub itself sends an email at 90.</summary>
    public const int NearlyUsed = 80;

    readonly Clock clock;
    readonly List<Provider> providers;
    readonly List<Feed> feeds;

    /// <param name="known">Every connection with its snapshots, disconnected ones included.</param>
    /// <param name="costs">This month's and the past months'.</param>
    /// <param name="balances">The same, and for each connection the last one before.</param>
    /// <param name="releases">The latest changes, the newest first.</param>
    /// <param name="alerts">About the settings the user gave. The rest are worked out here.</param>
    /// <param name="dismissed">The keys of those the user dismissed.</param>
    /// <param name="seen">The keys of those the user has seen.</param>
    /// <param name="dismissedResources">What was worth a look until the user dismissed it.</param>
    public Dashboard(List<Connection> known, IEnumerable<Provider> providers, List<DailyCost> costs, List<BalanceReading> balances,
        List<ReleaseChange> releases, List<Alert> alerts, HashSet<string> dismissed, HashSet<string> seen,
        List<DismissedResource> dismissedResources, Clock clock)
    {
        this.clock = clock;
        this.providers = [.. providers];
        Months = [.. Enumerable.Range(0, Cost.PastMonths + 1).Select(clock.HistoryStart.AddMonths)];
        Releases = releases;
        Connections = known.FindAll(connection => connection.DisconnectedAt is null);
        Disconnected = known.FindAll(connection => connection.DisconnectedAt is not null);
        feeds = [.. Connections.SelectMany(FeedsOf)];
        // What's on its way comes first, and what was never released last.
        Apps = [.. Rows(data => data.Apps).OrderBy(row => row.Item.IsDraft).ThenByDescending(row => row.Item.State is > ReleaseState.Testing and < ReleaseState.Live)];
        Sites = Rows(data => data.Sites);
        Repos = Rows(data => data.Repos);
        // Last month's have started over since.
        Minutes = feeds.Where(feed => feed.Snapshot?.Data?.Minutes is not null && MissingFrom(feed) is null)
            .Select(feed => new Row<BuildMinutes>(feed.Snapshot.Data.Minutes, feed)).FirstOrDefault();
        Renewals = FindRenewals();
        Balances = FindBalances(costs, balances);
        Readings = [.. Balances.SelectMany(line => ReadingsOf(line.Feed.Connection, balances).TakeLast(ReadingsShown)
            .Select(reading => new Row<BalanceReading>(reading, line.Feed))).OrderByDescending(row => row.Item.At)];
        Spending = FindSpending(costs, balances);
        Trend = FindTrend();
        List<Alert> all = [.. alerts.Concat(FindAlerts()).OrderByDescending(alert => alert.IsCritical).Concat(FindInfo())
            .Select(alert => alert with { IsNew = !seen.Contains(alert.Key) })];
        Alerts = all.FindAll(alert => !alert.IsInfo && !dismissed.Contains(alert.Key));
        Info = all.FindAll(alert => alert.IsInfo && !dismissed.Contains(alert.Key));
        DismissedResources = dismissedResources;
        var doubtful = Rows(data => data.Resources).Where(row => row.Item.Concerns.Count > 0).Select(row => row.Item.Id);
        Over =
        [
            .. dismissed.Union(seen).Except(all.Select(alert => alert.Key)).Except(FindUndecided()),
            .. dismissedResources.Select(resource => resource.Id).Except(doubtful, StringComparer.OrdinalIgnoreCase)
        ];
    }

    public List<Connection> Connections { get; }

    public List<Connection> Disconnected { get; }

    /// <summary>What there still is to connect. Each provider has one account.</summary>
    public List<Provider> Unconnected => providers.FindAll(provider => !Connections.Exists(connection => connection.Provider == provider.Id));

    /// <summary>There's nothing to show.</summary>
    public bool IsEmpty => Connections.Count == 0 && Alerts.Count == 0;

    /// <summary>Nothing was ever connected either.</summary>
    public bool IsNew => IsEmpty && Disconnected.Count == 0;

    /// <summary>What needs attention and wasn't dismissed, the most critical first.</summary>
    public List<Alert> Alerts { get; }

    /// <summary>What the user may want to know and didn't dismiss, though nothing's wrong. The newest comes first.</summary>
    public List<Alert> Info { get; }

    /// <summary>What was worth a look until the user dismissed it, and how pressing it was then.</summary>
    public List<DismissedResource> DismissedResources { get; }

    /// <summary>The keys of what the user saw or dismissed and has gone away since. If it comes back, that's new.</summary>
    public List<string> Over { get; }

    /// <summary>The titles of the cards the user closed.</summary>
    public HashSet<string> Closed { get; init; } = [];

    public List<Row<AppRelease>> Apps { get; }

    /// <summary>What changed in the stores, the newest first.</summary>
    public List<ReleaseChange> Releases { get; }

    public List<Row<SiteCheck>> Sites { get; }

    public List<Row<Repo>> Repos { get; }

    /// <summary>Null when that isn't known.</summary>
    public Row<BuildMinutes> Minutes { get; }

    /// <summary>What expires, soonest first.</summary>
    public List<RenewalLine> Renewals { get; }

    public List<BalanceLine> Balances { get; }

    /// <summary>Each time a balance changed, the newest first.</summary>
    public List<Row<BalanceReading>> Readings { get; }

    /// <summary>The first day of each month that charges are shown for, the oldest first and this one last.</summary>
    public List<DateOnly> Months { get; }

    /// <summary>What each account charged. Prepaid credit counts as it's used, never when it's bought.</summary>
    public List<SpendingLine> Spending { get; }

    /// <summary>What this month came to so far, or null when no account ever synced.</summary>
    public List<Money> Total => Sum(line => line.ThisMonth);

    /// <summary>The same for last month, for the accounts that know it.</summary>
    public List<Money> LastMonth => Sum(line => line.LastMonth);

    /// <summary>What the total leaves out. It's only complete when this is empty.</summary>
    public List<string> Missing => [.. Spending.Where(line => line.Missing is not null).Select(line => $"{line.Name} ({line.Missing})")];

    /// <summary>Null when nothing was charged, or in several currencies, as those can't be compared.</summary>
    public Trend Trend { get; }

    /// <summary>The same for what one account or one of its services cost, over those of the same months that it knows.</summary>
    public Trend TrendOf(SpendingLine line, Charge charge = null) => new(AddUp(charge?.Days ?? line.Days,
        Trend.Months.Select(month => month.Start).Where(month => line.Months[Months.IndexOf(month)] is not null)));

    /// <summary>What this month comes to if it goes on like it did until yesterday, or null when that can't be said.</summary>
    public Money Pace
    {
        get
        {
            var days = clock.Today.Day - 1;
            // The first days say little, and figures that stop before yesterday too little.
            if (days < 3 || Trend is null || feeds.Exists(feed => feed.Source.Section == Section.Spending && !feed.IsUnknown
                && clock.DayOf(feed.Snapshot.SucceededAt.Value) < clock.Today.AddDays(-1)))
            {
                return null;
            }
            var aDay = Trend.ThisMonth[^2].Amount / days;
            var today = Math.Max(Trend.ThisMonth[^1].Amount, aDay * (days + 1));
            return aDay > 0 ? Trend.ThisMonth[^1] with { Amount = today + aDay * (clock.MonthStart.AddMonths(1).DayNumber - clock.Today.DayNumber - 1) } : null;
        }
    }

    public Connection Find(int id) => Connections.Concat(Disconnected).FirstOrDefault(connection => connection.Id == id);

    public Provider ProviderOf(Connection connection) => providers.Find(provider => provider.Id == connection.Provider);

    /// <summary>What fills a part of the Home page. A source with a reason to be empty isn't expected to.</summary>
    public List<Feed> FeedsFor(Section section) => feeds.FindAll(feed => feed.Source.Section == section && feed.Snapshot?.Data?.Note is null);

    public IEnumerable<Feed> FeedsOf(Connection connection)
    {
        var provider = ProviderOf(connection);
        return provider.SourcesFor(connection.Settings).Select(source =>
            new Feed(connection, provider, source, connection.Snapshots.Find(snapshot => snapshot.Source == source.Id)));
    }

    /// <summary>What can need attention in an account. A warning that's turned off isn't among it.</summary>
    public List<Cause> WarningsOf(Connection connection)
    {
        var provider = ProviderOf(connection);
        var own = FeedsOf(connection).ToList();
        List<Cause> warnings = [.. own.SelectMany(WarningsOf)];
        if (connection.Budget > 0 && own.Exists(feed => feed.Source.Section == Section.Spending))
        {
            warnings.Add(new("A month went over your budget", Again.Budget));
        }
        if (provider.SignsIn || Array.Exists(provider.Fields, field => field.IsSecret))
        {
            warnings.Add(new(provider.Rejected.TrimEnd('.'), Again.Access(provider)));
        }
        warnings.Add(new("Something stopped updating", Again.Update));
        return warnings;
    }

    /// <summary>The same for what's only info.</summary>
    public List<Cause> InfoOf(Connection connection) =>
        [.. FeedsOf(connection).Where(feed => feed.Source.Section == Section.Info).SelectMany(InfoOf)];

    static IEnumerable<Cause> InfoOf(Feed feed) => feed.Provider is Apple
        ? [new("A customer reviewed one of your apps", Again.Review)]
        :
        [
            new("Someone mentioned you, assigned you or asked for your review", Again.Notice),
            new("There's news in a pull request or issue you opened", Again.Notice),
            new("Someone else opened a pull request or issue in one of your repositories", Again.Comment)
        ];

    static IEnumerable<Cause> WarningsOf(Feed feed) => feed.Source.Section switch
    {
        Section.Apps => [new("An app was rejected", Again.Rejected), new("An app is approved and waiting for you to release it", Again.Approved)],
        Section.Websites => [new("A site is down", Again.Site), .. Expiry("A site's certificate", Week)],
        Section.Renewals => Expiry(feed.Provider is Apple ? "A certificate or profile" : "A domain", Month),
        Section.GitHub => [new("A build failed", Again.Build)],
        Section.Spending when feed.Source.Id == Source.Balance => feed.Connection.LowBalance > 0 ? [new("The balance is low", Again.Balance)] : [],
        Section.Spending when feed.Snapshot?.Data?.Minutes is not null =>
        [
            new($"{NearlyUsed}% of your plan's Actions minutes are used", Again.Minutes),
            new("Your plan's Actions minutes are used up", Again.NoMinutes)
        ],
        _ => []
    };

    static IEnumerable<Cause> Expiry(string what, int days) =>
        [new($"{what} expires within {days} days", Again.Expiring), new($"{what} expired", Again.Expired)];

    // Null when none of them knows it.
    List<Money> Sum(Func<SpendingLine, List<Money>> month) =>
        Spending.TrueForAll(line => month(line) is null) ? null : Money.Total(Spending.SelectMany(line => month(line) ?? []));

    List<Row<T>> Rows<T>(Func<SourceData, List<T>> list) => [.. feeds.Where(feed => !feed.IsUnknown)
        .SelectMany(feed => list(feed.Snapshot.Data).Select(item => new Row<T>(item, feed)))];

    List<RenewalLine> FindRenewals() =>
    [
        .. Rows(data => data.Renewals).Select(row => Describe(row.Item))
            // What lapsed long ago has been replaced, or isn't missed.
            .Where(line => line.Date >= clock.Today.AddDays(-Month))
            .OrderBy(line => line.Date)
    ];

    RenewalLine Describe(Renewal renewal)
    {
        var (kind, impact, action) = renewal.Kind switch
        {
            RenewalKind.Certificate => ("Signing certificate", "New builds can't be signed with it after that.", "Open certificates"),
            RenewalKind.Profile => ("Provisioning profile", "Builds that use it can't be installed or submitted after that.", "Open profiles"),
            _ => ("Domain", $"Renew it with {renewal.Registrar ?? "your registrar"}, or its sites and email stop.", "Open registrar")
        };
        return new(renewal.Name, kind, impact, clock.DayOf(renewal.Expires), action, renewal.Url);
    }

    List<BalanceLine> FindBalances(List<DailyCost> costs, List<BalanceReading> balances) =>
        [.. feeds.Where(feed => feed.Source.Id == Source.Balance).Select(feed =>
        {
            var amount = feed.Snapshot?.Data?.Balance;
            var spent = amount is null ? [] : FindSpent(feed, costs, balances).ToList();
            return new BalanceLine(feed.Provider.Name, amount, feed, amount?.Amount < feed.Connection.LowBalance)
            {
                // Both begin with the first reading while that's more recent.
                Spent = [.. spent.Select(lately => (lately.Amount, lately.Period)).Distinct()],
                // The longer one evens out more.
                DaysLeft = amount?.Amount > 0 && spent.LastOrDefault(lately => lately.Days is not null) is { Amount.Amount: > 0 } known
                    ? (int)Math.Min(amount.Amount / known.Amount.Amount * known.Days.Value, int.MaxValue)
                    : null
            };
        })];

    // What was spent in the last 7 and 30 days: the charges where the provider reports them, and otherwise what the balance
    // fell by. Without a number of days, it's from less than that.
    IEnumerable<(Money Amount, string Period, int? Days)> FindSpent(Feed balance, List<DailyCost> costs, List<BalanceReading> balances)
    {
        var (connection, readings) = (balance.Connection, ReadingsOf(balance.Connection, balances));
        var charges = feeds.Find(feed => feed.Connection == connection && feed.Source.Id == Source.Spending);
        int[] periods = [Week, Month];
        foreach (var days in periods)
        {
            var since = clock.Today.AddDays(1 - days);
            // Nothing is known about a period that began after the last update.
            if ((charges ?? balance).Snapshot?.SucceededAt is { } updated && clock.DayOf(updated) >= since)
            {
                var amount = charges is null
                    ? Falls(readings).Where(fall => fall.Date >= since).Sum(fall => fall.Amount.Amount)
                    : costs.Where(cost => cost.ConnectionId == connection.Id && cost.Date >= since).Sum(cost => cost.Amount);
                var isWhole = charges is not null || readings[0].At <= clock.StartOf(since);
                yield return (balance.Snapshot.Data.Balance with { Amount = amount },
                    isWhole ? $"in the last {days} days" : $"since {clock.When(readings[0].At)}", isWhole ? days : null);
            }
        }
    }

    List<SpendingLine> FindSpending(List<DailyCost> costs, List<BalanceReading> balances)
    {
        var lines = new List<SpendingLine>();
        foreach (var connection in Connections)
        {
            var own = feeds.FindAll(feed => feed.Connection == connection);
            if (own.Find(feed => feed.Source.Id == Source.Spending) is { } spending)
            {
                lines.Add(Charged(spending, costs) with { Budget = connection.Budget });
            }
            else if (own.Find(feed => feed.Source.Id == Source.Balance) is { } balance)
            {
                lines.Add(Used(balance, balances) with { Budget = connection.Budget });
            }
        }
        return lines;
    }

    // What the provider says it charged.
    SpendingLine Charged(Feed feed, List<DailyCost> costs)
    {
        var (connection, name, page) = (feed.Connection, feed.Provider.Name, PageOf(feed.Connection));
        if (feed.IsUnknown)
        {
            return new(name, null, MissingFrom(feed), page);
        }
        var listing = feeds.Find(f => f.Connection == connection && f.Source.Section == Section.Resources)?.Snapshot;
        var listed = listing?.Data?.Resources.Select(resource => resource.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Azure's days are in UTC, so a month that isn't known can have its first hours here all the same.
        var own = costs.FindAll(cost => cost.ConnectionId == connection.Id && IsKnown(feed, MonthOf(cost.Date)));
        List<Charge> charges = [.. own.GroupBy(cost => (cost.Item, cost.Resource, cost.Currency), cost => (cost.Date, Amount: new Money(cost.Amount, cost.Currency)))
            .Select(group => new Charge(group.Key.Item, group.Key.Resource, ByMonth(group, group.Key.Currency))
            {
                Days = [.. group],
                // One made since the resources were listed isn't among them either. Azure's days are in UTC.
                IsDeleted = group.Key.Resource is not null && listed?.Contains(group.Key.Resource) == false
                    && group.Min(day => day.Date) < DateOnly.FromDateTime(listing.SucceededAt.Value.UtcDateTime)
            }).OrderBy(charge => charge.IsDeleted).ThenByDescending(charge => charge.Total)];
        // A month without charges has none, rather than some that come to zero.
        List<List<Money>> months = [.. Months.Select((month, index) => IsKnown(feed, month)
            ? Money.Total(charges.Select(charge => charge.Months[index]).Where(money => money.Amount != 0)) : null)];
        return new(name, months, MissingFrom(feed) ?? Since(feed), page)
        {
            Days = [.. charges.SelectMany(charge => charge.Days)],
            Charges = charges
        };
    }

    // What went out of a prepaid balance.
    SpendingLine Used(Feed feed, List<BalanceReading> balances)
    {
        var (name, page) = (feed.Provider.Name, PageOf(feed.Connection));
        if (feed.IsUnknown)
        {
            return new(name, null, MissingFrom(feed), page);
        }
        var readings = ReadingsOf(feed.Connection, balances);
        var first = readings[0].At;
        var since = Months.FirstOrDefault(month => first <= clock.StartOf(month), clock.MonthStart);
        var falls = Falls(readings).Where(fall => fall.Date >= since).ToList();
        return new(name, [.. Months.Zip(ByMonth(falls, readings[0].Currency), (month, sum) => month >= since && IsKnown(feed, month) ? new List<Money> { sum } : null)],
            MissingFrom(feed) ?? Since(feed) ?? (first <= clock.StartOf(clock.MonthStart) ? null : $"before {clock.When(first)}"), page)
        {
            Days = falls
        };
    }

    List<Money> ByMonth(IEnumerable<(DateOnly Date, Money Amount)> days, string currency)
    {
        var byMonth = days.ToLookup(day => MonthOf(day.Date), day => day.Amount.Amount);
        return [.. Months.Select(month => new Money(byMonth[month].Sum(), currency))];
    }

    // Azure's days are in UTC, so its next month can begin while it's still this one here.
    DateOnly MonthOf(DateOnly day) => Months.LastOrDefault(month => month <= day);

    static List<BalanceReading> ReadingsOf(Connection connection, List<BalanceReading> balances) =>
        [.. balances.Where(reading => reading.ConnectionId == connection.Id).OrderBy(reading => reading.At)];

    // What went out of a balance when. When it rises, credit was bought, and that isn't spending yet.
    IEnumerable<(DateOnly Date, Money Amount)> Falls(List<BalanceReading> readings) => readings.Zip(readings.Skip(1), (before, after) =>
        (clock.DayOf(after.At), new Money(Math.Max(0, before.Amount - after.Amount), after.Currency)));

    Trend FindTrend()
    {
        var days = Spending.SelectMany(line => line.Days).Where(day => day.Amount.Amount != 0).ToList();
        if (days.DistinctBy(day => day.Amount.Currency).Count() != 1)
        {
            return null;
        }
        // One that nobody knows isn't one that cost nothing.
        var known = Months.Where((_, index) => Sum(line => line.Months?[index]) is not null);
        var trend = new Trend([.. AddUp(days, known).SkipWhile(month => month.Start < clock.LastMonthStart && month.Total.Amount <= 0)]);
        // There can be nothing but a refund.
        return trend.Months.Exists(month => month.Days.Exists(money => money.Amount > 0)) ? trend : null;
    }

    List<MonthByDay> AddUp(List<(DateOnly Date, Money Amount)> days, IEnumerable<DateOnly> months)
    {
        // Azure's days are in UTC, so its next one can begin while it's still today here.
        var byDay = days.ToLookup(day => day.Date > clock.Today ? clock.Today : day.Date, day => day.Amount.Amount);
        return [.. months.Select(month =>
        {
            var sum = days[0].Amount with { Amount = 0 };
            var last = month == clock.MonthStart ? clock.Today.Day : DateTime.DaysInMonth(month.Year, month.Month);
            return new MonthByDay(month, [.. Enumerable.Range(0, last).Select(day => sum = sum with { Amount = sum.Amount + byDay[month.AddDays(day)].Sum() })]);
        })];
    }

    static string PageOf(Connection connection) => $"/connections/{connection.Id}";

    // Why this month leaves it out, or null when it's been checked since the month began.
    string MissingFrom(Feed feed) => feed.IsUnknown ? "never synced"
        : clock.DayOf(feed.Snapshot.SucceededAt.Value) >= clock.MonthStart ? null
        : $"last updated {clock.When(feed.Snapshot.SucceededAt.Value)}";

    // Nothing is known about a past month that began after the last update. This one starts out without charges, and is checked
    // as soon as it begins.
    bool IsKnown(Feed feed, DateOnly month) => month == clock.MonthStart || clock.DayOf(feed.Snapshot.SucceededAt.Value) >= month;

    string Since(Feed feed) => feed.IsStale ? $"since {clock.When(feed.Snapshot.SucceededAt.Value)}" : null;

    // When something shows again once it's dismissed. The button and the account's page both say it.
    static class Again
    {
        public const string Notice = "the next time something happens there";
        public const string Comment = "the next time someone else comments on it";
        public const string Review = "if the customer changes it";
        public const string Build = "the next time it fails";
        public const string Minutes = "when they're used up, or when next month's run low";
        public const string NoMinutes = "when next month's run low";
        public const string Balance = "when it runs low after a top-up";
        public const string Budget = "the next time you go over, such as next month";
        public const string Site = "the next time it goes down";
        public const string Expiring = "once it has expired";
        public const string Expired = "the next time it's about to expire";
        public const string Rejected = "the next time it's rejected";
        public const string Approved = "the next time a version is waiting for you";
        public const string Update = "the next time it stops updating";

        public static string Access(Provider provider) => provider.SignsIn ? "the next time you have to sign in" : Rejected;
    }

    List<Alert> FindAlerts()
    {
        var alerts = new List<Alert>();
        if (feeds.Exists(feed => feed.Snapshot?.Problem == Problem.Offline))
        {
            alerts.Add(new(false, "This PC is offline.", "Showing what was last saved. Checks carry on once it's back.", "Retry now", null)
            {
                Again = "the next time this PC is offline",
                Retry = IsFailing
            });
        }
        alerts.AddRange(Connections.SelectMany(ConnectionAlerts));
        alerts.AddRange(Sites.SelectMany(SiteAlerts));
        alerts.AddRange(Apps.SelectMany(AppAlerts));
        alerts.AddRange(Repos.SelectMany(BuildAlerts));
        alerts.AddRange(MinuteAlerts());
        alerts.AddRange(Balances.Where(line => line.IsLow).Select(line => new Alert(false, $"{line.Name} has {line.Amount} left.",
            $"That's under your {new Money(line.Feed.Connection.LowBalance, line.Amount.Currency)} warning. Its requests stop when it runs out.",
            "Add funds", line.Feed.Provider.TopUpUrl) { Key = $"{line.Name} low balance", Again = Again.Balance }));
        alerts.AddRange(Spending.SelectMany(BudgetAlerts));
        alerts.AddRange(Renewals.SelectMany(RenewalAlerts));
        return alerts;
    }

    IEnumerable<Alert> FindInfo() => Rows(data => data.Notices).Select(row => (row.Item.At, Alert: Describe(row)))
        .Concat(Rows(data => data.Reviews).Where(row => clock.DayOf(row.Item.At) >= clock.Today.AddDays(-Month)).Select(row => (row.Item.At, Alert: Describe(row))))
        .OrderByDescending(info => info.At).Select(info => info.Alert);

    Alert Describe(Row<Notice> row) =>
        new(false, row.Item.Title, $"{row.Item.Detail} Last activity {clock.When(row.Item.At)}.", row.Item.Action, row.Item.Url)
        {
            Info = $"{row.Feed.Provider.Name} notification",
            // Whatever happens there next is new.
            Key = $"{row.Feed.Provider.Name} {row.Item.Id} {row.Item.At:O}",
            Again = row.Item.IsByOthers ? Again.Comment : Again.Notice
        };

    Alert Describe(Row<Review> row)
    {
        var review = row.Item;
        // A title can be all they wrote.
        var text = string.IsNullOrEmpty(review.Text) ? "." : $": “{review.Text}”";
        return new(false, $"{AppRelease.Short(review.App)} got a {review.Stars}-star review: {review.Title}",
            $"From {review.By}, {clock.When(review.At)}{text} This goes away when you reply, or after {Month} days.", "Open reviews", review.Url)
        {
            Info = "App Store review",
            // One that the customer changed is new again. Keys are kept one to a line.
            Key = $"{row.Feed.Provider.Name} {review.Id} {review.Stars} {review.Title} {review.Text}".ReplaceLineEndings(" "),
            Again = Again.Review
        };
    }

    // The keys of alerts that aren't there now, but may be again without anything having changed: a source can fail for
    // another reason for a while, as when this PC is offline. What's about the whole account is only in doubt while one of
    // its sources can't be reached. Otherwise one that never works would keep the next outage from being new.
    IEnumerable<string> FindUndecided() =>
    [
        .. feeds.Where(feed => feed.HasProblem).Select(KeyOf),
        .. feeds.Where(feed => feed.Snapshot?.Problem is Problem.Temporary or Problem.Offline)
            .SelectMany(feed => (string[])[feed.Provider.Rejected, OutageOf(feed.Provider)])
    ];

    static string KeyOf(Feed feed) => $"{feed.Provider.Name} {feed.Source.Name}";

    static string OutageOf(Provider provider) => $"{provider.Name} is temporarily unavailable.";

    // One alert for each cause, however many sources it stops.
    IEnumerable<Alert> ConnectionAlerts(Connection connection)
    {
        var provider = ProviderOf(connection);
        var page = PageOf(connection);
        var all = feeds.FindAll(feed => feed.Connection == connection);
        var failing = all.FindAll(feed => feed.HasProblem);
        if (failing.Exists(feed => feed.Snapshot.Problem == Problem.SignIn))
        {
            var detail = all.Max(feed => feed.Snapshot?.SucceededAt) is { } last
                ? $"{Names(all)} stopped updating after {clock.When(last)}."
                : $"{Names(all)} {Have(all)} never synced.";
            yield return new(true, provider.Rejected, $"{provider.Name}: {detail}", provider.Replace, $"{page}/reconnect")
            {
                Again = Again.Access(provider)
            };
            yield break;
        }

        var working = all.FindAll(feed => !feed.HasProblem && !feed.IsUnknown);
        var rest = working.Count == 0 ? "" : $"{Names(working)} {(working.Count > 1 ? "are" : working[0].Source.Are)} current. ";
        // One that never synced has nothing to show in the meantime, so it's worth a look whatever the reason.
        foreach (var feed in failing.Where(feed => feed.Snapshot.Problem is Problem.Permission or Problem.Consent or Problem.Setup
            || (feed.IsUnknown && feed.Snapshot.Problem == Problem.Temporary)))
        {
            var key = KeyOf(feed);
            if (feed.Snapshot.Problem == Problem.Consent)
            {
                yield return new(false, feed.Snapshot.Error, $"{rest}You get a code to enter on {provider.Name}'s page, just once.",
                    $"Allow it on {provider.Name}", $"{page}/reconnect") { Key = key, Again = Again.Update };
                continue;
            }
            var title = feed.IsUnknown
                ? $"{provider.Name} {feed.Source.Name} {Have([feed])} never synced."
                : $"{provider.Name} {feed.Source.Name} last updated {clock.When(feed.Snapshot.SucceededAt.Value)}.";
            var (detail, action) = feed.Snapshot.Problem == Problem.Permission
                ? ($"{rest}Your account needs {feed.Source.Needs}.", "Check permissions")
                : (rest + feed.Snapshot.Error, "Check connection");
            yield return new(false, title, detail, action, page) { Key = key, Again = Again.Update };
        }

        // A first failure is retried within a minute, so only one that lasts is worth mentioning.
        var unavailable = failing.FindAll(feed => feed.IsStale && feed.Snapshot is { Problem: Problem.Temporary, Failures: > 1 });
        if (unavailable.Count > 0)
        {
            yield return new(false, OutageOf(provider),
                $"{rest}Showing the last known {Join(unavailable)} from {clock.When(unavailable.Min(feed => feed.Snapshot.SucceededAt.Value))}.",
                "Retry now", null)
            {
                Again = Again.Update,
                Retry = (candidate, source) => candidate.Id == connection.Id && IsFailing(candidate, source)
            };
        }
    }

    static bool IsFailing(Connection connection, Source source) =>
        connection.Snapshots.Exists(snapshot => snapshot.Source == source.Id && snapshot.Problem is not (Problem.None or Problem.SignIn));

    static string Join(List<Feed> list) => list.Count == 1
        ? list[0].Source.Name
        : $"{string.Join(", ", list.SkipLast(1).Select(feed => feed.Source.Name))} and {list[^1].Source.Name}";

    static string Names(List<Feed> list) => char.ToUpperInvariant(Join(list)[0]) + Join(list)[1..];

    static string Have(List<Feed> list) => list.Count > 1 || list[0].Source.Are == "are" ? "have" : "has";

    IEnumerable<Alert> SiteAlerts(Row<SiteCheck> row)
    {
        var (site, host) = (row.Item, new Uri(row.Item.Url).Host);
        if (site.CertificateExpires is { } expires && clock.DayOf(expires) <= clock.Today.AddDays(Week))
        {
            var isOver = clock.DayOf(expires) < clock.Today;
            var verb = isOver ? "expired" : "expires";
            yield return new(true, $"The certificate for {host} {verb} {clock.Until(clock.DayOf(expires))}.",
                $"Browsers {(isOver ? "" : "will ")}warn visitors away until it's renewed.", "Open site", site.Url)
            {
                Key = $"{host} certificate {verb}",
                Again = isOver ? Again.Expired : Again.Expiring
            };
            if (isOver)
            {
                // That's also why it's down.
                yield break;
            }
        }
        if (!site.IsUp)
        {
            yield return new(true, $"{host} is down.", $"Visitors get {site.Problem}.", "Open site", site.Url) { Again = Again.Site };
        }
    }

    static IEnumerable<Alert> AppAlerts(Row<AppRelease> row)
    {
        var app = row.Item;
        var detail = $"{app.Store}. {(app.Live is null ? "Nothing is live yet." : $"Version {app.Live} is still live.")}";
        var action = $"Open {(row.Feed.Provider is Apple ? "App Store Connect" : "Play Console")}";
        if (app.State == ReleaseState.Rejected)
        {
            yield return new(true, $"{app.Name} {app.Next} was rejected.", detail, action, app.Url) { Again = Again.Rejected };
        }
        if (app.State == ReleaseState.Approved)
        {
            yield return new(false, $"{app.Name} {app.Next} is approved and waiting for you to release it.", detail, action, app.Url)
            {
                Again = Again.Approved
            };
        }
    }

    // An older failure has been seen, or is in a repository nobody builds anymore.
    IEnumerable<Alert> BuildAlerts(Row<Repo> row) => row.Item.Builds
        .Where(build => build.Result == BuildResult.Failed && clock.DayOf(build.At.Value) >= clock.Today.AddDays(-Week))
        .Select(build => new Alert(false, $"{build.Workflow} failed in {row.Item.Name}.",
            $"{(build.Branch is null ? "Its latest run" : $"Its latest run on {build.Branch}")} was {clock.When(build.At.Value)}. "
                + "This goes away when it passes, or after a week.", "Open build", build.Url)
        {
            // Each failure is a new one, also when it's the same build that ran again.
            Key = $"{build.Url} {build.At:O}",
            Again = Again.Build,
            Build = new(build, row.Feed)
        });

    IEnumerable<Alert> MinuteAlerts()
    {
        if (Minutes is not { Item: var minutes })
        {
            yield break;
        }
        var next = clock.Until(clock.MonthStart.AddMonths(1));
        if (minutes.Percent >= 100)
        {
            yield return new(true, "Your GitHub plan's Actions minutes are used up.",
                $"Builds in private repositories stop or cost extra. You get new minutes {next}.", "Open billing", minutes.Url)
            {
                Again = Again.NoMinutes
            };
        }
        else if (minutes.Percent >= NearlyUsed)
        {
            yield return new(false, $"You've used {minutes.Percent}% of your GitHub plan's Actions minutes.",
                $"Once they're used up, builds in private repositories stop or cost extra. You get new ones {next}.", "Open billing", minutes.Url)
            {
                Key = "GitHub Actions minutes",
                Again = Again.Minutes
            };
        }
    }

    static IEnumerable<Alert> BudgetAlerts(SpendingLine line) =>
        (line.ThisMonth ?? []).Where(spent => line.Budget > 0 && spent.Amount > line.Budget).Select(spent => new Alert(false, $"{line.Name} has cost {spent} this month.",
            $"That's over your {spent with { Amount = line.Budget }} budget.", "Change budget", line.Url)
        {
            Key = $"{line.Name} budget",
            Again = Again.Budget
        });

    IEnumerable<Alert> RenewalAlerts(RenewalLine line)
    {
        if (line.Date >= clock.Today.AddDays(-Week) && line.Date <= clock.Today.AddDays(Month))
        {
            var isOver = line.Date < clock.Today;
            var verb = isOver ? "expired" : "expires";
            yield return new(isOver, $"{line.Name} {verb} {clock.Until(line.Date)}.", line.Impact, line.Action, line.Url)
            {
                Key = $"{line.Name} {verb} {line.Date:O}",
                Again = isOver ? Again.Expired : Again.Expiring
            };
        }
    }
}
