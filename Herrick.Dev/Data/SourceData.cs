using System.Text.Json.Serialization;

namespace Herrick.Dev.Data;

/// <summary>
/// What one source reported. Each provider fills in the lists it has, and the dashboard shows them without knowing whose
/// they are.
/// </summary>
public sealed record SourceData
{
    public List<AppRelease> Apps { get; init; } = [];

    public List<SiteCheck> Sites { get; init; } = [];

    public List<Repo> Repos { get; init; } = [];

    public List<Resource> Resources { get; init; } = [];

    public List<Renewal> Renewals { get; init; } = [];

    /// <summary>What's left of prepaid credit.</summary>
    public Money Balance { get; init; }

    public BuildMinutes Minutes { get; init; }

    /// <summary>What the user may want to know, though nothing's wrong.</summary>
    public List<Notice> Notices { get; init; } = [];

    /// <summary>What customers wrote about the apps and nobody has replied to yet.</summary>
    public List<Review> Reviews { get; init; } = [];

    /// <summary>Why there's nothing to show, when the user may have left it that way on purpose.</summary>
    public string Note { get; init; }

    /// <summary>Daily charges. They're saved in a table of their own, so the snapshot leaves them out.</summary>
    [JsonIgnore]
    public List<Cost> Costs { get; init; } = [];

    /// <summary>The first day <see cref="Costs"/> covers. Saved costs from then on are replaced, as providers revise them.</summary>
    [JsonIgnore]
    public DateOnly CostsSince { get; init; }
}

public enum ReleaseState
{
    None,
    Draft,
    Testing,
    WaitingForReview,
    InReview,
    Rejected,
    /// <summary>Approved, and waiting for the developer to release it.</summary>
    Approved,
    /// <summary>Approved, and on its way without the developer.</summary>
    Processing,
    RollingOut,
    Live,
    Removed
}

/// <summary>An app in one store: the version people can get, and the one on its way, if any.</summary>
/// <param name="State">Where the next version is, or the live one when there's no next.</param>
/// <param name="Detail">What the state alone doesn't say, such as "day 3 of 7".</param>
/// <param name="Url">Where its developer manages it.</param>
/// <param name="Icon">Its address, or null when the store doesn't give one.</param>
/// <param name="Logo">The icon without its background, or null when it needs that.</param>
/// <param name="Listing">Its page in the store, or null while nobody can get it there.</param>
public sealed record AppRelease(string Id, string Name, string Store, string Live, string Next, ReleaseState State,
    string Detail, string Url, string Icon = null, string Logo = null, string Listing = null)
{
    /// <summary>Nobody can get it yet, and nothing is on its way.</summary>
    [JsonIgnore]
    public bool IsDraft => Live is null && State is ReleaseState.None or ReleaseState.Draft;

    /// <summary>Names in the stores often go on, as in "Tides - Surf Forecast".</summary>
    public static string Short(string name) => name.Split(" - ")[0];
}

/// <param name="Problem">Why visitors can't use the site, or null when it's up.</param>
/// <param name="CertificateExpires">Null for a site without HTTPS, or one that didn't get as far as a certificate.</param>
public sealed record SiteCheck(string Url, string Problem, DateTimeOffset? CertificateExpires)
{
    [JsonIgnore]
    public bool IsUp => Problem is null;
}

public enum BuildResult
{
    Passed,
    Failed,
    Running,
    /// <summary>It ended some other way, such as cancelled or skipped.</summary>
    Other,
    /// <summary>The repository can be seen, but not its builds.</summary>
    Unknown
}

public sealed record Repo(string Name, string Url, DateTimeOffset? PushedAt)
{
    /// <summary>The latest one of each workflow that has run, the newest first.</summary>
    public List<Build> Builds { get; init; } = [];
}

/// <param name="Conclusion">GitHub's own word for how it ended.</param>
/// <param name="Branch">Null when it's gone.</param>
public sealed record Build(BuildResult Result, string Conclusion = null, string Workflow = null, string Branch = null,
    DateTimeOffset? At = null, string Url = null);

/// <summary>When a concern about a resource matters, the most pressing last.</summary>
public enum Urgency
{
    Later = -1,
    /// <summary>For as long as the resource costs something.</summary>
    IfItCosts,
    Now
}

/// <summary>The minutes of builds a plan includes each month, and how many of this month's are used.</summary>
/// <param name="Url">Where to see and change what happens after that.</param>
public sealed record BuildMinutes(int Used, int Included, string Url)
{
    /// <summary>What used them, the most first.</summary>
    public List<RunnerMinutes> Runners { get; init; } = [];

    [JsonIgnore]
    public int Percent => 100 * Used / Included;
}

