using System.Net;
using System.Security.Cryptography;
using Herrick.Dev.Data;
using Herrick.Dev.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Herrick.Dev.Tests;

/// <summary>What the user is notified about. Today is December 15, 2026.</summary>
public sealed class NewsTests : IAsyncDisposable
{
    readonly TestApp app = new();

    public ValueTask DisposeAsync() => app.DisposeAsync();

    async Task<List<string>> NewsAfter(TimeSpan time) =>
        [.. app.Get<News>().Take(await app.SyncAfter(time)).Select(alert => alert.Title)];

    async Task<List<string>> NewsOver(int days)
    {
        var news = await NewsAfter(TimeSpan.Zero);
        for (var day = 0; day < days; day++)
        {
            news.AddRange(await NewsAfter(TimeSpan.FromDays(1)));
        }
        return news;
    }

    void Credits(decimal left) => app.Providers.Answer("/2/usage/credits", $$$"""{"data":{"total_balance":{{{left}}}}}""");

    void Refuse() => app.Providers.Answer("/2/usage/credits", """{"detail":"Not in your plan"}""", HttpStatusCode.Forbidden);

    Task<int> ConnectX()
    {
        app.Providers.Answer("/2/usage/tweets", """{"data":{"project_id":"1234"}}""");
        Credits(20);
        return app.Connect("x", new() { Secrets = new() { ["BearerToken"] = "x-token" } });
    }

    [Fact]
    public async Task SomethingIsNewUntilItWasToldAndAgainOnceItComesBack()
    {
        await ConnectX();
        Assert.Empty(await NewsAfter(TimeSpan.Zero));
        Credits(4);
        Assert.Equal(["X has $4.00 left."], await NewsAfter(TimeSpan.FromHours(1)));
        // It's still the same news when the amount changes, or the app starts again.
        Credits(3);
        Assert.Empty(await NewsAfter(TimeSpan.FromHours(1)));
        await app.Restart();
        Assert.Empty(await NewsAfter(TimeSpan.FromHours(1)));

        Credits(25);
        Assert.Empty(await NewsAfter(TimeSpan.FromHours(1)));
        Credits(2);
        Assert.Equal(["X has $2.00 left."], await NewsAfter(TimeSpan.FromHours(1)));
    }

    [Fact]
    public async Task WhatExpiresIsToldWhenItGetsCloseAndOnceItHas()
    {
        app.Providers.Answer("/v1/apps?", """{"data":[]}""");
        app.Providers.Answer("/v1/certificates", """{"data":[]}""");
        app.Providers.Answer("/v1/profiles", """
            {"data":[{"attributes":{"name":"Tides","expirationDate":"2027-01-20T12:00:00Z"}},{"attributes":{"name":"Tides","expirationDate":"2027-01-22T12:00:00Z"}}]}
            """);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        await app.Connect("apple", new()
        {
            Settings = new() { ["IssuerId"] = "11111111-2222-3333-4444-555555555555", ["KeyId"] = "TESTKEY123" },
            Secrets = new() { ["PrivateKey"] = key.ExportPkcs8PrivateKeyPem() }
        });
        // Two with the same name are both worth telling.
        Assert.Equal(["Tides expires in 30 days.", "Tides expires in 30 days.", "Tides expired yesterday.", "Tides expired yesterday."], await NewsOver(45));
    }

    [Fact]
    public async Task WhatIsDismissedIsGoneUntilItHappensAgain()
    {
        await ConnectX();
        Credits(4);
        await NewsAfter(TimeSpan.FromHours(1));
        await app.Start();
        Assert.Contains("! Needs attention 1 X has $4.00 left. New That's under your $5.00 warning. Its requests stop when it runs out. Add funds Dismiss",
            await app.Read("/"));
        var alert = Assert.Single((await app.Dashboard()).Alerts);
        await app.Get<DashboardService>().Dismiss(alert);
        // A second click changes nothing.
        await app.Get<DashboardService>().Dismiss(alert);
        Assert.Empty((await app.Dashboard()).Alerts);
        Assert.DoesNotContain("attention", await app.Read("/"));

        // It's still low, whatever the amount.
        await app.Restart();
        Credits(3);
        Assert.Empty((await app.SyncAfter(TimeSpan.FromHours(1))).Alerts);

        // Once there was enough again, running low is new.
        Credits(25);
        Assert.Empty(await NewsAfter(TimeSpan.FromHours(1)));
        Credits(2);
        Assert.Equal(["X has $2.00 left."], await NewsAfter(TimeSpan.FromHours(1)));
    }

