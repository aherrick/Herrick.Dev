using System.Net;
using Herrick.Dev.Providers;
using Herrick.Dev.Services;

namespace Herrick.Dev.Tests;

/// <summary>The settings file, which the user fills in in an editor or through the app.</summary>
public sealed class SettingsTests : IAsyncDisposable
{
    const string Secret = "x-bearer-token-nobody-should-see";
    static readonly TimeSpan Moment = TimeSpan.FromSeconds(15);

    readonly TestApp app = new();

    public SettingsTests() => Account("1234", 20);

    public ValueTask DisposeAsync() => app.DisposeAsync();

    void Account(string project, decimal credits)
    {
        app.Providers.Answer("/2/usage/tweets", $$$"""{"data":{"project_id":"{{{project}}}"}}""");
        app.Providers.Answer("/2/usage/credits", $$$"""{"data":{"total_balance":{{{credits}}}}}""");
    }

    Task<int> Connect() => app.Connect("x", new() { Secrets = new() { ["BearerToken"] = Secret } });

    void FillInX(string token) => app.FillIn("X", $$"""{"BearerToken":"{{token}}"}""");

    [Fact]
    public async Task TheFirstStartLeavesABlankFileAndConnectsNothing()
    {
        Assert.Equal("""
            {
              "Port": 7342,
              "Apple": {
                "IssuerId": "",
                "KeyId": "",
                "PrivateKey": ""
              },
              "Google": {
                "ServiceAccountKey": "",
                "BillingDataset": ""
              },
              "X": {
                "BearerToken": ""
              },
              "BrightData": {
                "ApiKey": ""
              },
              "Websites": {
                "Pages": [],
                "Domains": []
              }
            }

            """, File.ReadAllText(app.SettingsPath), ignoreLineEndingDifferences: true);
        Assert.True((await app.SyncAfter(Moment)).IsNew);
        Assert.Empty(app.Providers.Requests);
    }

    [Fact]
    public async Task FillingInAPartConnectsItAndEmptyingItDisconnectsIt()
    {
        FillInX(Secret);
        var dashboard = await app.SyncAfter(Moment);
        Assert.Equal(20, Assert.Single(dashboard.Balances).Amount.Amount);
        Assert.Empty(dashboard.Alerts);

        FillInX("");
        dashboard = await app.SyncAfter(Moment);
        Assert.Empty(dashboard.Connections);
        Assert.Single(await app.Balances(Assert.Single(dashboard.Disconnected).Id));
    }

    [Fact]
    public async Task KeysArePlainTextInTheFileAndNowhereElse()
    {
        await Connect();
        await app.SyncAfter(TimeSpan.FromHours(1));
        Assert.Contains($"\"BearerToken\": \"{Secret}\"", File.ReadAllText(app.SettingsPath));
        Assert.DoesNotContain(Secret, app.EverythingElseOnDisk());
    }

    [Fact]
    public async Task WhatTheUserJustTypedSurvivesASaveInTheApp()
    {
        app.FillIn("BrightData", """{"ApiKey":"bright-key"}""");
        app.FillIn("Port", "7400");
        await Connect();
        var settings = new SettingsFile(app.SettingsPath);
        Assert.Equal(("bright-key", Secret, 7400),
            (settings.Read(app.Provider("brightdata"))["ApiKey"], settings.Read(app.Provider("x"))["BearerToken"], settings.Port));
    }

    [Fact]
    public void TheFileIsReadTheWayPeopleWriteOne()
    {
        File.WriteAllText(app.SettingsPath, """
            {
              // Only what I use.
              "port": "7400",
              "websites": { "pages": [" example.com ", "example.net"], },
            }
            """);
        var settings = new SettingsFile(app.SettingsPath);
        Assert.Equal(7400, settings.Port);
        Assert.Equal("example.com\nexample.net", Assert.Single(settings.Read(app.Provider("websites"))).Value);
        Assert.Empty(settings.Read(app.Provider("x")));
    }

    [Theory]
    [InlineData("{\n  \"X\": {\n    \"BearerToken\": \"new\"\n    \"Port\": 1\n  }\n}", "near line 4 of")]
    [InlineData("{\n  \"X\": { \"BearerToken\": \"new\" },\n  \"X\": { \"BearerToken\": \"newer\" }\n}", "in")]
    [InlineData("{\n  \"X\": { \"BearerToken\": \"new\" },\n  \"x\": { \"BearerToken\": \"newer\" }\n}", "in")]
    [InlineData("[]", "near line 1 of")]
    [InlineData("null", "in")]
    [InlineData("", "near line 1 of")]
    public async Task AMistakeInTheFileIsPointedOutAndChangesNothingElse(string text, string place)
    {
        var id = await Connect();
        File.WriteAllText(app.SettingsPath, text);
        var dashboard = await app.SyncAfter(TimeSpan.FromHours(1));
        Assert.Equal($"There's a mistake {place} {app.SettingsPath}.", Assert.Single(dashboard.Alerts).Title);
        // It carries on with what the file said before.
        Assert.Equal(app.Time.Now, Assert.Single(dashboard.Balances).Feed.Snapshot.SucceededAt);

        // The app doesn't write over what the user still has to fix.
        await Assert.ThrowsAsync<ProviderException>(() => app.Get<ConnectionService>().Disconnect(id, default));
        Assert.Equal(text, File.ReadAllText(app.SettingsPath));
        Assert.Single((await app.Dashboard()).Connections);
    }