/// <summary>How many of those minutes one repository's builds used on one kind of runner.</summary>
/// <param name="Repo">Null when GitHub doesn't say which.</param>
/// <param name="Runner">GitHub's own word for it, such as "Windows".</param>
/// <param name="Url">The page with those builds.</param>
public sealed record RunnerMinutes(string Repo, string Runner, int Used, string Url);

/// <summary>Something that's going on elsewhere, such as an issue that somebody mentioned the user in.</summary>
/// <param name="Id">Stays the same whatever happens there next.</param>
/// <param name="Detail">What the user has to do with it, in a sentence.</param>
/// <param name="At">When something last happened there.</param>
/// <param name="Action">What's at the address, to put on a button.</param>
/// <param name="IsByOthers">Someone else opened it in the user's own repository, where only what other people write is new.</param>
public sealed record Notice(string Id, string Title, string Detail, DateTimeOffset At, string Action, string Url, bool IsByOthers = false);

/// <summary>What a customer wrote about an app in its store.</summary>
/// <param name="Id">Stays the same when they change it.</param>
/// <param name="By">The name they go by there.</param>
/// <param name="Url">Where to reply to it.</param>
public sealed record Review(string Id, string App, int Stars, string Title, string Text, string By, DateTimeOffset At, string Url);

/// <summary>Something running in a cloud account.</summary>
public sealed record Resource(string Name, string Type, string Group, string Location, string Url)
{
    /// <summary>The provider's own ID, which <see cref="Cost.Resource"/> refers to.</summary>
    public string Id { get; init; }

    /// <summary>Null when the provider doesn't keep track of it.</summary>
    public Usage Usage { get; init; }

    /// <summary>What speaks for taking a look at it, such as that nobody uses it.</summary>
    public List<string> Concerns { get; init; } = [];

    /// <summary>Of the most pressing one.</summary>
    public Urgency Urgency { get; init; }

    /// <summary>Its type as it's shown, such as "Web/sites" for Microsoft.Web/sites.</summary>
    [JsonIgnore]
    public string Kind => Type[(Type.IndexOf('.') + 1)..];

    /// <summary>Whether every word of the text is in its name, group or type.</summary>
    public bool Has(string text) => text.Split(' ', StringSplitOptions.RemoveEmptyEntries)
        .All(word => $"{Name} {Group} {Kind}".Contains(word, StringComparison.OrdinalIgnoreCase));
}

/// <param name="Last">The last day it was used, or null when that's longer ago than the provider remembers.</param>
/// <param name="Count">How often in the last 30 days.</param>
/// <param name="Of">What's counted, such as "requests".</param>
public sealed record Usage(DateOnly? Last, long Count, string Of);

public enum RenewalKind
{
    Certificate,
    Profile,
    Domain
}

/// <param name="Url">Where to renew it, when that's known.</param>
/// <param name="Registrar">Who a domain is registered with.</param>
public sealed record Renewal(string Name, RenewalKind Kind, DateTimeOffset Expires, string Url, string Registrar = null);

/// <param name="Resource">The ID of what it's for, or null when that isn't a <see cref="Data.Resource"/>.</param>
public sealed record Cost(DateOnly Date, string Item, decimal Amount, string Currency, string Resource = null)
{
    /// <summary>How many months before this one the dashboard shows.</summary>
    public const int PastMonths = 4;

    /// <summary>"shop (Azure App Service)", from a path that ends in shop. What isn't for anything in particular has no path.</summary>
    public static string For(string path, string service) =>
        string.IsNullOrEmpty(path) ? service : $"{path.Split('/')[^1]} ({service})";
}

public sealed record Money(decimal Amount, string Currency)
{
    /// <summary>One sum for each currency, as they can't be added together.</summary>
    public static List<Money> Total(IEnumerable<Money> amounts) =>
        [.. amounts.GroupBy(money => money.Currency).Select(group => new Money(group.Sum(money => money.Amount), group.Key))];

    /// <summary>"$63" for an estimate of $62.66. Small amounts keep their cents.</summary>
    public string Roughly => Math.Abs(Amount) >= 10 || decimal.IsInteger(Amount) ? Write("N0") : ToString();

    // A fraction of a cent isn't nothing.
    public override string ToString() => Amount is > 0 and < 0.005m ? $"<{Symbol}0.01" : Write("N2");

    string Symbol => Currency switch
    {
        "USD" => "$",
        "EUR" => "€",
        "GBP" => "£",
        _ => $"{Currency} "
    };

    string Write(string format) => $"{(Amount < 0 ? "-" : "")}{Symbol}{Math.Abs(Amount).ToString(format)}";
}