    [Fact]
    public async Task WhatIsDismissedStaysGoneAfterBeingOffline()
    {
        await ConnectX();
        Refuse();
        await app.Get<DashboardService>().Dismiss((await app.SyncAfter(TimeSpan.FromHours(1))).Alerts);
        app.Providers.IsOffline = true;
        Assert.Equal("This PC is offline.", Assert.Single((await app.SyncAfter(TimeSpan.FromHours(1))).Alerts).Title);
        app.Providers.IsOffline = false;
        Assert.Empty((await app.SyncAfter(TimeSpan.FromHours(1))).Alerts);

        Credits(20);
        Assert.Empty((await app.SyncAfter(TimeSpan.FromHours(1))).Alerts);
        Refuse();
        Assert.Equal(["X balance last updated 2:00 PM."], await NewsAfter(TimeSpan.FromHours(1)));
    }

    [Fact]
    public async Task EverythingCanBeDismissedAtOnce()
    {
        await ConnectX();
        Credits(4);
        await app.SyncAfter(TimeSpan.FromHours(1));
        await app.Start();
        // One doesn't need it.
        Assert.DoesNotContain("Dismiss all", await app.Read("/"));
        app.Providers.IsOffline = true;
        var alerts = (await app.SyncAfter(TimeSpan.FromHours(1))).Alerts;
        Assert.Contains("! Needs attention 2 Dismiss all This PC is offline. New Showing what was last saved. Checks carry on once it's back. "
            + "Retry now Dismiss X has $4.00 left. New", await app.Read("/"));
        await app.Get<DashboardService>().Dismiss(alerts);
        Assert.DoesNotContain("attention", await app.Read("/"));
        Assert.Empty((await app.SyncAfter(TimeSpan.FromHours(1))).Alerts);

        // The balance was low all along, but being offline again is new.
        app.Providers.IsOffline = false;
        Assert.Empty((await app.SyncAfter(TimeSpan.FromHours(1))).Alerts);
        app.Providers.IsOffline = true;
        Assert.Equal("This PC is offline.", Assert.Single((await app.SyncAfter(TimeSpan.FromHours(1))).Alerts).Title);
    }

    [Fact]
    public async Task WhatNeedsAttentionIsClosedOnceSeenUntilThereIsSomethingNew()
    {
        // The next card comes right after the title of one that's closed.
        const string Open = "! Needs attention 1 X has $4.00 left.", Closed = "! Needs attention 1 Spending";
        await ConnectX();
        Credits(4);
        var alerts = (await app.SyncAfter(TimeSpan.FromHours(1))).Alerts;
        await app.Start();
        Assert.Contains(Open, await app.Read("/"));
        // The page can have been in a tab behind another, so that it was asked for says nothing.
        Assert.Contains(Open, await app.Read("/"));
        await app.Get<DashboardService>().See(alerts);
        // Another page can have shown it too.
        await app.Get<DashboardService>().See(alerts);
        Assert.Contains(Closed, await app.Read("/"));
        // It's still low, whatever the amount.
        await app.Restart();
        Credits(3);
        await app.SyncAfter(TimeSpan.FromHours(1));
        await app.Start();
        Assert.Contains(Closed, await app.Read("/"));

        // What was seen is there too when something else is new.
        for (var outage = 1; outage <= 2; outage++)
        {
            app.Providers.IsOffline = true;
            alerts = (await app.SyncAfter(TimeSpan.FromHours(1))).Alerts;
            Assert.Equal([true, false], alerts.Select(alert => alert.IsNew));
            Assert.Contains("! Needs attention 2 Dismiss all This PC is offline. New Showing what was last saved. Checks carry on once it's back. "
                + "Retry now Dismiss X has $3.00 left. That's", await app.Read("/"));
            await app.Get<DashboardService>().See(alerts);
            Assert.Contains("! Needs attention 2 Spending", await app.Read("/"));
            app.Providers.IsOffline = false;
            await app.SyncAfter(TimeSpan.FromHours(1));
            Assert.Contains(Closed, await app.Read("/"));
        }

        // Once there was enough again, running low is new.
        Credits(25);
        await app.SyncAfter(TimeSpan.FromHours(1));
        Credits(4);
        await app.SyncAfter(TimeSpan.FromHours(1));
        Assert.Contains(Open, await app.Read("/"));
    }

