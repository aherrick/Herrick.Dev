using System.Net;
using Herrick.Dev.Providers;
using Herrick.Dev.Services;

namespace Herrick.Dev.Tests;

public sealed class AzureTests : IAsyncDisposable
{
    const string Expired = "ERROR: AADSTS700082: The refresh token has expired due to inactivity.\r\nTrace ID: 1\r\naz logout\r\naz login\r\n";
    const string Costs = """
        {"properties":{"nextLink":null,
          "columns":[{"name":"Cost"},{"name":"UsageDate"},{"name":"ResourceId"},{"name":"ServiceName"},{"name":"Currency"}],
          "rows":[[7.5,20261129,"/subscriptions/sub-1/resourcegroups/web/providers/microsoft.web/sites/shop","Azure App Service","USD"],
                  [1.25,20261201,"/subscriptions/sub-1/resourcegroups/web/providers/microsoft.web/sites/shop","Azure App Service","USD"],
                  [2.5,20261214,"/subscriptions/sub-1/resourcegroups/web/providers/microsoft.web/sites/shop","Azure App Service","USD"],
                  [0,20261214,"/subscriptions/sub-1/resourcegroups/web/providers/microsoft.web/sites/free","Azure App Service","USD"],
                  [0.75,20261214,"","Support","USD"]]}}
        """;

    readonly TestApp app = new();

