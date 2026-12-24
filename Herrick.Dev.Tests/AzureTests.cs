using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Herrick.Dev.Providers;
using Herrick.Dev.Services;
using Microsoft.AspNetCore.WebUtilities;

namespace Herrick.Dev.Tests;

public sealed class AzureTests : IAsyncDisposable
{
    const string TokenUrl = "login.microsoftonline.com/example-tenant/oauth2/v2.0/token";
    const string Costs = """
        {"properties":{"nextLink":null,
          "columns":[{"name":"Cost"},{"name":"UsageDate"},{"name":"ResourceGroupName"},{"name":"Currency"}],
          "rows":[[7.5,20261129,"web","USD"],[1.25,20261201,"web","USD"],[2.5,20261214,"web","USD"],[0.75,20261214,"","USD"]]}}
        """;

    readonly TestApp app = new();
    readonly Dictionary<string, string> settings = new() { ["TenantId"] = "example-tenant", ["ClientId"] = "example-client" };

    public AzureTests()
    {
        app.Providers.Answer(TokenUrl, Tokens("refresh-1", "ada"));
        app.Providers.Answer("management.azure.com/subscriptions?", """
            {"value":[{"subscriptionId":"sub-1","displayName":"Production","state":"Enabled"},
                      {"subscriptionId":"sub-2","displayName":"Old","state":"Disabled"}]}
            """);
        app.Providers.Answer("sub-1/resources", """
            {"value":[{"id":"/subscriptions/sub-1/resourceGroups/web/providers/Microsoft.Web/sites/shop","name":"shop","type":"Microsoft.Web/sites","location":"eastus"}],
             "nextLink":"https://management.azure.com/subscriptions/sub-1/more"}
            """);
        app.Providers.Answer("sub-1/more", """
            {"value":[{"id":"/subscriptions/sub-1/resourceGroups/data/providers/Microsoft.Sql/servers/main","name":"main","type":"Microsoft.Sql/servers","location":"eastus"}]}
            """);
        app.Providers.Answer("CostManagement/query", Costs);
    }

    public ValueTask DisposeAsync() => app.DisposeAsync();

    static string Tokens(string refresh, string user)
    {
        var claims = Base64Url.EncodeToString(Encoding.UTF8.GetBytes($$"""{"oid":"{{user}}-id","preferred_username":"{{user}}@example.com"}"""));
        return $$"""{"access_token":"access","refresh_token":"{{refresh}}","id_token":"header.{{claims}}.signature"}""";
    }

    // Goes to Microsoft's sign-in page and comes back with a code.
    async Task<Access> SignIn(int? connection = null)
    {
        var signIns = app.Get<SignIns>();
        var state = QueryHelpers.ParseQuery(new Uri(signIns.Start(settings, connection)).Query)["state"];
        await signIns.Finish(state, "code", null, default);
        Assert.Null(signIns.Find(state).Error);
        return signIns.Find(state).Access;
    }

    async Task<int> Connect() => await app.Connect("azure", await SignIn());

