using System.Buffers.Text;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Herrick.Dev.Data;
using Microsoft.AspNetCore.WebUtilities;

namespace Herrick.Dev.Providers;

/// <summary>
/// Azure resources and costs. The user signs in through an app registration of their own, as a public client with PKCE,
/// so there's no client secret and nobody else's registration to depend on.
/// </summary>
public sealed class Azure(Api api, AppOptions options, TimeProvider time) : Provider
{
    const string Management = "https://management.azure.com";
    const string Scopes = $"{Management}/user_impersonation offline_access openid profile";

    public override string Id => "azure";

    public override string Name => "Azure";

    public override string Shows => "Month-to-date spending and everything that's running";

    // Microsoft's own short link to App registrations, which outlasts the portal's addresses.
    public override string SetupUrl => "https://go.microsoft.com/fwlink/?linkid=2083908";

    public override string[] Steps =>
    [
        "Under App registrations, choose New registration, for a single tenant only. It's free, and only you use it.",
        $"On its Authentication page, add a redirect URI for Mobile and desktop applications, with this as a custom one: {options.Callback}",
        "Copy the Directory (tenant) ID and the Application (client) ID from its Overview page.",
        "If you own your subscriptions, you have both roles already."
    ];

    public override string Charges => "Free.";

    public override Field[] Fields =>
    [
        new("TenantId", "Directory (tenant) ID"),
        new("ClientId", "Application (client) ID")
    ];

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

    /// <summary>Microsoft's sign-in page, which sends the user back to the callback address with a code.</summary>
    public string SignInUrl(Dictionary<string, string> settings, string state, string verifier) =>
        QueryHelpers.AddQueryString(Endpoint(settings, "authorize"), new Dictionary<string, string>
        {
            ["client_id"] = settings["ClientId"],
            ["response_type"] = "code",
            ["response_mode"] = "query",
            ["redirect_uri"] = options.Callback,
            ["scope"] = Scopes,
            ["state"] = state,
            ["code_challenge"] = Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))),
            ["code_challenge_method"] = "S256",
            ["prompt"] = "select_account"
        });

    /// <summary>Trades the code from the sign-in page for tokens, and notes who signed in.</summary>
    public async Task FinishSignIn(Access access, string code, string verifier, CancellationToken ct)
    {
        var answer = await RequestToken(access, new()
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["code_verifier"] = verifier,
            ["redirect_uri"] = options.Callback
        }, ct);
        var claims = Jwt.Claims((string)answer["id_token"]);
        access.Settings["UserId"] = (string)claims["oid"];
        access.Settings["UserName"] = (string)claims["preferred_username"];
    }

    public override async Task<Account> Verify(Access access, CancellationToken ct)
    {
        var subscriptions = await Subscriptions(access, ct);
        if (subscriptions.Count == 0)
        {
            throw new ProviderException(Problem.Setup, $"{access.Settings["UserName"]} can't see any subscriptions in that directory.");
        }
        return new($"{access.Settings["TenantId"]}/{access.Settings["UserId"]}", access.Settings["UserName"], subscriptions);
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
                grouping = new[] { new { type = "Dimension", name = "ResourceGroupName" } }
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
                var (date, currency) = (columns.IndexOf("UsageDate"), columns.IndexOf("Currency"));
                var group = columns.FindIndex(name => name.StartsWith("ResourceGroup"));
                var amount = columns.FindIndex(name => name.Contains("Cost"));
                costs.AddRange(page["rows"].AsArray().Select(row => new Cost(
                    DateOnly.ParseExact(row[date].ToString(), "yyyyMMdd", CultureInfo.InvariantCulture),
                    (string)row[group] is { Length: > 0 } name ? name : subscription.Name, (decimal)row[amount], (string)row[currency])));
                url = (string)page["nextLink"];
            }
        }
        return new() { Costs = costs, CostsSince = since };
    }

    async Task<JsonNode> CostQuery(string url, Access access, object query, string subscription, CancellationToken ct)
    {
        try
        {
            return await api.Post(url, await Token(access, ct), query, ct);
        }
        // The token is minutes old at most, so being unauthorized here means the role is missing, not the sign-in.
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

    async Task<string> Token(Access access, CancellationToken ct)
    {
        if (access.Token is null)
        {
            await RequestToken(access, new()
            {
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = access.RefreshToken ?? throw new ProviderException(Problem.SignIn, "Sign in with Microsoft to finish.")
            }, ct);
        }
        return access.Token;
    }

    async Task<JsonNode> RequestToken(Access access, Dictionary<string, string> form, CancellationToken ct)
    {
        form["client_id"] = access.Settings["ClientId"];
        form["scope"] = Scopes;
        try
        {
            var answer = await api.Send(new(HttpMethod.Post, Endpoint(access.Settings, "token"))
            {
                Content = new FormUrlEncodedContent(form)
            }, ct);
            access.Token = (string)answer["access_token"];
            // Each answer brings a new refresh token. Keeping the newest is what keeps the user signed in.
            access.RefreshToken = (string)answer["refresh_token"];
            return answer;
        }
        catch (ProviderException e) when (e.Code is "invalid_grant" or "interaction_required" or "login_required" or "consent_required")
        {
            throw new ProviderException(Problem.SignIn, e.Message) { Code = e.Code };
        }
    }

    static string Endpoint(Dictionary<string, string> settings, string name) =>
        $"https://login.microsoftonline.com/{Uri.EscapeDataString(settings["TenantId"])}/oauth2/v2.0/{name}";
}
