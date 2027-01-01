using System.Collections.Concurrent;
using System.Net;
using System.Text.RegularExpressions;
using Herrick.Dev.Data;
using Herrick.Dev.Providers;
using Herrick.Dev.Services;

namespace Herrick.Dev.Tests;

/// <summary>When sources are asked, and what happens when that fails.</summary>
public sealed partial class SyncTests : IAsyncDisposable
{
    readonly TestApp app = new();

    public SyncTests()
    {
        app.Providers.Answer("api.github.com/user", """{"id":42,"login":"ada"}""");
        app.Providers.Answer("/user/repos", """
            [{"id":1,"full_name":"ada/site","html_url":"https://github.com/ada/site","archived":false,"pushed_at":"2026-12-14T20:00:00Z"}]
            """);
        app.Providers.Answer("/actions/workflows", """{"workflows":[]}""");
        app.Providers.Answer("/settings/billing/usage", """{"usageItems":[]}""");
        app.Providers.AnswerNoNews();
        app.Providers.Answer("brightdata.com/status", """{"customer":"example"}""");
        app.Providers.Answer("/customer/balance", """{"balance":50}""");
        app.Providers.Answer("/costs/export/json", "{}");
    }

    public ValueTask DisposeAsync() => app.DisposeAsync();

    Task<int> ConnectGitHub() => app.Connect("github", new());

    Task<int> ConnectBrightData() => app.Connect("brightdata", new() { Secrets = new() { ["ApiKey"] = "bright-key" } });

    [Fact]
    public async Task ANewInstallationAsksNobodyAnything()
    {
        await app.Start();
        await app.SyncAfter(TimeSpan.FromDays(1));
        Assert.Empty(app.Providers.Requests);
    }

    [Fact]
    public async Task WhatCameDueWhileTheAppWasClosedSyncsWhenItOpens()
    {
        await ConnectGitHub();
        await app.Restart();
        app.Time.Now += TimeSpan.FromDays(1);
        app.Providers.Requests.Clear();
        var synced = new TaskCompletionSource();
        app.Get<SyncService>().Changed += () =>
        {
            // It also says so when it starts.
            if (app.Providers.Requests.Count > 0)
            {
                synced.TrySetResult();
            }
        };
        await app.Start();
        await synced.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }

    [GeneratedRegex("""<h2>\s*<button [^>]*>\s*<svg.*?</svg>\s*<span>([^<]*)</span>(?:(?!<h2>).)*?class="icon" title="Checking""", RegexOptions.Singleline)]
    private static partial Regex Turning();

    // The cards whose arrow turns, as somebody who opens the page now sees them.
    string CardsBeingRefreshed()
    {
        using var http = new HttpClient();
        using var page = new StreamReader(http.Send(new(HttpMethod.Get, app.Url)).Content.ReadAsStream());
        return string.Join(", ", Turning().Matches(page.ReadToEnd()).Select(card => card.Groups[1].Value));
    }