    [Fact]
    public async Task SigningInUsesTheUsersOwnAppAndProvesWhoLeft()
    {
        string form = null;
        app.Providers.Answer(TokenUrl, (_, body) =>
        {
            form = body;
            return FakeProviders.Json(Tokens("refresh-1", "ada"));
        });
        var signIns = app.Get<SignIns>();
        var address = new Uri(signIns.Start(settings, null));
        var query = QueryHelpers.ParseQuery(address.Query);
        Assert.Equal("login.microsoftonline.com", address.Host);
        Assert.Equal("example-client", query["client_id"]);
        Assert.Equal($"{app.Url}/oauth/callback", query["redirect_uri"]);

        Assert.Equal($"/connections/add/azure?signin={query["state"]}", await signIns.Finish(query["state"], "the-code", null, default));
        var sent = QueryHelpers.ParseQuery(form);
        Assert.Equal("the-code", sent["code"]);
        Assert.Equal(query["code_challenge"], Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(sent["code_verifier"]))));
        Assert.False(sent.ContainsKey("client_secret"));
        Assert.Equal("ada@example.com", signIns.Find(query["state"]).Access.Settings["UserName"]);
    }

    [Fact]
    public async Task ASignInNobodyStartedIsIgnored()
    {
        Assert.Equal("/connections/add/azure", await app.Get<SignIns>().Finish("made-up", "code", null, default));
        Assert.Empty(app.Providers.Requests);
    }

    // As for every other provider.
    [Fact]
    public void ThereMayBeNoSignInToForget()
    {
        app.Get<SignIns>().Forget(null);
        Assert.Null(app.Get<SignIns>().Find(null));
    }

    [Fact]
    public async Task ASuccessfulSyncShowsSpendingAndResources()
    {
        var id = await Connect();
        var dashboard = await app.Dashboard();
        Assert.Empty(dashboard.Alerts);
        // Last month's charges are saved, but aren't month-to-date.
        Assert.Equal("$4.50", Assert.Single(dashboard.Total).ToString());
        Assert.Empty(dashboard.Missing);
        var resources = dashboard.Find(id).Snapshots.Single(snapshot => snapshot.Source == "resources").Data.Resources;
        Assert.Equal(["main in data", "shop in web"], resources.Select(resource => $"{resource.Name} in {resource.Group}"));

        var costs = (await app.Get<DashboardService>().LoadHistory(id)).Costs;
        Assert.Equal(["web $3.75 $7.50", "Production $0.75 $0.00"], costs.Select(cost => $"{cost.Item} {cost.ThisMonth} {cost.LastMonth}"));
    }

    [Fact]
    public async Task AzureRevisingADayReplacesItInsteadOfAddingToIt()
    {
        await Connect();
        app.Providers.Answer("CostManagement/query", Costs.Replace("[2.5,", "[3.5,"));
        Assert.Equal("$5.50", Assert.Single((await app.SyncAfter(TimeSpan.FromDays(1))).Total).ToString());
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.Unauthorized)]
    public async Task WhenOnlySpendingFailsResourcesStayCurrentAndNothingTurnsIntoZero(HttpStatusCode refusal)
    {
        await Connect();
        app.Providers.Answer("CostManagement/query", """{"error":{"code":"AuthorizationFailed","message":"No access."}}""", refusal);
        var dashboard = await app.SyncAfter(TimeSpan.FromDays(1));

        var alert = Assert.Single(dashboard.Alerts);
        Assert.Equal("Azure spending last updated yesterday, 10:00 AM.", alert.Title);
        Assert.Equal("Resources are current. Your account needs the Cost Management Reader role on each subscription.", alert.Detail);
        Assert.Equal("Check permissions", alert.Action);
        Assert.Equal("$4.50", Assert.Single(dashboard.Total).ToString());
        Assert.Equal("Azure (since yesterday, 10:00 AM)", Assert.Single(dashboard.Missing));

        // The month those figures are for is over, so nothing is known about the new one.
        dashboard = await app.SyncAfter(TimeSpan.FromDays(17));
        Assert.Null(dashboard.Total);
        Assert.Equal("Azure (last updated Dec 15, 2026)", Assert.Single(dashboard.Missing));
    }

    [Fact]
    public async Task RestartingOfflineKeepsWhatWasSavedAndCatchesUpLater()
    {
        await Connect();
        await app.Restart();
        app.Providers.IsOffline = true;
        var dashboard = await app.SyncAfter(TimeSpan.FromDays(1));
        var alert = Assert.Single(dashboard.Alerts);
        Assert.Equal("This PC is offline.", alert.Title);
        Assert.NotNull(alert.Retry);
        Assert.Equal("$4.50", Assert.Single(dashboard.Total).ToString());
        Assert.Equal(2, dashboard.Connections[0].Snapshots.Single(snapshot => snapshot.Source == "resources").Data.Resources.Count);

        app.Providers.IsOffline = false;
        dashboard = await app.SyncAfter(TimeSpan.FromMinutes(1));
        Assert.Empty(dashboard.Alerts);
        Assert.Empty(dashboard.Missing);
    }

    [Fact]
    public async Task AnExpiredSignInWaitsForTheUserThenRecovers()
    {
        var id = await Connect();
        app.Providers.Answer(TokenUrl, """{"error":"invalid_grant","error_description":"AADSTS700082: The refresh token has expired.\r\nTrace ID: 1"}""",
            HttpStatusCode.BadRequest);
        var dashboard = await app.SyncAfter(TimeSpan.FromDays(1));
        // One alert, though both sources stopped.
        var alert = Assert.Single(dashboard.Alerts);
        Assert.Equal("Microsoft needs you to sign in again.", alert.Title);
        Assert.Equal("Azure: Resources and spending stopped updating after yesterday, 10:00 AM.", alert.Detail);
        Assert.Equal(("Reconnect Azure", $"/connections/{id}/reconnect"), (alert.Action, alert.Url));

        app.Providers.Requests.Clear();
        await app.SyncAfter(TimeSpan.FromDays(1));
        Assert.Empty(app.Providers.Requests);

        app.Providers.Answer(TokenUrl, Tokens("refresh-2", "ada"));
        var access = await SignIn(id);
        // Signing in isn't enough. The warning goes once the data is back.
        Assert.Single((await app.Dashboard()).Alerts);
        var connections = app.Get<ConnectionService>();
        await connections.Reconnect(id, await connections.Verify(app.Provider("azure"), access, default), access, default);
        dashboard = await app.Dashboard();
        Assert.Empty(dashboard.Alerts);
        Assert.Empty(dashboard.Missing);
        Assert.Single(dashboard.Connections);
    }

    [Fact]
    public async Task AReconnectThatWasInterruptedCarriesOnInTheBackground()
    {
        var id = await Connect();
        app.Providers.Answer(TokenUrl, """{"error":"invalid_grant"}""", HttpStatusCode.BadRequest);
        await app.SyncAfter(TimeSpan.FromDays(1));
        app.Providers.Answer(TokenUrl, Tokens("refresh-2", "ada"));
        app.Time.Now += TimeSpan.FromMinutes(1);
        var (connections, access) = (app.Get<ConnectionService>(), await SignIn(id));
        var account = await connections.Verify(app.Provider("azure"), access, default);
        using var leaving = new CancellationTokenSource();
        // The page closes as soon as the new sign-in is saved.
        app.Get<SyncService>().Changed += leaving.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connections.Reconnect(id, account, access, leaving.Token));
        Assert.Empty((await app.SyncAfter(TimeSpan.FromHours(1))).Alerts);
    }

    [Fact]
    public async Task SigningInAsSomeoneElseDoesNotSwitchAccounts()
    {
        var id = await Connect();
        app.Providers.Answer(TokenUrl, Tokens("refresh-9", "grace"));
        var (connections, access) = (app.Get<ConnectionService>(), await SignIn(id));
        var account = await connections.Verify(app.Provider("azure"), access, default);
        var refusal = await Assert.ThrowsAsync<ProviderException>(() => connections.Reconnect(id, account, access, default));
        Assert.StartsWith("That belongs to grace@example.com, but this connection is for ada@example.com.", refusal.Message);
        Assert.Equal("refresh-1", (await app.Dashboard()).Find(id).RefreshToken);
    }

    [Fact]
    public async Task TheNewestRefreshTokenIsKept()
    {
        var id = await Connect();
        app.Providers.Answer(TokenUrl, (_, body) =>
        {
            Assert.Contains("refresh_token=refresh-1", body);
            return FakeProviders.Json(Tokens("refresh-2", "ada"));
        });
        await app.SyncAfter(TimeSpan.FromHours(1));
        Assert.Equal("refresh-2", (await app.Dashboard()).Find(id).RefreshToken);
    }

    [Fact]
    public async Task IdsInTheSettingsFileWaitForASignIn()
    {
        app.FillIn("Azure", """{"TenantId":"example-tenant","ClientId":"example-client"}""");
        var alert = Assert.Single((await app.SyncAfter(TimeSpan.FromSeconds(15))).Alerts);
        Assert.Equal(("Azure isn't connected yet.", "Sign in with Microsoft to finish.", "/connections/add/azure"), (alert.Title, alert.Detail, alert.Url));
        var id = await Connect();
        Assert.Empty((await app.SyncAfter(TimeSpan.FromSeconds(15))).Alerts);

        // The sign-in belongs to that app registration, so it's never sent with another's ID.
        app.Providers.Requests.Clear();
        app.FillIn("Azure", """{"TenantId":"example-tenant","ClientId":"another-client"}""");
        alert = Assert.Single((await app.SyncAfter(TimeSpan.FromDays(1))).Alerts);
        Assert.Equal(("Azure isn't connected with its new settings yet.", $"/connections/{id}/reconnect"), (alert.Title, alert.Url));
        Assert.Empty(app.Providers.Requests);
    }

    [Fact]
    public async Task DisconnectingForgetsTheSignIn()
    {
        var id = await Connect();
        await app.Get<ConnectionService>().Disconnect(id, default);
        Assert.Null((await app.Dashboard()).Find(id).RefreshToken);
        Assert.Empty(app.Get<SettingsFile>().Read(app.Provider("azure")));
    }

    [Fact]
    public async Task AnAccountWithoutSubscriptionsIsExplained()
    {
        app.Providers.Answer("management.azure.com/subscriptions?", """{"value":[]}""");
        var refusal = await Assert.ThrowsAsync<ProviderException>(Connect);
        Assert.Equal("ada@example.com can't see any subscriptions in that directory.", refusal.Message);
    }
}
