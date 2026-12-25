using System.Net;
using Herrick.Dev.Data;
using Herrick.Dev.Services;
using Microsoft.EntityFrameworkCore;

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

    async Task Add(params ManualEntry[] entries)
    {
        await using var db = await app.Get<IDbContextFactory<AppDb>>().CreateDbContextAsync();
        db.ManualEntries.AddRange(entries);
        await db.SaveChangesAsync();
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
        await Add(new() { Name = "example.io", Date = new(2027, 1, 20) }, new() { Name = "example.io", Date = new(2027, 1, 22) },
            new() { Name = "Membership", Date = new(2020, 12, 24), Amount = 99, Repeats = Repeats.Yearly });
        // Two with the same name are both worth telling.
        Assert.Equal(["Membership is due in 7 days.", "example.io expires in 30 days.", "example.io expires in 30 days.", "example.io expired yesterday.",
            "example.io expired yesterday."], await NewsOver(45));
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
