using System.Net;
using Herrick.Dev.Providers;
using Herrick.Dev.Services;

namespace Herrick.Dev.Tests;

/// <summary>X and Bright Data, which are paid for in advance.</summary>
public sealed class BalanceTests : IAsyncDisposable
{
    readonly TestApp app = new();

    public BalanceTests()
    {
        app.Providers.Answer("/2/usage/tweets", """{"data":{"project_id":"1234"}}""");
        Credits(20);
        app.Providers.Answer("brightdata.com/status", """{"customer":"example"}""");
        app.Providers.Answer("/customer/balance", """{"balance":50,"pending_balance":2}""");
        app.Providers.Answer("/costs/export/json", """
            {"2026-11-30":{"Web Unlocker":9},"total":{"Web Unlocker":10.5,"SERP API":0.25},"2026-12-01":{"Web Unlocker":1.5,"SERP API":0.25}}
            """);
    }

    public ValueTask DisposeAsync() => app.DisposeAsync();

    void Credits(decimal left) => app.Providers.Answer("/2/usage/credits", $$$"""{"data":{"total_balance":{{{left}}}}}""");

    Task<int> ConnectX() => app.Connect("x", new() { Secrets = new() { ["BearerToken"] = "x-token" } });

    Task<int> ConnectBrightData() => app.Connect("brightdata", new() { Secrets = new() { ["ApiKey"] = "bright-key" } });

    [Fact]
    public async Task CreditsCountAsTheyAreUsedAndNeverWhenTheyAreBought()
    {
        await ConnectX();
        // Used $1.50, bought $25, then used $2.
        foreach (var left in new[] { 18.5m, 43.5m, 41.5m })
        {
            Credits(left);
            await app.SyncAfter(TimeSpan.FromHours(1));
        }
        var dashboard = await app.Dashboard();
        Assert.Equal("$3.50", Assert.Single(dashboard.Total).ToString());
        Assert.Equal("$41.50", Assert.Single(dashboard.Balances).Amount.ToString());
        // Nobody was watching before it was connected.
        Assert.Equal("X (before 10:00 AM)", Assert.Single(dashboard.Missing));
        Assert.Equal([41.5m, 43.5m, 18.5m, 20m], dashboard.Readings.Select(row => row.Item.Amount));
        Assert.Equal((3.5m, 0), (dashboard.Trend.ThisMonth[^1].Amount, dashboard.Trend.LastMonth.Count));

        // January is known from its first day. All of December never will be.
        Credits(41);
        dashboard = await app.SyncAfter(TimeSpan.FromDays(20));
        Assert.Equal("$0.50", Assert.Single(dashboard.Total).ToString());
        Assert.Empty(dashboard.Missing);
        Assert.Null(Assert.Single(dashboard.Spending).LastMonth);

        // In February, January is last month. The $25 bought in between isn't spending.
        Credits(66);
        await app.SyncAfter(TimeSpan.FromDays(20));
        Credits(63);
        dashboard = await app.SyncAfter(TimeSpan.FromDays(10));
        Assert.Equal(("$3.00", "$0.50"), (Assert.Single(dashboard.Total).ToString(), Assert.Single(dashboard.LastMonth).ToString()));
        // It went down on January 4.
        Assert.Equal([0, 0.5m, 0.5m], new[] { 2, 3, 30 }.Select(index => dashboard.Trend.LastMonth[index].Amount));
        // December isn't there, as only its second half is known.
        Assert.Equal(["Jan $0.50", "Feb $3.00"], dashboard.Trend.Months.Select(month => $"{month.Start:MMM} {month.Total}"));
    }

    [Fact]
    public async Task WhatWentOutOfABalanceStaysKnownOnceTheMonthIsOver()
    {
        await ConnectX();
        Credits(19);
        // January 4.
        await app.SyncAfter(TimeSpan.FromDays(20));
        app.Providers.Answer("/2/usage/credits", "", HttpStatusCode.BadGateway);
        var dashboard = await app.SyncAfter(TimeSpan.FromDays(30));
        Assert.Equal(("$0.00", "$1.00"), (Assert.Single(dashboard.Total).ToString(), Assert.Single(dashboard.LastMonth).ToString()));
        Assert.Equal("X (last updated Jan 4)", Assert.Single(dashboard.Missing));
    }

