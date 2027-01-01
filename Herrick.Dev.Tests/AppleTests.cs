using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Herrick.Dev.Data;
using Herrick.Dev.Providers;
using Herrick.Dev.Services;

namespace Herrick.Dev.Tests;

public sealed class AppleTests : IAsyncDisposable
{
    readonly TestApp app = new();
    readonly ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    public AppleTests()
    {
        app.Providers.Answer("/v1/apps?", """{"data":[{"id":"1","attributes":{"name":"Tides","bundleId":"com.example.tides"}}]}""");
        app.Providers.Answer("/v1/certificates", """
            {"data":[{"attributes":{"displayName":"Example Inc","certificateType":"IOS_DISTRIBUTION","expirationDate":"2027-01-04T12:00:00Z"}}]}
            """);
        app.Providers.Answer("/v1/profiles", """{"data":[{"attributes":{"name":"Tides store","expirationDate":"2027-06-01T12:00:00Z"}}]}""");
        app.Providers.Answer("/v1/builds?filter[app]=1&sort=-uploadedDate", """
            {"data":[{"attributes":{"iconAssetToken":{"templateUrl":"https://example.mzstatic.com/tides.png/{w}x{h}bb.{f}","width":120,"height":120}}}]}
            """);
        app.Providers.Answer("example.mzstatic.com", (_, _) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(LogoTests.Icon()) });
        Versions(("1.0", "READY_FOR_DISTRIBUTION"));
        Reviews();
    }

    public async ValueTask DisposeAsync()
    {
        key.Dispose();
        await app.DisposeAsync();
    }

    Access Access(string file = null) => new()
    {
        Settings = new() { ["IssuerId"] = "11111111-2222-3333-4444-555555555555", ["KeyId"] = "TESTKEY123" },
        Secrets = new() { ["PrivateKey"] = file ?? key.ExportPkcs8PrivateKeyPem() }
    };

    // The oldest first, each created a day after the one before.
    void Versions(params (string Number, string State)[] versions) => Versions(null, versions);

    // The day the newest version's rollout is on, if it has one.
    void Versions(int? day, params (string Number, string State)[] versions) => VersionsOf(1, day, versions);

    void VersionsOf(int id, int? day, params (string Number, string State)[] versions) => app.Providers.Answer($"/v1/apps/{id}/appStoreVersions", JsonSerializer.Serialize(new
    {
        data = versions.Select((version, index) => new
        {
            id = version.Number,
            attributes = new
            {
                platform = "IOS",
                versionString = version.Number,
                appVersionState = version.State,
                appStoreState = version.State,
                createdDate = $"2026-12-{index + 1:00}T00:00:00Z"
            },
            relationships = new { appStoreVersionPhasedRelease = new { data = new { id = $"phase-{index}" } } }
        }),
        included = day is null ? [] : new[] { new { id = $"phase-{versions.Length - 1}", attributes = new { phasedReleaseState = "ACTIVE", currentDayNumber = day } } }
    }));

    void Reviews(params (string Id, int Stars, string Title, string Text, string At)[] reviews) => app.Providers.Answer("/customerReviews", (request, _) =>
    {
        // Those with a reply are left out.
        Assert.Equal("?exists[publishedResponse]=false&sort=-createdDate&limit=50", Uri.UnescapeDataString(request.RequestUri.Query));
        return FakeProviders.Json(JsonSerializer.Serialize(new
        {
            data = reviews.Select(review => new
            {
                id = review.Id,
                attributes = new { rating = review.Stars, title = review.Title, body = review.Text, reviewerNickname = "SurferJane", createdDate = review.At, territory = "USA" }
            })
        }));
    });

    async Task<AppRelease> Release()
    {
        await app.Connect("apple", Access());
        return Assert.Single((await app.Dashboard()).Apps).Item;
    }

    // JSON has no way to break a line inside a text, so a key typed in there is one long line.
    [Theory]
    [InlineData("\\n")]
    [InlineData(" ")]
    [InlineData("")]
    public async Task AKeyInTheSettingsFileMayBeOnOneLine(string lineBreak)
    {
        app.FillIn("Apple", $$"""
            {"IssuerId":"11111111-2222-3333-4444-555555555555","KeyId":"TESTKEY123","PrivateKey":"{{key.ExportPkcs8PrivateKeyPem().ReplaceLineEndings(lineBreak)}}"}
            """);
        Assert.Equal("Tides", Assert.Single((await app.SyncAfter(TimeSpan.FromSeconds(15))).Apps).Item.Name);
    }

    [Fact]
    public async Task ChoicesSurviveANewKey()
    {
        var access = Access();
        access.Tracked = ["1"];
        var id = await app.Connect("apple", access);
        app.FillIn("Apple", $$"""
            {"IssuerId":"11111111-2222-3333-4444-555555555555","KeyId":"RENEWED123","PrivateKey":"{{key.ExportPkcs8PrivateKeyPem().ReplaceLineEndings(" ")}}"}
            """);
        await app.SyncAfter(TimeSpan.FromSeconds(15));
        var connection = Assert.Single((await app.Dashboard()).Connections);
        Assert.Equal((id, "RENEWED123"), (connection.Id, connection.Settings["KeyId"]));
        Assert.Equal(["1"], connection.Tracked);
    }

    [Theory]
    [InlineData("WAITING_FOR_REVIEW", ReleaseState.WaitingForReview)]
    [InlineData("IN_REVIEW", ReleaseState.InReview)]
    [InlineData("REJECTED", ReleaseState.Rejected)]
    [InlineData("METADATA_REJECTED", ReleaseState.Rejected)]
    [InlineData("PENDING_DEVELOPER_RELEASE", ReleaseState.Approved)]
    [InlineData("PENDING_APPLE_RELEASE", ReleaseState.Processing)]
    [InlineData("PREPARE_FOR_SUBMISSION", ReleaseState.Draft)]
    public async Task ThePendingVersionIsShownBesideTheLiveOne(string state, ReleaseState expected)
    {
        Versions(("0.9", "REPLACED_WITH_NEW_VERSION"), ("1.0", "READY_FOR_DISTRIBUTION"), ("1.1", state));
        var release = await Release();
        Assert.Equal(("Tides", "iOS App Store", "1.0", "1.1", expected), (release.Name, release.Store, release.Live, release.Next, release.State));
    }

    [Fact]
    public async Task AnAbandonedVersionIsNotPending()
    {
        Versions(("1.0", "DEVELOPER_REJECTED"), ("1.1", "READY_FOR_DISTRIBUTION"));
        var release = await Release();
        Assert.Equal(("1.1", null, ReleaseState.Live), (release.Live, release.Next, release.State));
    }

    [Theory]
    [InlineData(true, "READY_FOR_DISTRIBUTION")]
    // The live one stays there until the next one replaces it.
    [InlineData(true, "READY_FOR_DISTRIBUTION", "REJECTED")]
    [InlineData(false, "IN_REVIEW")]
    [InlineData(false, "REMOVED_FROM_SALE")]
    public async Task TheStoreLinksToAnAppThatIsThere(bool isThere, params string[] states)
    {
        Versions([.. states.Select((state, index) => ($"1.{index}", state))]);
        Assert.Equal(isThere ? "https://apps.apple.com/app/id1" : null, (await Release()).Listing);
        await app.Start();
        using var http = new HttpClient();
        Assert.Contains(isThere ? "<a href=\"https://apps.apple.com/app/id1\" target=\"_blank\" rel=\"noreferrer\">iOS App Store</a>" : "<td>iOS App Store</td>",
            await http.GetStringAsync(app.Url));
    }

    [Fact]
    public async Task APhasedReleaseSaysWhichDayItIsOn()
    {
        Versions(3, ("1.0", "REPLACED_WITH_NEW_VERSION"), ("1.1", "READY_FOR_DISTRIBUTION"));
        var release = await Release();
        Assert.Equal(("1.1", ReleaseState.RollingOut, "day 3 of 7"), (release.Live, release.State, release.Detail));
    }

    [Theory]
    [InlineData(null, "https://example.mzstatic.com/tides.png/64x64bb.png")]
    // Nothing was uploaded yet, or Apple is still working on it.
    [InlineData("""{"data":[]}""", null)]
    [InlineData("""{"data":[{"attributes":{"iconAssetToken":null}}]}""", null)]
    public async Task TheIconIsTheOneInTheNewestBuild(string builds, string expected)
    {
        if (builds is not null)
        {
            app.Providers.Answer("/v1/builds", builds);
        }
        Assert.Equal(expected, (await Release()).Icon);
    }

    [Fact]
    public async Task TheLogoIsCutOutOnceForEveryIcon()
    {
        Assert.StartsWith("data:image/png;base64,", (await Release()).Logo);
        await app.SyncAfter(TimeSpan.FromHours(1));
        Assert.Single(app.Providers.Requests, url => url.Contains("mzstatic.com"));

        app.Providers.Answer("/v1/builds", """{"data":[{"attributes":{"iconAssetToken":{"templateUrl":"https://example.mzstatic.com/new.png/{w}x{h}bb.{f}"}}}]}""");
        await app.SyncAfter(TimeSpan.FromHours(1));
        Assert.Contains("https://example.mzstatic.com/new.png/512x512bb.png", app.Providers.Requests);
    }

    [Theory]
    [InlineData("", HttpStatusCode.NotFound)]
    [InlineData("not a picture", HttpStatusCode.OK)]
    public async Task ReleasesDoNotWaitForALogo(string icon, HttpStatusCode status)
    {
        app.Providers.Answer("example.mzstatic.com", icon, status);
        var release = await Release();
        Assert.Equal(("1.0", null), (release.Live, release.Logo));
        Assert.NotNull(release.Icon);
    }

    [Fact]
    public async Task AnAppWithoutVersionsStillHasARow()
    {
        Versions();
        Assert.Equal((null, null, ReleaseState.None), await Release() is var release ? (release.Live, release.Next, release.State) : default);
    }

    [Fact]
    public async Task WhatIsOnItsWayComesFirstAndDraftsLast()
    {
        app.Providers.Answer("/v1/apps?", """
            {"data":[{"id":"1","attributes":{"name":"Tides - Surf Forecast"}},{"id":"2","attributes":{"name":"Atlas"}},
                     {"id":"3","attributes":{"name":"Harbor"}},{"id":"4","attributes":{"name":"Reef"}}]}
            """);
        app.Providers.Answer("/v1/builds", """{"data":[]}""");
        VersionsOf(1, null, ("1.0", "READY_FOR_DISTRIBUTION"), ("1.1", "IN_REVIEW"));
        VersionsOf(2, null, ("0.1", "PREPARE_FOR_SUBMISSION"));
        // Something can always be drafted for the next version.
        VersionsOf(3, null, ("2.0", "READY_FOR_DISTRIBUTION"), ("2.1", "PREPARE_FOR_SUBMISSION"));
        VersionsOf(4, null, ("1.0", "WAITING_FOR_REVIEW"));
        await app.Connect("apple", Access());
        await app.Start();
        Assert.Contains("App Store Version Status Reef iOS App Store 1.0 … Waiting for review Tides iOS App Store 1.0 → 1.1 … In review Harbor iOS App Store 2.0 → 2.1 – Draft Atlas iOS App Store 0.1 – Draft", await app.Read("/"));
        await app.Get<DashboardService>().Fold("Apps", isOpen: false);
        Assert.Contains("Apps Updated 10:00 AM … 1 waiting for review … 1 in review – 2 drafts", await app.Read("/"));
    }

    [Fact]
    public async Task WhatCustomersWriteIsInfo()
    {
        app.Providers.Answer("/v1/apps?", """{"data":[{"id":"1","attributes":{"name":"Tides - Surf Forecast"}},{"id":"2","attributes":{"name":"Atlas"}}]}""");
        Reviews(("a", 5, "Works great", "I check it every morning.\nCould use a dark mode.", "2026-12-15T06:30:00-08:00"), ("b", 1, "Crashes", null, "2026-11-20T12:00:00Z"));
        var access = Access();
        access.Tracked = ["1"];
        await app.Connect("apple", access);
        const string Address = "https://appstoreconnect.apple.com/apps/1/distribution/activity/ios/ratingsResponses";
        Assert.Equal(
            [
                ("Tides got a 5-star review: Works great", "From SurferJane, 9:30 AM: “I check it every morning.\nCould use a dark mode.” This goes away when you reply, or after 30 days.",
                    "Open reviews", Address, "if the customer changes it"),
                ("Tides got a 1-star review: Crashes", "From SurferJane, Nov 20. This goes away when you reply, or after 30 days.", "Open reviews", Address, "if the customer changes it")
            ],
            (await app.Dashboard()).Info.Select(info => (info.Title, info.Detail, info.Action, info.Url, info.Again)));
    }

    [Fact]
    public async Task AReviewGoesAwayAfterThirtyDays()
    {
        Reviews(("a", 4, "Nice", "Nice.", "2026-11-16T12:00:00Z"), ("b", 4, "Old", "Old.", "2026-11-14T12:00:00Z"));
        await app.Connect("apple", Access());
        Assert.Equal("Tides got a 4-star review: Nice", Assert.Single((await app.Dashboard()).Info).Title);
        Assert.Single((await app.SyncAfter(TimeSpan.FromDays(1))).Info);
        Assert.Empty((await app.SyncAfter(TimeSpan.FromDays(1))).Info);
    }

    [Fact]
    public async Task AReviewIsToldOnceAndAgainWhenItChanges()
    {
        List<string> News(Dashboard dashboard) => [.. app.Get<News>().Take(dashboard).Where(alert => alert.IsInfo).Select(info => info.Title)];
        Reviews(("a", 2, "Slow", "It takes ages.\n\nPlease fix.", "2026-12-14T12:00:00Z"));
        await app.Connect("apple", Access());
        var dashboard = await app.Dashboard();
        Assert.Equal(["Tides got a 2-star review: Slow"], News(dashboard));
        await app.Get<DashboardService>().Dismiss(dashboard.Info);
        dashboard = await app.SyncAfter(TimeSpan.FromHours(1));
        Assert.Empty(dashboard.Info);
        Assert.Empty(News(dashboard));

        Reviews(("a", 2, "Slow", "It takes ages.\n\nThey fixed it!", "2026-12-14T12:00:00Z"));
        dashboard = await app.SyncAfter(TimeSpan.FromHours(1));
        Assert.Single(dashboard.Info);
        Assert.Equal(["Tides got a 2-star review: Slow"], News(dashboard));
        Assert.Empty(News(await app.SyncAfter(TimeSpan.FromHours(1))));
    }

    [Fact]
    public async Task RejectionsAndApprovalsNeedAttention()
    {
        Versions(("1.0", "READY_FOR_DISTRIBUTION"), ("1.1", "REJECTED"));
        await app.Connect("apple", Access());
        var alert = (await app.Dashboard()).Alerts[0];
        Assert.Equal((true, "Tides 1.1 was rejected.", "iOS App Store. Version 1.0 is still live.", "Open App Store Connect"),
            (alert.IsCritical, alert.Title, alert.Detail, alert.Action));

        Versions(("1.0", "READY_FOR_DISTRIBUTION"), ("1.1", "PENDING_DEVELOPER_RELEASE"));
        var dashboard = await app.SyncAfter(TimeSpan.FromHours(1));
        Assert.Contains(dashboard.Alerts, a => a.Title == "Tides 1.1 is approved and waiting for you to release it.");
        Assert.DoesNotContain(dashboard.Alerts, a => a.Title.Contains("rejected"));
    }

    [Fact]
    public async Task CertificatesAndProfilesAreListedAndSoonOnesNeedAttention()
    {
        await app.Connect("apple", Access());
        var dashboard = await app.Dashboard();
        Assert.Equal(["Example Inc (iOS distribution)", "Tides store"], dashboard.Renewals.Select(line => line.Name));
        Assert.Equal("Example Inc (iOS distribution) expires in 20 days.", Assert.Single(dashboard.Alerts).Title);
    }

    [Fact]
    public async Task AKeyThatCannotReadCertificatesStillShowsReleases()
    {
        app.Providers.Answer("/v1/certificates", """{"errors":[{"code":"FORBIDDEN_ERROR","detail":"The API key in use does not allow this request"}]}""",
            HttpStatusCode.Forbidden);
        await app.Connect("apple", Access());
        var dashboard = await app.Dashboard();
        Assert.Single(dashboard.Apps);
        var alert = Assert.Single(dashboard.Alerts);
        Assert.Equal("Apple certificates and profiles have never synced.", alert.Title);
        Assert.Equal("Releases and customer reviews are current. Your account needs a team key that can read Certificates, Identifiers & Profiles.", alert.Detail);
    }

    [Fact]
    public async Task TheTokenIsSignedWithTheKeyAndShortLived()
    {
        string token = null;
        app.Providers.Answer("/v1/apps?", (request, _) =>
        {
            token = request.Headers.Authorization.Parameter;
            return FakeProviders.Json("""{"data":[]}""");
        });
        await app.Connect("apple", Access());
        var parts = token.Split('.');
        var (header, claims) = (JsonNode.Parse(Base64Url.DecodeFromChars(parts[0])), JsonNode.Parse(Base64Url.DecodeFromChars(parts[1])));
        Assert.Equal(("ES256", "TESTKEY123"), ((string)header["alg"], (string)header["kid"]));
        Assert.Equal(("11111111-2222-3333-4444-555555555555", "appstoreconnect-v1"), ((string)claims["iss"], (string)claims["aud"]));
        Assert.InRange((long)claims["exp"] - app.Time.Now.ToUnixTimeSeconds(), 1, 20 * 60);
        Assert.True(key.VerifyData(Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"), Base64Url.DecodeFromChars(parts[2]), HashAlgorithmName.SHA256));
    }

    [Fact]
    public async Task WhatGoesWrongIsExplained()
    {
        var wrongFile = await Assert.ThrowsAsync<ProviderException>(() => app.Connect("apple", Access("not a key")));
        Assert.Equal("The private key isn't what's in an App Store Connect .p8 file, from BEGIN to END.", wrongFile.Message);

        app.Providers.Answer("/v1/apps?", """{"errors":[{"code":"FORBIDDEN.REQUIRED_AGREEMENTS_MISSING_OR_EXPIRED","detail":"A required agreement is missing."}]}""",
            HttpStatusCode.Forbidden);
        var agreement = await Assert.ThrowsAsync<ProviderException>(() => app.Connect("apple", Access()));
        Assert.Equal("Apple is waiting for you to accept an updated agreement at developer.apple.com/account.", agreement.Message);
    }

    [Fact]
    public async Task ARevokedKeyIsReplacedOnce()
    {
        await app.Connect("apple", Access());
        app.Providers.Answer("api.appstoreconnect.apple.com", """{"errors":[{"code":"NOT_AUTHORIZED","detail":"Provide a properly configured and signed bearer token."}]}""",
            HttpStatusCode.Unauthorized);
        var alert = Assert.Single((await app.SyncAfter(TimeSpan.FromDays(1))).Alerts, alert => alert.Url.StartsWith("/connections"));
        Assert.Equal(("Apple rejected the saved key.", "Replace key"), (alert.Title, alert.Action));
    }
}
