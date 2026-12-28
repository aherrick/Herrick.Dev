using System.Net;
using System.Security.Cryptography;
using Herrick.Dev.Services;

namespace Herrick.Dev.Tests;

/// <summary>What the user is notified about. Today is December 15, 2026.</summary>
public sealed class NewsTests : IAsyncDisposable
{
    readonly TestApp app = new();

    public ValueTask DisposeAsync() => app.DisposeAsync();

    async Task<List<string>> NewsAfter(TimeSpan time) =>
        [.. app.Get<News>().Take((await app.SyncAfter(time)).Alerts).Select(alert => alert.Title)];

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

    Task ConnectX()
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
    public async Task WhatIsMutedStaysOutOfTheWayUntilItGoesAwayOrIsUnmuted()
    {
        await ConnectX();
        Credits(4);
        await NewsAfter(TimeSpan.FromHours(1));
        var alert = Assert.Single((await app.Dashboard()).Alerts);
        await app.Get<DashboardService>().Mute(alert, true);
        // A second click changes nothing.
        await app.Get<DashboardService>().Mute(alert, true);
        var dashboard = await app.Dashboard();
        Assert.Empty(dashboard.Alerts);
        Assert.Equal("X has $4.00 left.", Assert.Single(dashboard.Muted).Title);

        // It's about the balance, whatever that is.
        await app.Restart();
        Credits(3);
        Assert.Empty(await NewsAfter(TimeSpan.FromHours(1)));
        Assert.Equal("X has $3.00 left.", Assert.Single((await app.Dashboard()).Muted).Title);
        await app.Start();
        Assert.Contains("Nothing needs attention 1 muted until it goes away ! X has $3.00 left. That's under your $5.00 warning.", await app.Read("/"));

        await app.Get<DashboardService>().Mute(alert, false);
        Assert.Empty((await app.Dashboard()).Muted);
        Assert.Equal(["X has $3.00 left."], await NewsAfter(TimeSpan.Zero));
        Assert.Contains("Needs attention ! X has $3.00 left.", await app.Read("/"));

        // Once there was enough again, running low is new.
        await app.Get<DashboardService>().Mute(alert, true);
        Assert.Empty(await NewsAfter(TimeSpan.FromHours(1)));
        Credits(25);
        Assert.Empty(await NewsAfter(TimeSpan.FromHours(1)));
        Credits(2);
        Assert.Equal(["X has $2.00 left."], await NewsAfter(TimeSpan.FromHours(1)));
    }

    [Fact]
    public async Task AMuteOutlastsBeingOffline()
    {
        await ConnectX();
        void Refuse() => app.Providers.Answer("/2/usage/credits", """{"detail":"Not in your plan"}""", HttpStatusCode.Forbidden);
        Refuse();
        await app.Get<DashboardService>().Mute(Assert.Single((await app.SyncAfter(TimeSpan.FromHours(1))).Alerts), true);
        app.Providers.IsOffline = true;
        Assert.Equal("This PC is offline.", Assert.Single((await app.SyncAfter(TimeSpan.FromHours(1))).Alerts).Title);
        app.Providers.IsOffline = false;
        Assert.Empty(await NewsAfter(TimeSpan.FromHours(1)));
        Assert.Equal("X balance last updated 10:00 AM.", Assert.Single((await app.Dashboard()).Muted).Title);

        Credits(20);
        Assert.Empty((await app.SyncAfter(TimeSpan.FromHours(1))).Muted);
        Refuse();
        Assert.Equal(["X balance last updated 2:00 PM."], await NewsAfter(TimeSpan.FromHours(1)));
    }

    [Fact]
    public async Task ASourceThatStoppedIsToldOnce()
    {
        await ConnectX();
        app.Providers.Answer("/2/usage/credits", """{"detail":"Not in your plan"}""", HttpStatusCode.Forbidden);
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