    [Fact]
    public async Task WhatWasSpentIsWorkedOutFromHowTheBalanceFell()
    {
        await ConnectX();
        Credits(19.5m);
        var dashboard = await app.SyncAfter(TimeSpan.FromHours(1));
        Assert.Equal(["$0.50 since 10:00 AM"], Spent(dashboard));
        // One hour says nothing about the next weeks.
        Assert.Null(DaysLeft(dashboard));

        // December 24. The $25 bought in between isn't spending.
        Credits(44.5m);
        await app.SyncAfter(TimeSpan.FromDays(8));
        Credits(43.5m);
        dashboard = await app.SyncAfter(TimeSpan.FromDays(1));
        Assert.Equal(["$1.00 in the last 7 days", "$1.50 since Dec 15"], Spent(dashboard));
        Assert.Equal(304, DaysLeft(dashboard));

        // January 18 is 30 days from December 20, which leaves out the first 50 cents.
        Credits(43.25m);
        dashboard = await app.SyncAfter(TimeSpan.FromDays(25));
        Assert.Equal(["$0.25 in the last 7 days", "$1.25 in the last 30 days"], Spent(dashboard));
        Assert.Equal(1038, DaysLeft(dashboard));
    }

    [Fact]
    public async Task WhatWasSpentIsUnknownOnceItIsntUpdated()
    {
        await ConnectX();
        Credits(19);
        await app.SyncAfter(TimeSpan.FromDays(1));
        app.Providers.Answer("/2/usage/credits", "", HttpStatusCode.InternalServerError);
        Assert.Equal(["$1.00 in the last 7 days", "$1.00 since Dec 15"], Spent(await app.SyncAfter(TimeSpan.FromDays(6))));
        // Zero would be wrong for a week nobody knows anything about.
        Assert.Equal(["$1.00 since Dec 15"], Spent(await app.SyncAfter(TimeSpan.FromDays(1))));
        Assert.Empty(Spent(await app.SyncAfter(TimeSpan.FromDays(30))));
    }

    static int? DaysLeft(Dashboard dashboard) => Assert.Single(dashboard.Balances).DaysLeft;

    static List<string> Spent(Dashboard dashboard) =>
        [.. Assert.Single(dashboard.Balances).Spent.Select(spent => $"{spent.Amount} {spent.Period}")];

    [Fact]
    public async Task ABalanceThatStaysTheSameIsOnlyNotedOnce()
    {
        await ConnectX();
        await app.SyncAfter(TimeSpan.FromHours(1));
        Assert.Single((await app.SyncAfter(TimeSpan.FromHours(1))).Readings);
    }

    [Fact]
    public async Task ALowBalanceNeedsAttentionUnlessTurnedOff()
    {
        Credits(4);
        var id = await ConnectX();
        var alert = Assert.Single((await app.Dashboard()).Alerts);
        Assert.Equal(("X has $4.00 left.", "That's under your $5.00 warning. Its requests stop when it runs out.", "Add funds"),
            (alert.Title, alert.Detail, alert.Action));
        await app.Get<ConnectionService>().WarnBelow(id, 0, default);
        Assert.Empty((await app.Dashboard()).Alerts);
    }

    [Fact]
    public async Task ALowBalanceLinksToWhereFundsAreAdded()
    {
        Credits(4);
        app.Providers.Answer("/customer/balance", """{"balance":4}""");
        await ConnectX();
        await ConnectBrightData();
        Assert.Equal(["https://brightdata.com/cp/billing_action?type=top_up", "https://console.x.com"],
            (await app.Dashboard()).Alerts.Select(alert => alert.Url).Order());
    }

    [Fact]
    public async Task ReportedChargesAreUsedInsteadOfTheBalance()
    {
        await ConnectBrightData();
        var dashboard = await app.Dashboard();
        Assert.Equal("$1.75", Assert.Single(dashboard.Total).ToString());
        Assert.Equal("$50.00", Assert.Single(dashboard.Balances).Amount.ToString());
        Assert.Empty(dashboard.Missing);
    }

    [Fact]
    public async Task AMonthOverItsBudgetNeedsAttentionUntilTheNext()
    {
        var id = await ConnectBrightData();
        await app.Get<ConnectionService>().WarnAbove(id, 1.75m, default);
        // It cost exactly that.
        Assert.Empty((await app.Dashboard()).Alerts);
        await app.Get<ConnectionService>().WarnAbove(id, 1.5m, default);
        var alert = Assert.Single((await app.Dashboard()).Alerts);
        Assert.Equal(("Bright Data has cost $1.75 this month.", "That's over your $1.50 budget.", "Change budget", $"/connections/{id}"),
            (alert.Title, alert.Detail, alert.Action, alert.Url));
        app.Providers.Answer("/costs/export/json", "{}");
        Assert.Empty((await app.SyncAfter(TimeSpan.FromDays(20))).Alerts);
    }