    public AzureTests()
    {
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

    Task<int> Connect() => app.Connect("azure", new());

    [Fact]
    public async Task TheAzureClisSignInIsAllItTakes()
    {
        var before = File.ReadAllText(app.SettingsPath);
        await Connect();
        var connection = Assert.Single((await app.Dashboard()).Connections);
        Assert.Equal("ada@example.com", connection.AccountName);
        // There's nothing about it in the settings file, so a mistake in there or emptying it changes nothing either.
        Assert.Equal(before, File.ReadAllText(app.SettingsPath));
        File.WriteAllText(app.SettingsPath, "{");
        await app.Get<ConnectionService>().Disconnect(connection.Id, default);
        await Connect();
        File.WriteAllText(app.SettingsPath, "{}");
        Assert.Single((await app.SyncAfter(TimeSpan.FromSeconds(15))).Connections);
        Assert.DoesNotContain(app.Cli.Commands, command => command.StartsWith("login"));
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

        // Without what costs nothing.
        var line = Assert.Single(dashboard.Spending);
        Assert.Equal(["shop (Azure App Service) $3.75", "Support $0.75"], line.Charges.Select(charge => $"{charge.Item} {charge.Amount}"));
        Assert.Equal($"/connections/{id}", line.Url);
        var costs = (await app.Get<DashboardService>().LoadHistory(id)).Costs;
        Assert.Equal(["shop (Azure App Service) $3.75 $7.50", "Support $0.75 $0.00"], costs.Select(cost => $"{cost.Item} {cost.ThisMonth} {cost.LastMonth}"));
    }

    [Fact]
    public async Task CostsAreAskedForByName()
    {
        string name = null;
        app.Providers.Answer("CostManagement/query", (request, _) =>
        {
            name = Assert.Single(request.Headers.GetValues("ClientType"));
            return FakeProviders.Json(Costs);
        });
        await Connect();
        Assert.Equal("Herrick.Dev", name);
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
    public async Task AnExpiredSignInIsOneAlertUntilTheUserSignsInAgain()
    {
        var id = await Connect();
        app.Cli.Error = Expired;
        var dashboard = await app.SyncAfter(TimeSpan.FromDays(1));
        // One alert, though both sources stopped.
        var alert = Assert.Single(dashboard.Alerts);
        Assert.Equal("Microsoft needs you to sign in again.", alert.Title);
        Assert.Equal("Azure: Resources and spending stopped updating after yesterday, 10:00 AM.", alert.Detail);
        Assert.Equal(("Reconnect Azure", $"/connections/{id}/reconnect"), (alert.Action, alert.Url));

        var (connections, azure, access) = (app.Get<ConnectionService>(), app.Provider("azure"), new Access { Settings = dashboard.Find(id).Settings });
        await azure.SignIn(dashboard.Find(id), null, default);
        Assert.StartsWith("login --tenant example-tenant ", app.Cli.Commands[^1]);
        // Signing in isn't enough. The warning goes once the data is back.
        Assert.Single((await app.Dashboard()).Alerts);
        await connections.Reconnect(id, await connections.Verify(azure, access, default), access, default);
        dashboard = await app.Dashboard();
        Assert.Empty(dashboard.Alerts);
        Assert.Empty(dashboard.Missing);
        Assert.Single(dashboard.Connections);
    }

    [Fact]
    public async Task SigningInOutsideTheAppCountsToo()
    {
        await Connect();
        app.Cli.Error = Expired;
        await app.SyncAfter(TimeSpan.FromDays(1));
        await app.SyncAfter(TimeSpan.FromSeconds(15));
        app.Cli.Error = null;
        await app.SyncAfter(TimeSpan.FromHours(1));
        Assert.Empty((await app.SyncAfter(TimeSpan.FromSeconds(15))).Alerts);
    }

    [Fact]
    public async Task AReconnectThatWasInterruptedCarriesOnInTheBackground()
    {
        var id = await Connect();
        app.Cli.Error = Expired;
        var dashboard = await app.SyncAfter(TimeSpan.FromDays(1));
        app.Cli.Error = null;
        app.Time.Now += TimeSpan.FromMinutes(1);
        var (connections, access) = (app.Get<ConnectionService>(), new Access { Settings = dashboard.Find(id).Settings });
        var account = await connections.Verify(app.Provider("azure"), access, default);
        using var leaving = new CancellationTokenSource();
        // The page closes as soon as the account is saved.
        app.Get<SyncService>().Changed += leaving.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => connections.Reconnect(id, account, access, leaving.Token));
        Assert.Empty((await app.SyncAfter(TimeSpan.FromSeconds(15))).Alerts);
    }

    [Fact]
    public async Task SigningInAsSomeoneElseDoesNotSwitchAccounts()
    {
        var id = await Connect();
        app.Cli.User = "grace@example.com";
        var (connections, access) = (app.Get<ConnectionService>(), new Access());
        var account = await connections.Verify(app.Provider("azure"), access, default);
        var refusal = await Assert.ThrowsAsync<ProviderException>(() => connections.Reconnect(id, account, access, default));
        Assert.StartsWith("That belongs to grace@example.com, but this connection is for ada@example.com.", refusal.Message);
    }

    [Fact]
    public async Task WorkingInAnotherDirectoryDoesNotSwitchDirectories()
    {
        var id = await Connect();
        app.Cli.Tenant = "another-tenant";
        app.Cli.Commands.Clear();
        var dashboard = await app.SyncAfter(TimeSpan.FromHours(1));
        await app.Get<ConnectionService>().Choices(dashboard.Find(id), default);
        Assert.Equal(["get-access-token --tenant example-tenant", "show", "get-access-token --tenant example-tenant"],
            app.Cli.Commands.Select(command => command["account ".Length..command.IndexOf(" --output")]));
    }

    [Theory]
    [InlineData(FakeCli.AzureSignedOut, false, Problem.SignIn, "Please run 'az login' to setup account.")]
    [InlineData(Expired, false, Problem.SignIn, "AADSTS700082: The refresh token has expired due to inactivity.")]
    // Python can have something to say first.
    [InlineData("C:\\x.py:1: UserWarning: Old.\r\n  warn()\r\nERROR: HTTPSConnectionPool: Max retries exceeded", false, Problem.Temporary,
        "HTTPSConnectionPool: Max retries exceeded")]
    [InlineData(Expired, true, Problem.Offline, "This PC is offline.")]
    public async Task WhatTheAzureCliSaysIsSortedByWhatHelps(string error, bool isOffline, Problem problem, string message)
    {
        (app.Cli.Error, app.Providers.IsOffline) = (error, isOffline);
        var refusal = await Assert.ThrowsAsync<ProviderException>(Connect);
        Assert.Equal((problem, message), (refusal.Problem, refusal.Message));
    }

    [Fact]
    public async Task AnAccountWithoutSubscriptionsIsExplained()
    {
        app.Providers.Answer("management.azure.com/subscriptions?", """{"value":[]}""");
        var refusal = await Assert.ThrowsAsync<ProviderException>(Connect);
        Assert.Equal("ada@example.com can't see any subscriptions in that directory.", refusal.Message);
    }
}
