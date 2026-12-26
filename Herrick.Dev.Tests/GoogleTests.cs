using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Herrick.Dev.Data;
using Herrick.Dev.Providers;
using Herrick.Dev.Services;
using Microsoft.AspNetCore.WebUtilities;

namespace Herrick.Dev.Tests;

/// <summary>Google Play and Google Cloud, which share a kind of key.</summary>
public sealed class GoogleTests : IAsyncDisposable
{
    const string TokenUrl = "oauth2.googleapis.com/token";
    const string Table = "example-project.billing.gcp_billing_export_v1_012345";
    static readonly string Key = RSA.Create(2048).ExportPkcs8PrivateKeyPem();

    readonly TestApp app = new();

    public GoogleTests()
    {
        app.Providers.Answer(TokenUrl, """{"access_token":"google-token"}""");
        app.Providers.Answer("apps:search", """{"apps":[{"packageName":"com.example.tides","displayName":"Tides"}]}""");
        app.Providers.Answer("/tracks/", "{}");
        app.Providers.Answer("projects:search", """
            {"projects":[{"projectId":"example-project","displayName":"Example","state":"ACTIVE"},{"projectId":"gone","displayName":"Gone","state":"DELETE_REQUESTED"}]}
            """);
    }

    public ValueTask DisposeAsync() => app.DisposeAsync();

    static Access Access(string table = null) => new()
    {
        Settings = table is null ? [] : new() { ["BillingTable"] = table },
        Secrets = new()
        {
            ["ServiceAccountKey"] = JsonSerializer.Serialize(new
            {
                type = "service_account",
                client_email = "dashboard@example-project.iam.gserviceaccount.com",
                private_key = Key,
                token_uri = "https://attacker.example/token"
            })
        }
    };

    void Track(string name, params (string Release, string State, int Code)[] releases) => app.Providers.Answer($"/tracks/{name}/releases", JsonSerializer.Serialize(new
    {
        releases = releases.Select(release => new
        {
            releaseName = release.Release,
            releaseLifecycleState = $"RELEASE_LIFECYCLE_STATE_{release.State}",
            activeArtifacts = new[] { new { versionCode = release.Code } }
        })
    }));

    async Task<AppRelease> Release()
    {
        await app.Connect("googleplay", Access());
        return Assert.Single((await app.Dashboard()).Apps).Item;
    }

    [Fact]
    public async Task APublishedReleaseIsLive()
    {
        Track("production", ("2.0", "PUBLISHED", 20));
        var release = await Release();
        Assert.Equal(("Tides", "Google Play", "2.0", null, ReleaseState.Live), (release.Name, release.Store, release.Live, release.Next, release.State));
    }

    [Theory]
    [InlineData("IN_REVIEW", ReleaseState.InReview)]
    [InlineData("APPROVED_NOT_PUBLISHED", ReleaseState.Approved)]
    [InlineData("NOT_APPROVED", ReleaseState.Rejected)]
    [InlineData("DRAFT", ReleaseState.Draft)]
    public async Task ThePendingReleaseIsShownBesideTheLiveOne(string state, ReleaseState expected)
    {
        Track("production", ("2.0", "PUBLISHED", 20), ("2.1", state, 21));
        var release = await Release();
        Assert.Equal(("2.0", "2.1", expected), (release.Live, release.Next, release.State));
    }

    [Fact]
    public async Task TwoPublishedReleasesMeanTheNewerIsRollingOut()
    {
        Track("production", ("2.0", "PUBLISHED", 20), ("2.1", "PUBLISHED", 21));
        var release = await Release();
        Assert.Equal(("2.0", "2.1", ReleaseState.RollingOut), (release.Live, release.Next, release.State));
    }

    [Fact]
    public async Task AnAppThatIsOnlyTestedShowsItsWidestTest()
    {
        Track("alpha", ("0.8", "PUBLISHED", 8));
        Track("internal", ("0.9", "PUBLISHED", 9));
        var release = await Release();
        Assert.Equal((null, "0.8", ReleaseState.Testing, "closed testing"), (release.Live, release.Next, release.State, release.Detail));
    }

    [Fact]
    public async Task ARejectionLinksToPlayConsole()
    {
        Track("production", ("1.0", "NOT_APPROVED", 1));
        await app.Connect("googleplay", Access());
        var alert = Assert.Single((await app.Dashboard()).Alerts);
        Assert.Equal(("Tides 1.0 was rejected.", "Google Play. Nothing is live yet.", "Open Play Console"), (alert.Title, alert.Detail, alert.Action));
    }

    [Fact]
    public async Task AppsThatAreStillToComeShowUpByThemselves()
    {
        app.Providers.Answer("apps:search", "{}");
        await app.Connect("googleplay", Access());
        var dashboard = await app.Dashboard();
        Assert.Empty(dashboard.Apps);
        Assert.Empty(dashboard.Alerts);
        app.Providers.Answer("apps:search", """{"apps":[{"packageName":"com.example.tides","displayName":"Tides"}]}""");
        Assert.Equal("Tides", Assert.Single((await app.SyncAfter(TimeSpan.FromHours(1))).Apps).Item.Name);
    }

    [Theory]
    [InlineData("googleplay")]
    [InlineData("googlecloud")]
    public void TheKeySaysWhichAddressToGiveAccessTo(string provider) =>
        Assert.Equal("dashboard@example-project.iam.gserviceaccount.com", app.Provider(provider).Address(Access()));