    [Fact]
    public async Task ABudgetAlsoCoversWhatGoesOutOfABalance()
    {
        var id = await ConnectX();
        await app.Get<ConnectionService>().WarnAbove(id, 2, default);
        Credits(18);
        Assert.Empty((await app.SyncAfter(TimeSpan.FromHours(1))).Alerts);
        // Topped up in between, so it never runs low.
        Credits(28);
        await app.SyncAfter(TimeSpan.FromHours(1));
        Credits(27.5m);
        Assert.Equal("X has cost $2.50 this month.", Assert.Single((await app.SyncAfter(TimeSpan.FromHours(1))).Alerts).Title);
    }

    [Fact]
    public async Task ReportedChargesSayWhatWasSpentLately()
    {
        // From December 15, a week goes back to December 9 and 30 days to November 16.
        app.Providers.Answer("/costs/export/json", """
            {"2026-11-15":{"Web Unlocker":1000},"2026-11-16":{"Web Unlocker":100},"2026-12-08":{"Web Unlocker":10},"2026-12-09":{"Web Unlocker":1,"SERP API":0.5}}
            """);
        await ConnectBrightData();
        var dashboard = await app.Dashboard();
        Assert.Equal(["$1.50 in the last 7 days", "$111.50 in the last 30 days"], Spent(dashboard));
        Assert.Equal("$11.50", Assert.Single(dashboard.Total).ToString());
        Assert.Equal(13, DaysLeft(dashboard));

        app.Providers.Answer("/costs/export/json", "{}");
        dashboard = await app.SyncAfter(TimeSpan.FromDays(60));
        Assert.Equal(["$0.00 in the last 7 days", "$0.00 in the last 30 days"], Spent(dashboard));
        // It lasts for as long as nobody uses it.
        Assert.Null(DaysLeft(dashboard));
    }

    [Fact]
    public async Task EachServiceHasWhatItCostInEachMonth()
    {
        app.Providers.Answer("/costs/export/json", """
            {"2026-08-01":{"SERP API":2},"2026-08-31":{"SERP API":1},"2026-09-01":{"SERP API":30,"Web Unlocker":4},"2026-11-30":{"Web Unlocker":9},"2026-12-15":{"Web Unlocker":1.5}}
            """);
        await ConnectBrightData();
        await ConnectX();
        await app.Start();
        // What cost the most comes first, however long ago. Nobody knows what X did before it was connected.
        Assert.Contains("Charges Aug Sep Oct Nov Dec Bright Data $3.00 $34.00 – $9.00 $1.50 SERP API $3.00 $30.00 – – – Web Unlocker – $4.00 – $9.00 $1.50 X – – – – $0.00",
            await app.Read("/"));
    }

    [Fact]
    public async Task ABalanceThatNeverSyncedIsUnknownRatherThanZero()
    {
        app.Providers.Answer("/customer/balance", "", HttpStatusCode.InternalServerError);
        await ConnectBrightData();
        var dashboard = await app.Dashboard();
        var alert = Assert.Single(dashboard.Alerts);
        Assert.Equal(("Bright Data balance has never synced.", "Check connection"), (alert.Title, alert.Action));
        Assert.StartsWith("Spending is current.", alert.Detail);
        var balance = Assert.Single(dashboard.Balances);
        Assert.Null(balance.Amount);
        Assert.False(balance.IsLow);
        Assert.Empty(balance.Spent);
    }

    [Fact]
    public async Task ATotalNamesWhatItLeavesOut()
    {
        app.Providers.Answer("/costs/export/json", "", HttpStatusCode.BadGateway);
        await ConnectBrightData();
        Assert.Null((await app.Dashboard()).Total);
        Assert.Empty(Spent(await app.Dashboard()));
        await ConnectX();
        var dashboard = await app.Dashboard();
        Assert.Equal("$0.00", Assert.Single(dashboard.Total).ToString());
        Assert.Contains("Bright Data (never synced)", dashboard.Missing);
        await app.Start();
        Assert.Contains("Charges Aug Sep Oct Nov Dec Bright Data Unknown X – – – – $0.00", await app.Read("/"));
    }
}