    [Fact]
    public async Task ACardShowsThatItIsBeingRefreshedUntilWhatIsOnItIsBack()
    {
        var seen = new ConcurrentQueue<string>();
        void Watch(string address, string answer) => app.Providers.Answer(address, (_, _) =>
        {
            seen.Enqueue(CardsBeingRefreshed());
            return FakeProviders.Json(answer);
        });
        // With a plan, there's a card for its minutes too.
        Watch("api.github.com/user", """{"id":42,"login":"ada","plan":{"name":"free"}}""");
        Watch("/user/repos", "[]");
        Watch("/settings/billing/usage", """{"usageItems":[]}""");
        await app.Start();
        await ConnectGitHub();
        seen.Clear();
        await app.Get<SyncService>().Sync((_, _) => true, default);
        // The builds are first. What GitHub charges is on two cards.
        Assert.Equal(["Spending, GitHub Actions minutes, GitHub", "Spending, GitHub Actions minutes"], seen.Distinct());
        Assert.Empty(CardsBeingRefreshed());
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.BadGateway)]
    // The rest isn't asked for then.
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task NoCardKeepsWaitingForWhatWentWrong(HttpStatusCode status)
    {
        await ConnectBrightData();
        await app.Start();
        var seen = "";
        app.Providers.Answer("/customer/balance", (_, _) =>
        {
            seen = CardsBeingRefreshed();
            return FakeProviders.Json("""{"balance":50}""", status);
        });
        await app.Get<SyncService>().Sync((_, _) => true, default);
        Assert.Equal(("Spending", ""), (seen, CardsBeingRefreshed()));
    }

    [Fact]
    public async Task EachSourceKeepsItsOwnSchedule()
    {
        await ConnectBrightData();
        app.Providers.Requests.Clear();
        await app.SyncAfter(TimeSpan.FromMinutes(59));
        Assert.Empty(app.Providers.Requests);
        await app.SyncAfter(TimeSpan.FromMinutes(1));
        Assert.Equal(["https://api.brightdata.com/customer/balance"], app.Providers.Requests);
        await app.SyncAfter(TimeSpan.FromHours(23));
        Assert.Contains("https://api.brightdata.com/costs/export/json", app.Providers.Requests);
    }

    [Fact]
    public async Task ANewMonthIsAskedForAsSoonAsItBegins()
    {
        await ConnectBrightData();
        // The morning of December 31.
        await app.SyncAfter(TimeSpan.FromDays(16));
        async Task<IEnumerable<string>> Asked(TimeSpan time)
        {
            app.Providers.Requests.Clear();
            await app.SyncAfter(time);
            return app.Providers.Requests.Select(url => url["https://api.brightdata.com/".Length..]);
        }
        // A minute to midnight, and then midnight.
        Assert.Equal(["customer/balance"], await Asked(new(13, 59, 0)));
        Assert.Equal(["customer/balance", "costs/export/json"], await Asked(TimeSpan.FromMinutes(1)));
        // There's more to tell by 10:00 AM, when it's asked every day.
        Assert.Equal(["customer/balance"], await Asked(new(9, 59, 0)));
        Assert.Equal(["costs/export/json"], await Asked(TimeSpan.FromMinutes(1)));
        Assert.Equal(["customer/balance"], await Asked(new(23, 59, 0)));
        Assert.Equal(["costs/export/json"], await Asked(TimeSpan.FromMinutes(1)));
    }

    [Fact]
    public async Task TheUsualTimeStaysWhenANewMonthCantBeAskedForAtFirst()
    {
        static Snapshot Spending(Dashboard dashboard) => dashboard.Connections[0].Snapshots.Single(snapshot => snapshot.Source == "spending");
        await ConnectBrightData();
        // The morning of December 31.
        var before = Spending(await app.SyncAfter(TimeSpan.FromDays(16))).SucceededAt.Value;
        app.Providers.IsOffline = true;
        await app.SyncAfter(TimeSpan.FromHours(14));
        app.Providers.IsOffline = false;
        var snapshot = Spending(await app.SyncAfter(TimeSpan.FromMinutes(1)));
        Assert.Equal((app.Time.Now, before.AddDays(1)), (snapshot.SucceededAt, snapshot.NextAttemptAt));
    }

    [Fact]
    public async Task RetriesWaitLongerEachTimeUntilOneWorks()
    {
        await ConnectGitHub();
        app.Providers.Answer("/user/repos", "", HttpStatusCode.BadGateway);
        var waits = new List<double>();
        var wait = TimeSpan.FromMinutes(5);
        for (var attempt = 0; attempt < 5; attempt++)
        {
            wait = (await app.SyncAfter(wait)).Connections[0].Snapshots[0].NextAttemptAt - app.Time.Now;
            waits.Add(wait.TotalMinutes);
        }
        // Never longer than the usual five minutes.
        Assert.Equal([1, 2, 4, 5, 5], waits);

        app.Providers.Answer("/user/repos", "[]");
        var snapshot = (await app.SyncAfter(wait)).Connections[0].Snapshots[0];
        Assert.Equal((Problem.None, null, 0), (snapshot.Problem, snapshot.Error, snapshot.Failures));
    }

    [Fact]
    public async Task AProviderThatAsksForMoreTimeGetsIt()
    {
        await ConnectGitHub();
        app.Providers.Answer("/user/repos", (_, _) =>
        {
            var response = FakeProviders.Json("", HttpStatusCode.TooManyRequests);
            response.Headers.Add("Retry-After", "900");
            return response;
        });
        var dashboard = await app.SyncAfter(TimeSpan.FromMinutes(5));
        Assert.Equal(app.Time.Now.AddMinutes(15), dashboard.Connections[0].Snapshots[0].NextAttemptAt);
    }

    [Theory]
    [InlineData("<html>Welcome to the hotel's Wi-Fi</html>")]
    [InlineData("{}")]
    public async Task AnAnswerThatMakesNoSenseIsAFailureAndNotAnEmptyList(string answer)
    {
        await ConnectGitHub();
        app.Providers.Answer("/user/repos", answer);
        var dashboard = await app.SyncAfter(TimeSpan.FromMinutes(5));
        Assert.Single(dashboard.Repos);
        Assert.Equal("Notifications and spending are current. GitHub sent an answer Herrick.Dev doesn't understand.", Assert.Single(dashboard.Alerts).Detail);
    }

    [Theory]
    // One is the GitHub CLI's, the other is in the settings file.
    [InlineData("/user/repos", FakeCli.GitHubToken)]
    [InlineData("/customer/balance", "bright-key")]
    public async Task ACredentialAProviderRepeatsIsNeverSavedOrLogged(string address, string credential)
    {
        await ConnectGitHub();
        await ConnectBrightData();
        app.Providers.Answer(address, $$"""{"message":"The token {{credential}} may not do this"}""", HttpStatusCode.Forbidden);
        var dashboard = await app.SyncAfter(TimeSpan.FromHours(1));
        Assert.Equal("The token [redacted] may not do this",
            Assert.Single(dashboard.Connections.SelectMany(connection => connection.Snapshots), snapshot => snapshot.Problem != Problem.None).Error);
        app.Providers.Answer(address, (_, _) => throw new InvalidOperationException($"Failed with {credential}"));
        await app.SyncAfter(TimeSpan.FromDays(1));
        var files = app.EverythingElseOnDisk();
        Assert.Contains("Failed with [redacted]", files);
        Assert.DoesNotContain(credential, files);
    }

    [Fact]
    public async Task OneSourceOfManyFailingLeavesTheOthersAlone()
    {
        await ConnectGitHub();
        app.Providers.Answer("/costs/export/json", """{"message":"This key can't read billing"}""", HttpStatusCode.Forbidden);
        await ConnectBrightData();
        var dashboard = await app.Dashboard();
        Assert.Equal("Bright Data spending has never synced.", Assert.Single(dashboard.Alerts).Title);
        Assert.Equal(50, Assert.Single(dashboard.Balances).Amount.Amount);
        Assert.Single(dashboard.Repos);
    }

    [Fact]
    public async Task ReleaseChangesAreRemembered()
    {
        app.Providers.Answer("/v1/apps?", """{"data":[{"id":"1","attributes":{"name":"Tides"}}]}""");
        app.Providers.Answer("/v1/certificates", """{"data":[]}""");
        app.Providers.Answer("/v1/profiles", """{"data":[]}""");
        app.Providers.Answer("/v1/builds", """{"data":[]}""");
        app.Providers.Answer("/customerReviews", """{"data":[]}""");
        void Version(string state) => app.Providers.Answer("/appStoreVersions", $$$"""
            {"data":[{"id":"v","attributes":{"platform":"IOS","versionString":"1.0","appVersionState":"{{{state}}}","createdDate":"2026-12-01T00:00:00Z"}}]}
            """);
        Version("WAITING_FOR_REVIEW");
        using var key = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        await app.Connect("apple", new()
        {
            Settings = new() { ["IssuerId"] = "11111111-2222-3333-4444-555555555555", ["KeyId"] = "TESTKEY123" },
            Secrets = new() { ["PrivateKey"] = key.ExportPkcs8PrivateKeyPem() }
        });
        // While it's in review, it's checked every ten minutes instead of every hour.
        await app.SyncAfter(TimeSpan.FromMinutes(10));
        Version("IN_REVIEW");
        await app.SyncAfter(TimeSpan.FromMinutes(10));
        Version("READY_FOR_DISTRIBUTION");
        var dashboard = await app.SyncAfter(TimeSpan.FromMinutes(10));
        Assert.Equal([(ReleaseState.Live, "1.0", null), (ReleaseState.InReview, null, "1.0")],
            dashboard.Releases.Select(change => (change.State, change.Live, change.Next)));
        // Those of an account that's gone don't show.
        await app.Get<ConnectionService>().Disconnect(dashboard.Connections[0].Id, default);
        Assert.Empty((await app.Dashboard()).Releases);
    }
}