    async Task<List<string>> New() => [.. (await app.Dashboard()).Alerts.Where(alert => alert.IsNew).Select(alert => alert.Title)];

    // It takes a second in front of the user.
    async Task IsSeen()
    {
        await TestApp.Until(async () => (await New()).Count == 0);
        Assert.Empty(await New());
    }

    async Task IsNotSeen(string title)
    {
        await Task.Delay(TimeSpan.FromSeconds(1.3));
        Assert.Equal([title], await New());
    }

    [Fact]
    public async Task WhatIsNewStaysOpenUntilItWasInFrontOfTheUserAndIsClosedTheNextTime()
    {
        const string Open = "! Needs attention 1 X has $4.00 left.", Closed = "! Needs attention 1 Spending";
        await ConnectX();
        Credits(4);
        await app.SyncAfter(TimeSpan.FromHours(1));
        // The user goes on to another page right away.
        await using (var brief = await OpenHome.In(app))
        {
            await brief.Turn(isHere: true);
        }
        await using var home = await OpenHome.In(app);
        await home.Says(Open);
        // The page is behind another, and the user passes by on the way to a third.
        await home.Turn(isHere: true);
        await home.Turn(isHere: false);
        await IsNotSeen("X has $4.00 left.");
        await home.Says(Open);

        await home.Turn(isHere: true);
        await IsSeen();
        // It doesn't close while they're reading it, whatever changes, and still says what's new.
        Credits(3);
        await app.SyncAfter(TimeSpan.FromHours(1));
        await home.Says("! Needs attention 1 X has $3.00 left. New");
        await home.Turn(isHere: false);
        await home.Says(Closed);
        await home.Turn(isHere: true);
        await home.Says(Closed);
    }

    [Fact]
    public async Task FollowingALinkLeavesTheCardOpenWithoutSeeingWhatComesInMeanwhile()
    {
        const string Both = "! Needs attention 2 Dismiss all This PC is offline. New Showing what was last saved. Checks carry on once it's back. "
            + "Retry now Dismiss X has $3.00 left.";
        await ConnectX();
        Credits(4);
        await app.SyncAfter(TimeSpan.FromHours(1));
        await using var home = await OpenHome.In(app);
        await home.Turn(isHere: true);
        await IsSeen();
        await home.Turn(isHere: false, isFollowing: true);
        Credits(3);
        await app.SyncAfter(TimeSpan.FromHours(1));
        await home.Says("! Needs attention 1 X has $3.00 left. New");
        app.Providers.IsOffline = true;
        await app.SyncAfter(TimeSpan.FromHours(1));
        await home.Says($"{Both} New");
        await IsNotSeen("This PC is offline.");
        await home.Turn(isHere: true);
        await home.Says($"{Both} New");
        await IsSeen();
        await home.Turn(isHere: false);
        await home.Says("! Needs attention 2 Spending");

        // What opened the card can be over before anyone looks. What was on it before that is no longer new.
        app.Providers.IsOffline = false;
        await app.SyncAfter(TimeSpan.FromHours(1));
        app.Providers.IsOffline = true;
        await app.SyncAfter(TimeSpan.FromHours(1));
        await home.Says($"{Both} That's");
        app.Providers.IsOffline = false;
        await app.SyncAfter(TimeSpan.FromHours(1));
        await home.Says("! Needs attention 1 Spending");
    }

