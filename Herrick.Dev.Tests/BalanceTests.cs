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
        var id = await ConnectX();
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
        Assert.Equal([41.5m, 43.5m, 18.5m, 20m], (await app.Get<DashboardService>().LoadHistory(id)).Balances.Select(reading => reading.Amount));

        // The next month is known from its first day.
        Credits(41);
        dashboard = await app.SyncAfter(TimeSpan.FromDays(20));
        Assert.Equal("$0.50", Assert.Single(dashboard.Total).ToString());
        Assert.Empty(dashboard.Missing);
    }

    [Fact]
    public async Task ABalanceThatStaysTheSameIsOnlyNotedOnce()
    {
        var id = await ConnectX();
        await app.SyncAfter(TimeSpan.FromHours(1));
        await app.SyncAfter(TimeSpan.FromHours(1));
        Assert.Single((await app.Get<DashboardService>().LoadHistory(id)).Balances);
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
    public async Task ReportedChargesAreUsedInsteadOfTheBalance()
    {
        await ConnectBrightData();
        var dashboard = await app.Dashboard();
        Assert.Equal("$1.75", Assert.Single(dashboard.Total).ToString());
        Assert.Equal("$50.00", Assert.Single(dashboard.Balances).Amount.ToString());
        Assert.Empty(dashboard.Missing);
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
    }

    [Fact]
    public async Task ATotalNamesWhatItLeavesOut()
    {
        app.Providers.Answer("/costs/export/json", "", HttpStatusCode.BadGateway);
        await ConnectBrightData();
        Assert.Null((await app.Dashboard()).Total);
        await ConnectX();
        var dashboard = await app.Dashboard();
        Assert.Equal("$0.00", Assert.Single(dashboard.Total).ToString());
        Assert.Contains("Bright Data (never synced)", dashboard.Missing);
    }
}
