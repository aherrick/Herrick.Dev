using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Herrick.Dev.Data;

namespace Herrick.Dev.Providers;

/// <summary>Azure resources and costs, read with the Azure CLI's sign-in.</summary>
public sealed class Azure(Api api, Cli cli, TimeProvider time) : Provider
{
    const string Management = "https://management.azure.com";
    const string Quietly = "--output json --only-show-errors";

    public override string Id => "azure";

    public override string Name => "Azure";

    public override string Shows => "Month-to-date spending by resource, and everything that's running";

    public override string SetupUrl => "https://learn.microsoft.com/cli/azure/install-azure-cli-windows";

    public override string[] Steps =>
    [
        "Install the Azure CLI, Microsoft's free command-line tool for Azure, unless you have it already.",
        "If it isn't signed in on this PC yet, continuing opens Microsoft's sign-in page.",
        "If you own your subscriptions, you have both roles already."
    ];

    public override string Charges => "Free.";

    public override Tool Tool { get; } = new("Azure CLI", "az.cmd", @"%ProgramFiles%\Microsoft SDKs\Azure\CLI2\wbin", "az login");

    public override Field[] Fields => [];

    public override Source[] Sources =>
    [
        new("resources", "resources", Section.Resources, TimeSpan.FromHours(1), "the Reader role on each subscription", Resources),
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
            await foreach (var resource in List($"/subscriptions/{subscription.Id}/resources?api-version=2021-04-01", access, ct))
            {
                var id = (string)resource["id"];
                // /subscriptions/{id}/resourceGroups/{group}/providers/...
                resources.Add(new((string)resource["name"], (string)resource["type"], id.Split('/').ElementAtOrDefault(4),
                    (string)resource["location"], $"https://portal.azure.com/#@{access.Settings["TenantId"]}/resource{id}"));
            }
        }
        return new() { Resources = [.. resources.OrderBy(r => r.Group, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.Name)] };
    }

    // From the start of last month, as Azure revises charges for days after they first appear.
    async Task<SourceData> Spending(Access access, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
        var since = new DateOnly(today.Year, today.Month, 1).AddMonths(-1);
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
            while (url is not null)
            {
                var page = (await CostQuery(url, access, query, subscription.Name, ct))["properties"];
                var columns = page["columns"].AsArray().Select(column => (string)column["name"]).ToList();
                var (date, resource, service, currency) = (columns.IndexOf("UsageDate"), columns.IndexOf("ResourceId"),
                    columns.IndexOf("ServiceName"), columns.IndexOf("Currency"));
                var amount = columns.FindIndex(name => name.Contains("Cost"));
                // Most of what's running is free, and has a row for every day all the same.
                costs.AddRange(page["rows"].AsArray().Where(row => (decimal)row[amount] != 0).Select(row => new Cost(
                    DateOnly.ParseExact(row[date].ToString(), "yyyyMMdd", CultureInfo.InvariantCulture),
                    Cost.For((string)row[resource], (string)row[service]), (decimal)row[amount], (string)row[currency])));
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
