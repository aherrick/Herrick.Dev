using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Herrick.Dev.Data;

namespace Herrick.Dev.Providers;

/// <summary>Azure resources, how they're used and what they cost, read with the Azure CLI's sign-in.</summary>
public sealed class Azure(Api api, Cli cli, TimeProvider time) : Provider
{
    const string Management = "https://management.azure.com";
    const string Quietly = "--output json --only-show-errors";
    const string Site = "Microsoft.Web/sites";

    // The most Azure gives at once of what it counts, in days. It keeps three times that.
    const int Month = 30;

    // What tells that something is used, as Azure has no date for that. Of several, a resource has only one.
    static readonly Dictionary<string, (string Of, string[] Metrics)> Activity = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Microsoft.App/containerApps"] = ("requests", ["Requests"]),
        ["Microsoft.CognitiveServices/accounts"] = ("calls", ["TotalCalls"]),
        ["Microsoft.Communication/CommunicationServices"] = ("messages", ["APIRequestSMS"]),
        ["Microsoft.ContainerRegistry/registries"] = ("pulls or pushes", ["TotalPullCount,TotalPushCount"]),
        ["Microsoft.EventGrid/systemTopics"] = ("events", ["PublishSuccessCount"]),
        ["Microsoft.Insights/components"] = ("records", ["requests/count,dependencies/count,exceptions/count,traces/count,pageViews/count"]),
        ["Microsoft.Sql/servers/databases"] = ("connections", ["connection_successful"]),
        ["Microsoft.Storage/storageAccounts"] = ("transactions", ["Transactions"]),
        [Site] = ("requests", ["Requests", "OnDemandFunctionExecutionCount"]),
        ["Microsoft.Web/staticSites"] = ("visits", ["SiteHits"])
    };

    public override string Id => "azure";

    public override string Name => "Azure";

    public override string Shows => "Everything that's running, when it was last used, and month-to-date spending by resource";

    public override Step[] Steps =>
    [
        new("Install the Azure CLI, Microsoft's free command-line tool for Azure, unless you have it already.",
            "Get the Azure CLI", "https://learn.microsoft.com/cli/azure/install-azure-cli-windows"),
        new("If it isn't signed in on this PC yet, continuing opens Microsoft's sign-in page."),
        new("If you own your subscriptions, you have both roles already.")
    ];

    public override string Charges => "Free.";

    public override Tool Tool { get; } = new("Azure CLI", "az.cmd", @"%ProgramFiles%\Microsoft SDKs\Azure\CLI2\wbin", "az login");

    public override Field[] Fields => [];

    public override Source[] Sources =>
    [
        new("resources", "resources", Section.Resources, TimeSpan.FromDays(1), "the Reader role on each subscription", Resources),
        // Microsoft asks for cost reports at most once a day, and the figures lag by hours anyway.
        new(Source.Spending, "spending", Section.Spending, TimeSpan.FromDays(1), "the Cost Management Reader role on each subscription", Spending)
    ];

    public override string ManageUrl => "https://portal.azure.com";

    public override string Choices => "subscriptions";

    public override string Rejected => "Microsoft needs you to sign in again.";

    public override string Replace => "Reconnect Azure";

    // The Azure CLI opens Microsoft's page itself, and there's no code to show.
    public override Task SignIn(Connection connection, Action<SignInCode> show, CancellationToken ct) =>
        cli.SignIn(Tool, $"login{(connection is null ? "" : $" --tenant {connection.Settings["TenantId"]}")} {Quietly}", null, ct);

    public override async Task<Account> Verify(Access access, CancellationToken ct)
    {
        var current = await Ask("account show", ct);
        var user = (string)current["user"]["name"];
        // It stays with the directory it was connected in, whichever one the user works in later.
        access.Settings.TryAdd("TenantId", (string)current["tenantId"]);
        var subscriptions = await Subscriptions(access, ct);
        if (subscriptions.Count == 0)
        {
            throw new ProviderException(Problem.Setup, $"{user} can't see any subscriptions in that directory.");
        }
        return new($"{access.Settings["TenantId"]}/{user}", user, subscriptions);
    }

    async Task<SourceData> Resources(Access access, CancellationToken ct)
    {
        var resources = new List<Resource>();
        foreach (var subscription in await Tracked(access, ct))
        {
            var path = $"/subscriptions/{subscription.Id}";
            var found = await List($"{path}/resources?api-version=2021-04-01&$expand=createdTime", access, ct).ToListAsync(ct);
            var concerns = await Concerns(path, found, access, ct);
            // Azure tells the use of only one at a time, so a few are asked about at once.
            foreach (var some in found.Chunk(20))
            {
                resources.AddRange(await Task.WhenAll(some.Select(resource => Describe(resource, concerns, access, ct))));
            }
        }
        return new() { Resources = resources };
    }

    async Task<Resource> Describe(JsonNode resource, ILookup<string, (string Why, Urgency Urgency)> concerns, Access access, CancellationToken ct)
    {
        var (id, type) = ((string)resource["id"], (string)resource["type"]);
        var (usage, usualDay) = Activity.TryGetValue(type, out var activity) ? await Use(id, activity, access, ct) : default;
        var own = concerns[id].ToList();
        // What was only just made may still be waiting for its first use.
        var isNew = (DateTimeOffset?)resource["createdTime"] > time.GetUtcNow().AddDays(-Month);
        if (usage is { Count: 0 } && !isNew)
        {
            own.Add((usage.Last is { } last ? $"No {usage.Of} since {last:MMM d}." : $"No {usage.Of} in three months.", Urgency.IfItCosts));
        }
        // Azure asks an app that's kept awake for a page every five minutes, which makes 288 a day.
        if (type.Equals(Site, StringComparison.OrdinalIgnoreCase) && usualDay is > 280 and < 300)
        {
            own.Add(("Hardly used. Nearly all of its requests are Azure's own, to keep it awake.", Urgency.IfItCosts));
        }
        // /subscriptions/{id}/resourceGroups/{group}/providers/...
        return new((string)resource["name"], type, id.Split('/').ElementAtOrDefault(4), (string)resource["location"],
            $"https://portal.azure.com/#@{access.Settings["TenantId"]}/resource{id}")
        {
            Id = id,
            Usage = usage,
            Concerns = [.. own.Select(concern => concern.Why)],
            Urgency = own.Select(concern => concern.Urgency).DefaultIfEmpty().Max()
        };
    }

    async Task<(Usage Usage, long UsualDay)> Use(string id, (string Of, string[] Metrics) activity, Access access, CancellationToken ct)
    {
        foreach (var metrics in activity.Metrics)
        {
            try
            {
                var days = await Days(id, metrics, 0, access, ct);
                var last = LastUsed(days);
                for (var back = 1; last is null && back < 3; back++)
                {
                    last = LastUsed(await Days(id, metrics, back, access, ct));
                }
                return (new(last, days.Sum(day => day.Count), activity.Of), days.Select(day => day.Count).Order().ElementAtOrDefault(days.Count / 2));
            }
            // This one counts something else.
            catch (ProviderException e) when (e.Problem == Problem.Setup)
            {
            }
        }
        return default;
    }

    static DateOnly? LastUsed(List<(DateOnly Date, long Count)> days) =>
        days.Where(day => day.Count > 0).Select(day => (DateOnly?)day.Date).Max();

    // What was counted each day of the last month, or of one further back.
    async Task<List<(DateOnly Date, long Count)>> Days(string id, string metrics, int back, Access access, CancellationToken ct)
    {
        var to = time.GetUtcNow().AddDays(-Month * back);
        var answer = await api.Get($"{Management}{id}/providers/Microsoft.Insights/metrics?api-version=2023-10-01&interval=P1D"
            + $"&timespan={to.AddDays(-Month):yyyy-MM-dd}T00:00:00Z/{to.UtcDateTime:yyyy-MM-ddTHH:mm:ss}Z&metricnames={Uri.EscapeDataString(metrics)}"
            + $"&aggregation={(metrics.EndsWith("/count") ? "Count" : "Total")}", await Token(access, ct), ct);
        return [.. answer["value"].AsArray().SelectMany(metric => metric["timeseries"].AsArray()).SelectMany(series => series["data"].AsArray())
            .GroupBy(day => DateOnly.FromDateTime(((DateTimeOffset)day["timeStamp"]).UtcDateTime))
            .Select(day => (day.Key, (long)day.Sum(count => (double?)(count["total"] ?? count["count"]) ?? 0)))];
    }

    // What Azure itself knows to speak against a resource, by its ID.
    async Task<ILookup<string, (string Why, Urgency Urgency)>> Concerns(string subscription, List<JsonNode> resources, Access access, CancellationToken ct)
    {
        var concerns = new List<(string Id, string Why, Urgency Urgency)>();
        var today = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
        var ids = resources.Select(resource => (string)resource["id"]).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // Azure adds one of these to every app it keeps records of, and leaves it behind when those are deleted.
        foreach (var rule in await ListIfAny($"{subscription}/providers/Microsoft.AlertsManagement/smartDetectorAlertRules?api-version=2021-04-01", access, ct))
        {
            if ((string)rule["properties"]["scope"].AsArray().FirstOrDefault() is { } watched && !ids.Contains(watched)
                && watched.StartsWith($"{subscription}/", StringComparison.OrdinalIgnoreCase))
            {
                concerns.Add(((string)rule["id"], $"Left over. The Application Insights it watched, {watched.Split('/')[^1]}, was deleted.", Urgency.IfItCosts));
            }
        }
        // Only about what's out of date. Most of Microsoft's other advice is to pay for more, such as a second region.
        foreach (var advice in await ListIfAny($"{subscription}/providers/Microsoft.Advisor/recommendations?api-version=2023-01-01", access, ct))
        {
            var (about, more) = (advice["properties"], advice["properties"]["extendedProperties"]);
            if ((string)more?["recommendationSubCategory"] == "ServiceUpgradeAndRetirement")
            {
                var (why, urgency) = DateOnly.TryParse((string)more["retirementDate"], CultureInfo.InvariantCulture, out var end)
                    ? ($"Support for {more["retirementFeatureName"]} {(end < today ? "ended" : "ends")} {end:MMM d, yyyy}.", end < today.AddYears(1) ? Urgency.Now : Urgency.Later)
                    : ($"{about["shortDescription"]["problem"]}.", Urgency.IfItCosts);
                concerns.Add(((string)about["resourceMetadata"]["resourceId"], why, urgency));
            }
        }
        return concerns.ToLookup(concern => concern.Id, concern => (concern.Why, concern.Urgency), StringComparer.OrdinalIgnoreCase);
    }

    // A subscription that never used a part of Azure answers with an error, not with an empty list.
    async Task<List<JsonNode>> ListIfAny(string path, Access access, CancellationToken ct)
    {
        try
        {
            return await List(path, access, ct).ToListAsync(ct);
        }
        catch (ProviderException e) when (e.Problem is Problem.Permission or Problem.Setup)
        {
            return [];
        }
    }

    // The past months each time, as Azure revises charges for days after they first appear.
    async Task<SourceData> Spending(Access access, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
        var since = new DateOnly(today.Year, today.Month, 1).AddMonths(-Cost.PastMonths);
        var query = new
        {
            type = "ActualCost",
            timeframe = "Custom",
            timePeriod = new { from = $"{since:yyyy-MM-dd}T00:00:00Z", to = $"{today:yyyy-MM-dd}T23:59:59Z" },
            dataset = new
            {
                granularity = "Daily",
                aggregation = new { totalCost = new { name = "Cost", function = "Sum" } },
                grouping = new[] { new { type = "Dimension", name = "ResourceId" }, new { type = "Dimension", name = "ServiceName" } }
            }
        };

        var costs = new List<Cost>();
        foreach (var subscription in await Tracked(access, ct))
        {
            var url = $"{Management}/subscriptions/{subscription.Id}/providers/Microsoft.CostManagement/query?api-version=2025-03-01";
            // It's empty on the last of several pages, and null when there's only one.
            while (!string.IsNullOrEmpty(url))
            {
                var page = (await CostQuery(url, access, query, subscription.Name, ct))["properties"];
                var columns = page["columns"].AsArray().Select(column => (string)column["name"]).ToList();
                var (date, resource, service, currency) = (columns.IndexOf("UsageDate"), columns.IndexOf("ResourceId"),
                    columns.IndexOf("ServiceName"), columns.IndexOf("Currency"));
                var amount = columns.FindIndex(name => name.Contains("Cost"));
                // Most of what's running is free, and has a row for every day all the same.
                costs.AddRange(page["rows"].AsArray().Where(row => (decimal)row[amount] != 0).Select(row => new Cost(
                    DateOnly.ParseExact(row[date].ToString(), "yyyyMMdd", CultureInfo.InvariantCulture),
                    Cost.For((string)row[resource], (string)row[service]), (decimal)row[amount], (string)row[currency],
                    // Only what's in a resource group is listed with the resources.
                    (string)row[resource] is { } id && id.Contains("/resourceGroups/", StringComparison.OrdinalIgnoreCase) ? id : null)));
                url = (string)page["nextLink"];
            }
        }
        return new() { Costs = costs, CostsSince = since };
    }

    async Task<JsonNode> CostQuery(string url, Access access, object query, string subscription, CancellationToken ct)
    {
        var request = Api.Request(HttpMethod.Post, url, await Token(access, ct));
        request.Content = JsonContent.Create(query);
        // Apps that don't say who they are share one small quota, and others have often used it up.
        request.Headers.Add("ClientType", "Herrick.Dev");
        try
        {
            return await api.Send(request, ct);
        }
        // The token just listed the subscriptions, so being unauthorized here means the role is missing, not the sign-in.
        catch (ProviderException e) when (e.Problem is Problem.SignIn or Problem.Permission)
        {
            throw new ProviderException(Problem.Permission, $"Azure won't show what {subscription} costs. {e.Message}");
        }
        catch (ProviderException e) when (e.Problem == Problem.Setup)
        {
            throw new ProviderException(Problem.Setup, $"Azure can't report what {subscription} costs. {e.Message}");
        }
    }

    async Task<List<Choice>> Tracked(Access access, CancellationToken ct) =>
        [.. (await Subscriptions(access, ct)).Where(subscription => access.Tracks(subscription.Id))];

    async Task<List<Choice>> Subscriptions(Access access, CancellationToken ct)
    {
        var subscriptions = new List<Choice>();
        await foreach (var subscription in List("/subscriptions?api-version=2022-12-01", access, ct))
        {
            if ((string)subscription["state"] is not ("Disabled" or "Deleted"))
            {
                subscriptions.Add(new((string)subscription["subscriptionId"], (string)subscription["displayName"]));
            }
        }
        return subscriptions;
    }

    async IAsyncEnumerable<JsonNode> List(string path, Access access, [EnumeratorCancellation] CancellationToken ct)
    {
        var url = Management + path;
        while (url is not null)
        {
            var page = await api.Get(url, await Token(access, ct), ct);
            foreach (var item in page["value"].AsArray())
            {
                yield return item;
            }
            url = (string)page["nextLink"];
        }
    }

    async Task<string> Token(Access access, CancellationToken ct) =>
        access.Token ??= (string)(await Ask($"account get-access-token --tenant {access.Settings["TenantId"]}", ct))["accessToken"];

    async Task<JsonNode> Ask(string command, CancellationToken ct) => JsonNode.Parse(await cli.Ask(Tool, $"{command} {Quietly}", ct));
}
