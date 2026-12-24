using System.Net;
using System.Net.NetworkInformation;
using System.Text.RegularExpressions;
using Herrick.Dev.Data;
using Herrick.Dev.Providers;
using Microsoft.EntityFrameworkCore;

namespace Herrick.Dev.Tests;

/// <summary>What the running app answers, and to whom.</summary>
public sealed partial class ServerTests : IAsyncLifetime
{
    const string Secret = "x-bearer-token-nobody-should-see";

    readonly TestApp app = new("--urls", "http://0.0.0.0:0");
    readonly HttpClient http = new(new HttpClientHandler { AllowAutoRedirect = false });

    public async ValueTask InitializeAsync()
    {
        app.Providers.Answer("/2/usage/tweets", """{"data":{"project_id":"1234"}}""");
        app.Providers.Answer("/2/usage/credits", """{"data":{"total_balance":20}}""");
        await app.Start();
    }

    public ValueTask DisposeAsync()
    {
        http.Dispose();
        return app.DisposeAsync();
    }

    Task<int> ConnectX() => app.Connect("x", new() { Secrets = new() { ["BearerToken"] = Secret } });

    [GeneratedRegex("<a [^>]*href=\"([^\"]*)\"")]
    private static partial Regex Links();

    async Task<string[]> LinksOn(string page) => [.. Links().Matches(await http.GetStringAsync(app.Url + page)).Select(link => link.Groups[1].Value)];

    [Fact]
    public void ItOnlyListensOnThisPc()
    {
        var listeners = IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Where(end => end.Port == app.Port).ToList();
        Assert.NotEmpty(listeners);
        // Even when it's told to listen everywhere.
        Assert.All(listeners, end => Assert.True(IPAddress.IsLoopback(end.Address), $"{end}"));
    }

    [Fact]
    public async Task RequestsForAnotherNameAreRefused()
    {
        var request = new HttpRequestMessage(HttpMethod.Get, app.Url) { Headers = { Host = $"rebound.example:{app.Port}" } };
        Assert.Equal(HttpStatusCode.BadRequest, (await http.SendAsync(request)).StatusCode);
    }

    [Theory]
    [InlineData("https://elsewhere.example", HttpStatusCode.Forbidden)]
    [InlineData("null", HttpStatusCode.Forbidden)]
    [InlineData(null, HttpStatusCode.OK)]
    public async Task OtherSitesCannotSendRequestsHere(string origin, HttpStatusCode expected)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"{app.Url}/_blazor/negotiate?negotiateVersion=1");
        request.Headers.Add("Origin", origin ?? app.Url);
        Assert.Equal(expected, (await http.SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task TheFirstScreenHasOneThingToDo()
    {
        // The name leads back here, and the last one is part of an error message that's hidden until it's needed.
        Assert.Equal(["/", "/connections", "."], await LinksOn("/"));
        Assert.DoesNotContain("<button", await http.GetStringAsync(app.Url));
    }

    [Fact]
    public async Task ConnectionsListsWhatIsConnectedThenWhatIsNot()
    {
        var id = await ConnectX();
        string[] others = ["azure", "github", "apple", "googleplay", "googlecloud", "brightdata", "websites"];
        Assert.Equal([$"/connections/{id}", .. others.Select(provider => $"/connections/add/{provider}")],
            (await LinksOn("/connections")).Where(link => link.StartsWith("/connections/")));
        // It's the only page that does.
        Assert.DoesNotContain(await LinksOn("/"), link => link.StartsWith("/connections/"));
    }

    [Fact]
    public async Task EveryProviderHasALogo()
    {
        var logos = await http.GetStringAsync($"{app.Url}/icons.svg");
        Assert.All(app.Get<IEnumerable<Provider>>(), provider => Assert.Contains($"<symbol id=\"{provider.Id}\"", logos));
    }

    [Fact]
    public async Task EveryPageOpensAndNoneGivesAwayAKey()
    {
        var id = await ConnectX();
        await using (var db = await app.Get<IDbContextFactory<AppDb>>().CreateDbContextAsync())
        {
            db.ManualEntries.Add(new() { Name = "Membership", Amount = 99, Date = new(2027, 2, 1), Repeats = Repeats.Yearly });
            await db.SaveChangesAsync();
        }
        string[] pages = ["/", "/connections", $"/connections/{id}", $"/connections/{id}/reconnect", "/expenses",
            .. app.Get<IEnumerable<Provider>>().Where(provider => provider.Id != "x").Select(provider => $"/connections/add/{provider.Id}")];
        foreach (var page in pages)
        {
            var response = await http.GetAsync(app.Url + page);
            var html = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode && html.Contains("<h1"), $"{page} answered {response.StatusCode}");
            Assert.DoesNotContain(Secret, html);
            // Razor takes code that's stuck to a word for an email address, and shows it.
            Assert.DoesNotContain("@if", html);
        }
    }

    [Fact]
    public async Task AddingWhatIsConnectedMeansChangingIt()
    {
        var id = await ConnectX();
        var response = await http.GetAsync($"{app.Url}/connections/add/x");
        Assert.Equal((HttpStatusCode.Redirect, $"{app.Url}/connections/{id}/reconnect"), (response.StatusCode, response.Headers.Location.ToString()));
    }

    [Theory]
    [InlineData("/nothing")]
    [InlineData("/connections/99")]
    [InlineData("/connections/99/reconnect")]
    [InlineData("/connections/add/nobody")]
    public async Task WhatDoesNotExistIsNotFound(string page)
    {
        var response = await http.GetAsync(app.Url + page);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Contains("There's nothing here", WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync()));
    }

    [Theory]
    [InlineData("state=made-up&code=1")]
    [InlineData("state=made-up&error=access_denied&error_description=No")]
    [InlineData("")]
    public async Task AMadeUpSignInGoesNowhere(string query)
    {
        var response = await http.GetAsync($"{app.Url}/oauth/callback?{query}");
        Assert.Equal((HttpStatusCode.Redirect, "/connections/add/azure"), (response.StatusCode, response.Headers.Location.ToString()));
        Assert.Empty(app.Providers.Requests);
    }

    [Fact]
    public async Task StylesAndScriptsAreServed()
    {
        Assert.Contains("--accent", await http.GetStringAsync($"{app.Url}/app.css"));
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync($"{app.Url}/_framework/blazor.web.js")).StatusCode);
    }
}