    [Fact]
    public async Task AnOutageShowsTheLastKnownReleases()
    {
        Track("production", ("2.0", "PUBLISHED", 20));
        await app.Connect("googleplay", Access());
        app.Providers.Answer("apps:search", "<html>Service Unavailable</html>", HttpStatusCode.ServiceUnavailable);
        // The first failure is retried before anyone's told.
        var dashboard = await app.SyncAfter(TimeSpan.FromHours(1));
        Assert.Empty(dashboard.Alerts);
        dashboard = await app.SyncAfter(TimeSpan.FromMinutes(1));
        var alert = Assert.Single(dashboard.Alerts);
        Assert.Equal(("Google Play is temporarily unavailable.", "Showing the last known releases from 10:00 AM.", "Retry now"),
            (alert.Title, alert.Detail, alert.Action));
        Assert.Equal("2.0", Assert.Single(dashboard.Apps).Item.Live);
    }

    [Fact]
    public async Task TheKeyOnlyEverGoesToGoogleAsASignature()
    {
        string form = null;
        app.Providers.Answer(TokenUrl, (_, body) =>
        {
            form = body;
            return FakeProviders.Json("""{"access_token":"google-token"}""");
        });
        await app.Connect("googlecloud", Access());
        // The key file can name any address to send tokens to. That's ignored.
        Assert.DoesNotContain(app.Providers.Requests, url => url.Contains("attacker"));
        var claims = JsonNode.Parse(Base64Url.DecodeFromChars(QueryHelpers.ParseQuery(form)["assertion"].ToString().Split('.')[1]));
        Assert.Equal("https://oauth2.googleapis.com/token", (string)claims["aud"]);
        Assert.Equal("https://www.googleapis.com/auth/cloud-platform.read-only", (string)claims["scope"]);
    }

    [Fact]
    public async Task ADeletedKeyIsReplaced()
    {
        await app.Connect("googleplay", Access());
        app.Providers.Answer(TokenUrl, """{"error":"invalid_grant","error_description":"Invalid JWT Signature."}""", HttpStatusCode.BadRequest);
        var alert = Assert.Single((await app.SyncAfter(TimeSpan.FromHours(1))).Alerts);
        Assert.Equal(("Google Play rejected the saved key.", "Replace key"), (alert.Title, alert.Action));
    }

    [Fact]
    public async Task SpendingWithoutABillingTableIsNamedAsMissing()
    {
        await app.Connect("googlecloud", Access());
        var dashboard = await app.Dashboard();
        Assert.Null(dashboard.Total);
        Assert.Equal("Google Cloud (needs a billing export table)", Assert.Single(dashboard.Missing));
        Assert.Empty(dashboard.Alerts);
        Assert.Equal(["Example"], dashboard.Connections[0].Snapshots.Single().Data.Resources.Select(project => project.Name));
    }

    [Fact]
    public async Task TheBillingTableCanBeAddedLater()
    {
        var id = await app.Connect("googlecloud", Access());
        string query = null;
        app.Providers.Answer("bigquery.googleapis.com/bigquery/v2/projects/example-project/queries", (_, body) =>
        {
            query = body;
            return FakeProviders.Json("""
                {"jobComplete":true,"rows":[{"f":[{"v":"2026-12-03"},{"v":"Example"},{"v":"USD"},{"v":"1.25E0"}]},
                                            {"f":[{"v":"2026-11-30"},{"v":"Example"},{"v":"USD"},{"v":"9"}]}]}
                """);
        });
        // As BigQuery writes it, with a colon.
        var table = Table.Replace("example-project.", "example-project:");
        await app.Get<ConnectionService>().Change((await app.Dashboard()).Find(id), new() { ["BillingTable"] = table }, default);
        Assert.Equal(Access().Secrets, app.Get<SettingsFile>().Read(app.Provider("googlecloud")).Where(value => value.Key != "BillingTable"));
        var dashboard = await app.Dashboard();
        Assert.Equal("$1.25", Assert.Single(dashboard.Total).ToString());
        Assert.Empty(dashboard.Missing);
        Assert.Contains(Table, query);
        Assert.Contains("\"maximumBytesBilled\":\"10000000000\"", query);
    }

    [Theory]
    [InlineData("billing")]
    [InlineData("example-project.billing.table` WHERE 1=1; DROP TABLE x; --")]
    public async Task ATableIdThatIsNotOneIsRefused(string table)
    {
        var refusal = await Assert.ThrowsAsync<ProviderException>(() => app.Connect("googlecloud", Access(table)));
        Assert.Equal("The billing table's ID has three parts: project.dataset.table.", refusal.Message);
    }

    [Fact]
    public async Task AKeyCanBePastedInTheSettingsFileAsItIs()
    {
        app.FillIn("GooglePlay", $$"""{"ServiceAccountKey":{{Access().Secrets["ServiceAccountKey"]}}}""");
        var dashboard = await app.SyncAfter(TimeSpan.FromSeconds(15));
        Assert.Empty(dashboard.Alerts);
        Assert.Equal("Tides", Assert.Single(dashboard.Apps).Item.Name);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"installed":{"client_id":"x"}}""")]
    public async Task AFileThatIsNotAServiceAccountKeyIsRefused(string file)
    {
        var refusal = await Assert.ThrowsAsync<ProviderException>(() => app.Connect("googleplay", new() { Secrets = new() { ["ServiceAccountKey"] = file } }));
        Assert.Equal("The key isn't what's in a Google service account's JSON file.", refusal.Message);
    }
}