    [Fact]
    public async Task WhatWasSeenIsNotNewAfterBeingOffline()
    {
        await ConnectX();
        Refuse();
        await app.Get<DashboardService>().See((await app.SyncAfter(TimeSpan.FromHours(1))).Alerts);
        app.Providers.IsOffline = true;
        Assert.Equal("This PC is offline.", Assert.Single((await app.SyncAfter(TimeSpan.FromHours(1))).Alerts).Title);
        app.Providers.IsOffline = false;
        Assert.False(Assert.Single((await app.SyncAfter(TimeSpan.FromHours(1))).Alerts).IsNew);
    }

    [Fact]
    public async Task ABalanceThatStopsIsNewAfterItsLowAmountWasDismissed()
    {
        await ConnectX();
        Credits(4);
        await app.Get<DashboardService>().Dismiss((await app.SyncAfter(TimeSpan.FromHours(1))).Alerts);
        Refuse();
        Assert.Equal(["X balance last updated 11:00 AM."], await NewsAfter(TimeSpan.FromHours(1)));
    }

    [Fact]
    public async Task EachOutageIsNewWhateverElseIsWrong()
    {
        app.Providers.Answer("brightdata.com/status", """{"customer":"example"}""");
        app.Providers.Answer("/customer/balance", """{"balance":50}""");
        // This one never works.
        app.Providers.Answer("/costs/export/json", "", HttpStatusCode.Forbidden);
        await app.Connect("brightdata", new() { Secrets = new() { ["ApiKey"] = "bright-key" } });
        await app.Get<DashboardService>().Dismiss((await app.Dashboard()).Alerts);
        for (var outage = 1; outage <= 2; outage++)
        {
            app.Providers.Answer("/customer/balance", "", HttpStatusCode.BadGateway);
            Assert.Empty((await app.SyncAfter(TimeSpan.FromHours(1))).Alerts);
            var alerts = (await app.SyncAfter(TimeSpan.FromMinutes(1))).Alerts;
            Assert.Equal("Bright Data is temporarily unavailable.", Assert.Single(alerts).Title);
            await app.Get<DashboardService>().Dismiss(alerts);
            Assert.Empty((await app.SyncAfter(TimeSpan.FromMinutes(2))).Alerts);
            app.Providers.Answer("/customer/balance", """{"balance":50}""");
            Assert.Empty((await app.SyncAfter(TimeSpan.FromHours(1))).Alerts);
        }
    }

    [Fact]
    public async Task WhatWasMutedBeforeAnUpdateIsDismissed()
    {
        await ConnectX();
        Refuse();
        await app.Get<DashboardService>().Dismiss((await app.SyncAfter(TimeSpan.FromHours(1))).Alerts);
        await using (var db = await app.Get<IDbContextFactory<AppDb>>().CreateDbContextAsync())
        {
            // As 1.0.29 left it.
            await db.GetService<IMigrator>().MigrateAsync("20261227143557_Muted");
        }
        await app.Restart();
        Assert.Empty((await app.SyncAfter(TimeSpan.FromHours(1))).Alerts);
    }

    [Fact]
    public async Task AWarningThatIsTurnedOffIsNotListed()
    {
        var id = await ConnectX();
        async Task<List<string>> Listed()
        {
            var dashboard = await app.Dashboard();
            return [.. dashboard.WarningsOf(Assert.Single(dashboard.Connections)).Select(warning => warning.What)];
        }
        Assert.Equal(["The balance is low", "X rejected the saved token", "Something stopped updating"], await Listed());
        await app.Get<ConnectionService>().WarnBelow(id, 0, default);
        Assert.Equal(["X rejected the saved token", "Something stopped updating"], await Listed());
    }

    [Fact]
    public async Task ASourceThatStoppedIsToldOnce()
    {
        await ConnectX();
        Refuse();
        Assert.Equal(["X balance last updated yesterday, 10:00 AM."], await NewsOver(5));
    }

    [Fact]
    public async Task WhatTheAppTriesAgainByItselfIsNotNews()
    {
        await ConnectX();
        app.Providers.IsOffline = true;
        Assert.Empty(await NewsOver(2));
        app.Providers.IsOffline = false;
        app.Providers.Answer("/2/usage/credits", "", HttpStatusCode.BadGateway);
        Assert.Empty(await NewsOver(2));
        Assert.Equal("X is temporarily unavailable.", Assert.Single((await app.Dashboard()).Alerts).Title);
    }
}