    [Fact]
    public async Task ADeletedFileDisconnectsNothing()
    {
        await Connect();
        File.Delete(app.SettingsPath);
        var dashboard = await app.SyncAfter(Moment);
        Assert.StartsWith("The settings can't be read.", Assert.Single(dashboard.Alerts).Title);
        Assert.Single(dashboard.Connections);
    }

    [Fact]
    public async Task APartThatIsNotCompleteSaysWhatIsMissing()
    {
        app.FillIn("Apple", """{"KeyId":"TESTKEY123"}""");
        var dashboard = await app.SyncAfter(Moment);
        var alert = Assert.Single(dashboard.Alerts);
        Assert.Equal(("Apple isn't connected yet.", "It also needs IssuerId and PrivateKey.", "/connections/add/apple"), (alert.Title, alert.Detail, alert.Url));
        // There's something to show, so this isn't the first screen.
        Assert.False(dashboard.IsEmpty);
        Assert.Empty(app.Providers.Requests);
    }

    [Fact]
    public async Task AKeyThatIsRejectedIsNotTriedAgainUntilItChanges()
    {
        app.Providers.Answer("/2/usage/tweets", """{"detail":"No such token"}""", HttpStatusCode.Unauthorized);
        FillInX("mistyped");
        var alert = Assert.Single((await app.SyncAfter(Moment)).Alerts);
        Assert.Equal(("X isn't connected yet.", "X rejected the saved token. No such token"), (alert.Title, alert.Detail));
        app.Providers.Requests.Clear();
        await app.SyncAfter(TimeSpan.FromDays(1));
        Assert.Empty(app.Providers.Requests);

        Account("1234", 20);
        FillInX(Secret);
        var dashboard = await app.SyncAfter(Moment);
        Assert.Empty(dashboard.Alerts);
        Assert.Single(dashboard.Connections);
    }

    [Fact]
    public async Task ADismissedRejectionIsGoneUntilOtherSettingsAreRejectedToo()
    {
        app.Providers.Answer("/2/usage/tweets", """{"detail":"No such token"}""", HttpStatusCode.Unauthorized);
        FillInX("mistyped");
        await app.Get<DashboardService>().Dismiss((await app.SyncAfter(Moment)).Alerts);
        app.Providers.Requests.Clear();
        await app.Restart();
        // The same ones are tried once more when the app starts.
        Assert.Empty((await app.SyncAfter(Moment)).Alerts);
        Assert.Single(app.Providers.Requests);
        FillInX("mistyped again");
        Assert.Equal("X isn't connected yet.", Assert.Single((await app.SyncAfter(Moment)).Alerts).Title);
    }

    [Fact]
    public async Task AnOutageWhileConnectingIsTriedAgain()
    {
        app.Providers.IsOffline = true;
        FillInX(Secret);
        Assert.Equal("This PC is offline.", Assert.Single((await app.SyncAfter(Moment)).Alerts).Detail);
        app.Providers.IsOffline = false;
        var dashboard = await app.SyncAfter(TimeSpan.FromMinutes(1));
        Assert.Empty(dashboard.Alerts);
        Assert.Single(dashboard.Connections);
    }

    [Fact]
    public async Task ANewKeyThatDoesNotWorkKeepsWhatTheOldOneShowed()
    {
        var id = await Connect();
        app.Providers.Answer("/2/usage/tweets", """{"detail":"No such token"}""", HttpStatusCode.Unauthorized);
        FillInX("mistyped");
        var dashboard = await app.SyncAfter(TimeSpan.FromDays(1));
        var alert = Assert.Single(dashboard.Alerts);
        Assert.Equal(("X isn't connected with its new settings yet.", $"/connections/{id}/reconnect"), (alert.Title, alert.Url));
        Assert.Equal(20, Assert.Single(dashboard.Balances).Amount.Amount);
        // Going back to the old one is enough.
        FillInX(Secret);
        Assert.Empty((await app.SyncAfter(Moment)).Alerts);
    }

    [Fact]
    public async Task AnotherAccountsKeyTakesOverWithAHistoryOfItsOwn()
    {
        var first = await Connect();
        Account("5678", 7);
        FillInX("another-token");
        var dashboard = await app.SyncAfter(Moment);
        Assert.Equal(("Project 5678", 7), (Assert.Single(dashboard.Connections).AccountName, Assert.Single(dashboard.Balances).Amount.Amount));
        Assert.Equal(first, Assert.Single(dashboard.Disconnected).Id);
        Assert.Equal([20], await app.Balances(first));
    }

    [Fact]
    public async Task WhatChangedWhileTheAppWasClosedCountsWhenItOpens()
    {
        await Connect();
        await app.Restart();
        app.Providers.Requests.Clear();
        // What didn't change isn't checked again.
        Assert.Single((await app.SyncAfter(Moment)).Connections);
        Assert.Empty(app.Providers.Requests);

        await app.Restart();
        Account("5678", 7);
        FillInX("another-token");
        Assert.Equal("Project 5678", Assert.Single((await app.SyncAfter(Moment)).Connections).AccountName);
    }
}
