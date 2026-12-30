using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Herrick.Dev.Providers;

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
        string[] others = ["azure", "github", "apple", "google", "brightdata", "websites"];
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

    [GeneratedRegex("<symbol id=\"([^\"]*)\"")]
    private static partial Regex Drawn();

    [GeneratedRegex("(?:<Icon Name=|\\bIcon=|\\bicon: )\"([^\"@]+)\"")]
    private static partial Regex Used();

    // In the code, as no page has every card.
    [Fact]
    public async Task EveryCardHasAnIcon()
    {
        var folder = Path.GetFullPath("../../Herrick.Dev/Components", ThisFile());
        var pages = Directory.GetFiles(folder, "*.razor", SearchOption.AllDirectories).Select(File.ReadAllText).ToList();
        // The title of a card that folds is a button, which has it.
        Assert.All(pages, page => Assert.DoesNotMatch("<h2(?!>(\\s*<button [^<]*class=\"fold\"[^<]*)?<(Icon|Badge) )", page));
        var drawn = Drawn().Matches(await http.GetStringAsync($"{app.Url}/icons.svg")).Select(icon => icon.Groups[1].Value);
        var used = pages.SelectMany(page => Used().Matches(page)).Select(icon => icon.Groups[1].Value);
        var logos = app.Get<IEnumerable<Provider>>().Select(provider => provider.Id);
        Assert.Equal(drawn.Except(logos).Order(), used.Distinct().Order());
    }

    [Fact]
    public async Task EveryPageOpensAndNoneGivesAwayAKey()
    {
        var id = await ConnectX();
        string[] pages = ["/", "/connections", $"/connections/{id}", $"/connections/{id}/reconnect",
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

    [Fact]
    public async Task StylesAndScriptsAreServed()
    {
        Assert.Contains("--accent", await http.GetStringAsync($"{app.Url}/herrick.css"));
        Assert.Contains(".chart", await http.GetStringAsync($"{app.Url}/app.css"));
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync($"{app.Url}/_framework/blazor.web.js")).StatusCode);
    }

    // Only a PC with the code of both apps, in folders next to each other, can compare them.
    [Fact]
    public void TheStylesSharedWithHerrickAIAreTheSameThere()
    {
        var repository = Path.GetFullPath("../..", ThisFile());
        var theirs = Path.Combine(repository, "../Herrick.AI/Herrick.AI.Desktop/Dashboard/herrick.css");
        Assert.SkipUnless(File.Exists(theirs), "Herrick.AI's code isn't in the folder next to this one's.");
        Assert.Equal(File.ReadAllText(theirs), File.ReadAllText(Path.Combine(repository, "Herrick.Dev/wwwroot/herrick.css")), ignoreLineEndingDifferences: true);
    }

    static string ThisFile([CallerFilePath] string path = null) => path;
}
