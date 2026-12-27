using System.Globalization;
using Herrick.Dev.Data;

namespace Herrick.Dev.Providers;

/// <summary>Bright Data's balance, and its daily charges for each product.</summary>
public sealed class BrightData(Api api, TimeProvider time) : Provider
{
    const string Url = "https://api.brightdata.com";

    public override string Id => "brightdata";

    public override string Name => "Bright Data";

    public override string Shows => "Balance left and month-to-date charges";

    public override Step[] Steps =>
    [
        new("In the Bright Data control panel, open Account settings, then Users and API keys. Each user can have only one key, so add a user for this, with the Finance permission.",
            "Open Users and API keys", "https://brightdata.com/cp/setting/users"),
        new("Add an API key for that user, also with the Finance permission. It can see billing and nothing else. Copy it right away, as it's shown only once.")
    ];

    public override string Charges => "Free.";

    public override Field[] Fields => [new("ApiKey", "API key") { IsSecret = true }];

    public override Source[] Sources =>
    [
        new(Source.Balance, "balance", Section.Spending, TimeSpan.FromHours(1), "an API key with the Finance permission", Balance),
        new(Source.Spending, "spending", Section.Spending, TimeSpan.FromDays(1), "an API key with the Finance permission", Spending)
    ];

    public override string ManageUrl => "https://brightdata.com/cp/billing";

    public override string TopUpUrl => "https://brightdata.com/cp/billing_action?type=top_up";

    public override async Task<Account> Verify(Access access, CancellationToken ct)
    {
        var customer = (string)(await api.Get($"{Url}/status", access.Secrets["ApiKey"], ct))["customer"];
        return new(customer, customer, []);
    }

    async Task<SourceData> Balance(Access access, CancellationToken ct)
    {
        var answer = await api.Get($"{Url}/customer/balance", access.Secrets["ApiKey"], ct);
        return new() { Balance = new((decimal)answer["balance"], "USD") };
    }

    // The past months, a day at a time. The last day it's given isn't included.
    async Task<SourceData> Spending(Access access, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
        var since = new DateOnly(today.Year, today.Month, 1).AddMonths(-Cost.PastMonths);
        var days = await api.Post($"{Url}/costs/export/json", access.Secrets["ApiKey"], new
        {
            dimension = "products",
            filters = new { },
            from = $"{since:yyyy-MM-dd}",
            to = $"{today.AddDays(1):yyyy-MM-dd}"
        }, ct);
        return new()
        {
            // The sum of all days is among them, as "total".
            Costs = [.. days.AsObject().Where(day => day.Key != "total").SelectMany(day => day.Value.AsObject().Select(product => new Cost(
                DateOnly.Parse(day.Key, CultureInfo.InvariantCulture), product.Key, (decimal)product.Value, "USD")))],
            CostsSince = since
        };
    }
}
