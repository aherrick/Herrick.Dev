using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Herrick.Dev.Data;
using Herrick.Dev.Providers;
using Herrick.Dev.Services;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Herrick.Dev.Tests;

/// <summary>Google Play and Google Cloud, which one key opens.</summary>
public sealed class GoogleTests : IAsyncDisposable
{
    const string TokenUrl = "oauth2.googleapis.com/token";
    const string Dataset = "example-project.billing";
    static readonly string Key = RSA.Create(2048).ExportPkcs8PrivateKeyPem();

    readonly TestApp app = new();

    public GoogleTests()
    {
        app.Providers.Answer(TokenUrl, """{"access_token":"google-token"}""");
        app.Providers.Answer("apps:search", """{"apps":[{"packageName":"com.example.tides","displayName":"Tides"}]}""");
        app.Providers.Answer("/tracks/", "{}");
        app.Providers.Answer("play-lh.googleusercontent.com", (_, _) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(LogoTests.Icon()) });
        StorePage("tides");
    }

    public ValueTask DisposeAsync() => app.DisposeAsync();

    void StorePage(string icon) => app.Providers.Answer("play.google.com/store/apps/details?id=com.example.tides",
        $"""<html><head><meta property="og:image" content="https://play-lh.googleusercontent.com/{icon}=s0-br30"></head></html>""");

    static Access Access(string dataset = null) => new()
    {
        Settings = dataset is null ? [] : new() { ["BillingDataset"] = dataset },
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
        await app.Connect("google", Access());
        return Assert.Single((await app.Dashboard()).Apps).Item;
    }

    [Fact]
    public async Task APublishedReleaseIsLive()
    {
        Track("production", ("2.0", "PUBLISHED", 20));
        var release = await Release();
        Assert.Equal(("Tides", "Google Play", "2.0", null, ReleaseState.Live), (release.Name, release.Store, release.Live, release.Next, release.State));
        Assert.Equal("https://play.google.com/store/apps/details?id=com.example.tides", release.Listing);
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
        // It has no page in the store, to link to or to take an icon from.
        Assert.Null(release.Listing);
        Assert.Null(release.Icon);
        Assert.DoesNotContain(app.Providers.Requests, url => url.Contains("play.google.com"));
    }

    [Fact]
    public async Task TheIconIsTheOneInTheStoreAndIsLookedUpOnceADay()
    {
        Track("production", ("2.0", "PUBLISHED", 20));
        var release = await Release();
        Assert.Equal("https://play-lh.googleusercontent.com/tides=s64", release.Icon);
        Assert.StartsWith("data:image/png;base64,", release.Logo);

        StorePage("new");
        Assert.Equal(release.Icon, Assert.Single((await app.SyncAfter(TimeSpan.FromHours(23))).Apps).Item.Icon);
        Assert.Single(app.Providers.Requests, url => url.Contains("play.google.com"));
        Assert.Equal("https://play-lh.googleusercontent.com/new=s64", Assert.Single((await app.SyncAfter(TimeSpan.FromHours(1))).Apps).Item.Icon);

        // The last one stays while there's no other.
        app.Providers.Answer("play.google.com", "", HttpStatusCode.ServiceUnavailable);
        Assert.Equal("https://play-lh.googleusercontent.com/new=s64", Assert.Single((await app.SyncAfter(TimeSpan.FromDays(1))).Apps).Item.Icon);
    }

    [Theory]
    [InlineData("", HttpStatusCode.NotFound)]
    [InlineData("<html></html>", HttpStatusCode.OK)]
    public async Task ReleasesDoNotWaitForAnIcon(string page, HttpStatusCode status)
    {
        app.Providers.Answer("play.google.com", page, status);
        Track("production", ("2.0", "PUBLISHED", 20));
        var release = await Release();
        Assert.Equal(("2.0", null, null), (release.Live, release.Icon, release.Logo));
    }

    [Fact]
    public async Task ARejectionLinksToPlayConsole()
    {
        Track("production", ("1.0", "NOT_APPROVED", 1));
        await app.Connect("google", Access());
        var alert = Assert.Single((await app.Dashboard()).Alerts);
        Assert.Equal(("Tides 1.0 was rejected.", "Google Play. Nothing is live yet.", "Open Play Console"), (alert.Title, alert.Detail, alert.Action));
    }

    [Fact]
    public async Task AppsThatAreStillToComeShowUpByThemselves()
    {
        app.Providers.Answer("apps:search", "{}");
        await app.Connect("google", Access());
        var dashboard = await app.Dashboard();
        Assert.Empty(dashboard.Apps);
        Assert.Empty(dashboard.Alerts);
        app.Providers.Answer("apps:search", """{"apps":[{"packageName":"com.example.tides","displayName":"Tides"}]}""");
        Assert.Equal("Tides", Assert.Single((await app.SyncAfter(TimeSpan.FromHours(1))).Apps).Item.Name);
    }

    [Fact]
    public async Task WhoeverHasNoAppsCanLeaveGooglePlayOff()
    {
        // What Google says about an API nobody turned on in the key's project.
        app.Providers.Answer("apps:search", """
            {"error":{"code":403,"message":"This API has not been used in project 123 before or it is disabled.","status":"PERMISSION_DENIED",
              "details":[{"@type":"type.googleapis.com/google.rpc.Help"},{"@type":"type.googleapis.com/google.rpc.ErrorInfo","reason":"SERVICE_DISABLED"}]}}
            """, HttpStatusCode.Forbidden);
        var id = await app.Connect("google", Access());
        var dashboard = await app.Dashboard();
        Assert.Empty(dashboard.Alerts);
        Assert.Empty(dashboard.FeedsFor(Section.Apps));
        await app.Start();
        Assert.Contains("No apps yet", await app.Read($"/connections/{id}"));
        Assert.DoesNotContain("No apps yet", await app.Read("/"));
    }

    [Theory]
    [InlineData("apps:search", "Spending is current. Your account needs View app information in Play Console.")]
    [InlineData("bigquery.googleapis.com", "Releases are current. Your account needs BigQuery Data Viewer and BigQuery Job User on the project with the billing export.")]
    public async Task AccessThatIsTakenAwayIsStillAProblem(string part, string detail)
    {
        app.Providers.Answer("bigquery.googleapis.com", """{"jobComplete":true}""");
        await app.Connect("google", Access(Dataset));
        Assert.Empty((await app.Dashboard()).Alerts);
        app.Providers.Answer(part, """{"error":{"code":403,"message":"Denied.","status":"PERMISSION_DENIED"}}""", HttpStatusCode.Forbidden);
        Assert.Equal(detail, Assert.Single((await app.SyncAfter(TimeSpan.FromDays(1))).Alerts).Detail);
    }

    [Fact]
    public void TheKeySaysWhichAddressToGiveAccessTo() =>
        Assert.Equal("dashboard@example-project.iam.gserviceaccount.com", app.Provider("google").Address(Access()));

    [Fact]
    public async Task AnOutageShowsTheLastKnownReleases()
    {
        Track("production", ("2.0", "PUBLISHED", 20));
        await app.Connect("google", Access());
        app.Providers.Answer("apps:search", "<html>Service Unavailable</html>", HttpStatusCode.ServiceUnavailable);
        // The first failure is retried before anyone's told.
        var dashboard = await app.SyncAfter(TimeSpan.FromHours(1));
        Assert.Empty(dashboard.Alerts);
        dashboard = await app.SyncAfter(TimeSpan.FromMinutes(1));
        var alert = Assert.Single(dashboard.Alerts);
        Assert.Equal(("Google is temporarily unavailable.", "Showing the last known releases from 10:00 AM.", "Retry now"),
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
        await app.Connect("google", Access());
        // The key file can name any address to send tokens to. That's ignored.
        Assert.DoesNotContain(app.Providers.Requests, url => url.Contains("attacker"));
        var claims = JsonNode.Parse(Base64Url.DecodeFromChars(QueryHelpers.ParseQuery(form)["assertion"].ToString().Split('.')[1]));
        Assert.Equal("https://oauth2.googleapis.com/token", (string)claims["aud"]);
        Assert.Equal(["androidpublisher", "playdeveloperreporting", "cloud-platform.read-only"], ((string)claims["scope"]).Split(' ').Select(scope => scope.Split('/')[^1]));
    }

    [Fact]
    public async Task ADeletedKeyIsReplaced()
    {
        await app.Connect("google", Access());
        app.Providers.Answer(TokenUrl, """{"error":"invalid_grant","error_description":"Invalid JWT Signature."}""", HttpStatusCode.BadRequest);
        var alert = Assert.Single((await app.SyncAfter(TimeSpan.FromHours(1))).Alerts);
        Assert.Equal(("Google rejected the saved key.", "Replace key"), (alert.Title, alert.Action));
    }

    [Fact]
    public async Task SpendingIsLeftOutUntilItIsSetUp()
    {
        await app.Connect("google", Access());
        var dashboard = await app.Dashboard();
        // Whoever only has apps there isn't missing any charges.
        Assert.Empty(dashboard.Spending);
        Assert.Empty(dashboard.Missing);
        Assert.Empty(dashboard.Alerts);
    }

    [Fact]
    public async Task AnExportThatHasYetToBeginIsNoProblem()
    {
        app.Providers.Answer("bigquery.googleapis.com", """{"error":{"code":404,"message":"example-project:billing.gcp_billing_export_v1_* does not match any table.","status":"NOT_FOUND"}}""", HttpStatusCode.NotFound);
        await app.Connect("google", Access(Dataset));
        var dashboard = await app.Dashboard();
        Assert.Empty(dashboard.Alerts);
        Assert.Empty(dashboard.Missing);
        Assert.Empty(Assert.Single(dashboard.Spending).ThisMonth);
        app.Providers.Answer("bigquery.googleapis.com", """{"jobComplete":true,"rows":[{"f":[{"v":"2026-12-03"},{"v":"Example"},{"v":"USD"},{"v":"1.5"}]}]}""");
        Assert.Equal("$1.50", Assert.Single((await app.SyncAfter(TimeSpan.FromDays(1))).Total).ToString());
    }

    // As 1.0.14 left it: Google Play and Google Cloud apart, in the settings file and in the database.
    async Task GoBack(string cloud)
    {
        var settings = JsonNode.Parse(File.ReadAllText(app.SettingsPath)).AsObject();
        settings["GooglePlay"] = new JsonObject { ["ServiceAccountKey"] = settings["Google"]["ServiceAccountKey"].DeepClone() };
        settings["GoogleCloud"] = JsonNode.Parse(cloud);
        settings.Remove("Google");
        File.WriteAllText(app.SettingsPath, settings.ToJsonString());
        await using var db = await app.Get<IDbContextFactory<AppDb>>().CreateDbContextAsync();
        await db.GetService<IMigrator>().MigrateAsync("20261225135803_CostResource");
    }

    [Fact]
    public async Task AnOlderGooglePlayConnectionCarriesOver()
    {
        var id = await app.Connect("google", Access());
        var before = (await app.Dashboard()).Connections[0].ConnectedAt;
        await GoBack("""{"ServiceAccountKey":"","BillingTable":""}""");
        await app.Restart();
        var dashboard = await app.SyncAfter(TimeSpan.FromMinutes(1));
        var connection = Assert.Single(dashboard.Connections);
        // It's the same one, and didn't have to be connected again.
        Assert.Equal((id, "google", before), (connection.Id, connection.Provider, connection.ConnectedAt));
        Assert.Equal("Tides", Assert.Single(dashboard.Apps).Item.Name);
        Assert.Empty(dashboard.Alerts);
        Assert.Empty(dashboard.Disconnected);

        // Disconnecting takes the key out of the file, wherever it was.
        await app.Get<ConnectionService>().Disconnect(id, default);
        Assert.DoesNotContain("PRIVATE KEY", File.ReadAllText(app.SettingsPath));
        Assert.DoesNotContain("GooglePlay", File.ReadAllText(app.SettingsPath));
    }

    [Fact]
    public async Task OlderConnectionsToBothBecomeOne()
    {
        string query = null;
        app.Providers.Answer("bigquery.googleapis.com", (_, body) =>
        {
            query = body;
            return FakeProviders.Json("""{"jobComplete":true,"rows":[{"f":[{"v":"2026-12-03"},{"v":"Example"},{"v":"USD"},{"v":"1.5"}]}]}""");
        });
        var id = await app.Connect("google", Access());
        await using (var db = await app.Get<IDbContextFactory<AppDb>>().CreateDbContextAsync())
        {
            var play = await db.Connections.AsNoTracking().SingleAsync();
            db.Connections.Add(new() { Provider = "googlecloud", AccountId = play.AccountId, AccountName = play.AccountName, ConnectedAt = play.ConnectedAt, Snapshots = [new() { Source = "projects" }] });
            await db.SaveChangesAsync();
        }
        await GoBack($$"""{"ServiceAccountKey":{{Access().Secrets["ServiceAccountKey"]}},"BillingTable":"{{Dataset}}.gcp_billing_export_v1_012345"}""");
        await app.Restart();
        var dashboard = await app.SyncAfter(TimeSpan.FromMinutes(1));
        Assert.Equal(id, Assert.Single(dashboard.Connections).Id);
        Assert.Empty(dashboard.Disconnected);
        Assert.Empty(dashboard.Alerts);
        // The export came along, without the table's own name.
        Assert.Equal("$1.50", Assert.Single(dashboard.Total).ToString());
        Assert.Contains($"{Dataset}.gcp_billing_export_v1_*", query);
    }

    [Fact]
    public async Task TheBillingExportCanBeAddedLater()
    {
        var id = await app.Connect("google", Access());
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
        await app.Get<ConnectionService>().Change((await app.Dashboard()).Find(id), new() { ["BillingDataset"] = "example-project:billing" }, default);
        Assert.Equal(Access().Secrets, app.Get<SettingsFile>().Read(app.Provider("google")).Where(value => value.Key != "BillingDataset"));
        var dashboard = await app.Dashboard();
        Assert.Equal("$1.25", Assert.Single(dashboard.Total).ToString());
        Assert.Empty(dashboard.Missing);
        Assert.Contains($"{Dataset}.gcp_billing_export_v1_*", query);
        Assert.Contains("2026-08-01", query);
        Assert.Contains("\"maximumBytesBilled\":\"10000000000\"", query);
    }

    [Theory]
    [InlineData("billing")]
    [InlineData("example-project.billing` WHERE 1=1; DROP TABLE x; --")]
    public async Task ADatasetThatIsNotOneIsRefused(string dataset)
    {
        var refusal = await Assert.ThrowsAsync<ProviderException>(() => app.Connect("google", Access(dataset)));
        Assert.Equal("The billing export's dataset has two parts: project.dataset.", refusal.Message);
    }

    [Fact]
    public async Task AKeyCanBePastedInTheSettingsFileAsItIs()
    {
        app.FillIn("Google", $$"""{"ServiceAccountKey":{{Access().Secrets["ServiceAccountKey"]}}}""");
        var dashboard = await app.SyncAfter(TimeSpan.FromSeconds(15));
        Assert.Empty(dashboard.Alerts);
        Assert.Equal("Tides", Assert.Single(dashboard.Apps).Item.Name);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"installed":{"client_id":"x"}}""")]
    public async Task AFileThatIsNotAServiceAccountKeyIsRefused(string file)
    {
        var refusal = await Assert.ThrowsAsync<ProviderException>(() => app.Connect("google", new() { Secrets = new() { ["ServiceAccountKey"] = file } }));
        Assert.Equal("The key isn't what's in a Google service account's JSON file.", refusal.Message);
    }
}
