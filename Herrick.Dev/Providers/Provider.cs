using Herrick.Dev.Data;

namespace Herrick.Dev.Providers;

/// <summary>
/// A service the user can connect. It only reads, unless the user runs a build again. What it can show, the access that
/// takes and how to set it up are all described here, so the pages need nothing of their own for a new provider.
/// </summary>
public abstract class Provider
{
    public abstract string Id { get; }

    public abstract string Name { get; }

    /// <summary>What connecting it adds to the dashboard.</summary>
    public abstract string Shows { get; }

    /// <summary>What to do before connecting, in order.</summary>
    public abstract Step[] Steps { get; }

    /// <summary>What it does with the account besides reading.</summary>
    public virtual string Changes => "Herrick.Dev only reads.";

    /// <summary>What the provider charges for being asked.</summary>
    public abstract string Charges { get; }

    public abstract Field[] Fields { get; }

    /// <summary>The provider's own command-line tool, where that keeps the user signed in and there's no key to give.</summary>
    public virtual Tool Tool => null;

    public bool SignsIn => Tool is not null;

    public abstract Source[] Sources { get; }

    /// <summary>The page where the user manages the account.</summary>
    public abstract string ManageUrl { get; }

    /// <summary>The page where the user adds to a prepaid balance.</summary>
    public virtual string TopUpUrl => ManageUrl;

    /// <summary>What there is to pick from, such as "repositories", or null when there's nothing to pick.</summary>
    public virtual string Choices => null;

    /// <summary>What to say when there are none of those.</summary>
    public virtual string NoChoices => $"There are no {Choices} yet.";

    /// <summary>What to tell the user when the saved credential no longer works.</summary>
    public virtual string Rejected => $"{Name} rejected the saved key.";

    /// <summary>The button that puts that right.</summary>
    public virtual string Replace => "Replace key";

    /// <summary>Has the tool sign the user in, and waits until they're done in the browser.</summary>
    /// <param name="connection">The connection to repair, or null to add one.</param>
    /// <param name="show">Takes the code to enter there, from a provider that wants one.</param>
    public virtual Task SignIn(Connection connection, Action<SignInCode> show, CancellationToken ct) => Task.CompletedTask;

    /// <summary>Runs a failed build again.</summary>
    public virtual Task RunAgain(Build build, Access access, CancellationToken ct) => Task.CompletedTask;

    /// <summary>The address a key acts as, where the user has to give that access. Null when the key is all it takes.</summary>
    public virtual string Address(Access access) => null;

    /// <summary>Confirms whose credential it is, and lists what it can track.</summary>
    public abstract Task<Account> Verify(Access access, CancellationToken ct);

    /// <summary>The sources in use with these settings. One that builds on an optional setting is off without it.</summary>
    public IEnumerable<Source> SourcesFor(Dictionary<string, string> settings) => Sources.Where(source =>
        source.Setting is null || !string.IsNullOrWhiteSpace(settings.GetValueOrDefault(source.Setting)));
}

/// <summary>Something to do before connecting.</summary>
/// <param name="Link">What to call the page to do it on, if there is one.</param>
/// <param name="Part">What it's for, when it can be skipped otherwise.</param>
public sealed record Step(string Text, string Link = null, string Url = null, string Part = null);

/// <summary>The part of the Home page a source feeds.</summary>
public enum Section
{
    Apps,
    Websites,
    Spending,
    GitHub,
    Renewals,
    Resources,
    Info
}

/// <summary>One kind of data an account has. Each syncs on its own, so one that fails leaves the others alone.</summary>
/// <param name="Name">What it's called in a sentence, such as "spending".</param>
/// <param name="Needs">The access it takes, to complete "Your account needs".</param>
public sealed record Source(string Id, string Name, Section Section, TimeSpan Every, string Needs,
    Func<Access, CancellationToken, Task<SourceData>> Fetch)
{
    /// <summary>The ID of any source that reports daily charges.</summary>
    public const string Spending = "spending";

    /// <summary>The ID of any source that reports a prepaid balance.</summary>
    public const string Balance = "balance";

    /// <summary>The optional setting this source can't do without.</summary>
    public string Setting { get; init; }

    public string Are => Name.EndsWith('s') ? "are" : "is";
}

/// <summary>Something the user gives to connect.</summary>
/// <param name="Key">Its name in the settings file.</param>
public sealed record Field(string Key, string Label, string Help = null)
{
    /// <summary>Never shown, and taken out of messages.</summary>
    public bool IsSecret { get; init; }

    /// <summary>The type of file it comes in, such as ".p8", when the provider hands it out as a file.</summary>
    public string File { get; init; }

    /// <summary>One value on each line.</summary>
    public bool IsList { get; init; }

    public bool IsOptional { get; init; }

    /// <summary>Can change while the key stays the same.</summary>
    public bool IsSetting => !IsSecret && (IsList || IsOptional);
}

/// <summary>What to enter at an address to sign in.</summary>
public sealed record SignInCode(string Code, string Url);

/// <summary>A subscription, app or repository the user can choose to track.</summary>
public sealed record Choice(string Id, string Name);

public sealed record Account(string Id, string Name, List<Choice> Choices);

/// <summary>What a provider needs to answer for one account. It lives only as long as one check or sync.</summary>
public sealed class Access
{
    public Dictionary<string, string> Settings { get; init; } = [];

    public Dictionary<string, string> Secrets { get; init; } = [];

    public List<string> Tracked { get; set; } = [];

    /// <summary>The short-lived token for this sync, once a provider has asked for one.</summary>
    public string Token { get; set; }

    /// <summary>Takes a provider's fields as the user filled them in. Only the optional ones may be blank.</summary>
    public static Access From(Provider provider, Dictionary<string, string> values)
    {
        var filled = provider.Fields.ToLookup(field => !string.IsNullOrWhiteSpace(values.GetValueOrDefault(field.Key)));
        var missing = filled[false].Where(field => !field.IsOptional).Select(field => field.Key).ToList();
        if (missing.Count > 0)
        {
            throw new ProviderException(Problem.Setup, $"It also needs {string.Join(" and ", missing)}.");
        }
        return new()
        {
            Settings = filled[true].Where(field => !field.IsSecret).ToDictionary(field => field.Key, field => values[field.Key].Trim()),
            Secrets = filled[true].Where(field => field.IsSecret).ToDictionary(field => field.Key, field => values[field.Key].Trim())
        };
    }

    public bool Tracks(string id) => Tracked.Count == 0 || Tracked.Contains(id);

    /// <summary>The values of a setting that holds a list.</summary>
    public string[] Lines(string setting) => Settings.GetValueOrDefault(setting, "")
        .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>Takes any credential out of a message before it's shown, saved or logged.</summary>
    public string Redact(string message) => Secrets.Values.Append(Token).Where(secret => !string.IsNullOrEmpty(secret))
        .Aggregate(message, (text, secret) => text.Replace(secret, "[redacted]"));
}
