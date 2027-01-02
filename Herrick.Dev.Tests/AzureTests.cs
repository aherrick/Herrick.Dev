using System.Net;
using System.Text.Json;
using Herrick.Dev.Data;
using Herrick.Dev.Providers;
using Herrick.Dev.Services;
using Microsoft.AspNetCore.WebUtilities;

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
    const string NoCosts = """{"properties":{"nextLink":null,"columns":[],"rows":[]}}""";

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
        app.Providers.Answer("smartDetectorAlertRules", """{"value":[]}""");
        app.Providers.Answer("Microsoft.Advisor/recommendations", """{"value":[]}""");
        Used("Requests", ("2026-12-14", 20));
        app.Providers.Answer("CostManagement/query", Costs);
    }

    public ValueTask DisposeAsync() => app.DisposeAsync();

    Task<int> Connect() => app.Connect("azure", new());

    // What Azure counted on these days. It gives a month at a time, and refuses a name the resource doesn't have.
    void Used(string metric, params (string Date, int Count)[] days) => app.Providers.Answer("/metrics?", (request, _) =>
    {
        var query = QueryHelpers.ParseQuery(request.RequestUri.Query);
        if (query["metricnames"] != metric)
        {
            return FakeProviders.Json("""{"code":"BadRequest","message":"Failed to find metric configuration"}""", HttpStatusCode.BadRequest);
        }
        var span = query["timespan"].ToString().Split('/').Select(DateTimeOffset.Parse).ToArray();
        Assert.InRange((span[1] - span[0]).TotalDays, 1, 31);
        return FakeProviders.Json(JsonSerializer.Serialize(new
        {
            value = new[] { new { timeseries = new[] { new { data = days.Select(day => (Start: DateTimeOffset.Parse($"{day.Date}T00:00:00Z"), day.Count))
                .Where(day => day.Start >= span[0] && day.Start < span[1]).Select(day => new { timeStamp = day.Start, total = day.Count }) } } } }
        }));
    });

    async Task<Resource> Shop()
    {
        await Connect();
        return await Listed();
    }

    // The same app as it was last listed.
    async Task<Resource> Listed() =>
        (await app.Dashboard()).Connections[0].Snapshots.Single(snapshot => snapshot.Source == "resources").Data.Resources.Single(r => r.Name == "shop");

    // What Microsoft ends its support for that the shop uses.
    void Ends(params (string Feature, string Date)[] support) => app.Providers.Answer("Microsoft.Advisor/recommendations", JsonSerializer.Serialize(new
    {
        value = support.Select(end => new
        {
            properties = new
            {
                resourceMetadata = new { resourceId = "/subscriptions/sub-1/resourceGroups/web/providers/Microsoft.Web/sites/shop" },
                extendedProperties = new { recommendationSubCategory = "ServiceUpgradeAndRetirement", retirementFeatureName = end.Feature, retirementDate = end.Date }
            }
        })
    }));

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
        Assert.Equal(["shop in web", "main in data"], resources.Select(resource => $"{resource.Name} in {resource.Group}"));

        // Without what costs nothing.
        var line = Assert.Single(dashboard.Spending);
        Assert.Equal(["shop (Azure App Service) $3.75 $7.50", "Support $0.75 $0.00"], line.Charges.Select(charge => $"{charge.Item} {charge.ThisMonth} {charge.LastMonth}"));
        Assert.Equal("$7.50", Assert.Single(line.LastMonth).ToString());
        Assert.Equal($"/connections/{id}", line.Url);
        // Azure isn't particular about capitals in its IDs.
        Assert.Equal(resources[0].Id, line.Charges[0].Resource, ignoreCase: true);
        Assert.Null(line.Charges[1].Resource);
    }

    // Adds what other apps cost on one day each.
    void AlsoCharged(params (string App, string Date, int Amount)[] charges) => app.Providers.Answer("CostManagement/query", Costs.Replace("[0.75,",
        string.Concat(charges.Select(charge => $"""[{charge.Amount},{charge.Date},"/subscriptions/sub-1/{charge.App}","Azure App Service","USD"],""")) + "[0.75,"));

    [Fact]
    public async Task ChargesForSomethingDeletedComeLast()
    {
        const string Sites = "resourcegroups/web/providers/microsoft.web/sites";
        AlsoCharged(($"{Sites}/old", "20261130", 50), ($"{Sites}/gone", "20261214", 4), ($"{Sites}/new", "20261215", 3), ("providers/microsoft.capacity/reservations/plan", "20261201", 2));
        static IEnumerable<string> Charges(Dashboard dashboard) => Assert.Single(dashboard.Spending).Charges.Select(charge => $"{(charge.IsDeleted ? "deleted " : "")}{charge.Item.Split(' ')[0]}");
        await Connect();
        // The new one was made on the day the resources were listed, so it may have come after that. A reservation isn't listed with them.
        Assert.Equal(["shop", "new", "plan", "Support", "deleted old", "deleted gone"], Charges(await app.Dashboard()));
        // The next list doesn't have it either.
        Assert.Equal(["shop", "plan", "Support", "deleted old", "deleted gone", "deleted new"], Charges(await app.SyncAfter(TimeSpan.FromDays(1))));
    }

    [Theory]
    [InlineData(1, "1 deleted – – – – $20.00")]
    // Together they'd be the ten largest.
    [InlineData(10, "10 deleted – – – – $200.00")]
    public async Task WhatWasDeletedIsFoldedUnderWhatIsStillThere(int count, string expected)
    {
        AlsoCharged([.. Enumerable.Range(1, count).Select(number => ($"resourcegroups/web/providers/microsoft.web/sites/old-{number}", "20261214", 20))]);
        await Connect();
        await app.Start();
        Assert.Contains($"shop (Azure App Service) – – – $7.50 $3.75 Support – – – – $0.75 {expected} Azure Updated", await app.Read("/"));
    }

    [Fact]
    public async Task NothingCountsAsDeletedWhileTheResourcesAreUnknown()
    {
        app.Providers.Answer("sub-1/resources", """{"error":{"code":"AuthorizationFailed","message":"No access."}}""", HttpStatusCode.Forbidden);
        await Connect();
        Assert.DoesNotContain(Assert.Single((await app.Dashboard()).Spending).Charges, charge => charge.IsDeleted);
    }

    [Fact]
    public async Task ItShowsWhenSomethingWasLastUsed()
    {
        Used("Requests", ("2026-12-01", 5), ("2026-12-10", 30), ("2026-12-14", 0));
        var shop = await Shop();
        Assert.Equal(new(new(2026, 12, 10), 35, "requests"), shop.Usage);
        Assert.Empty(shop.Concerns);
    }

    [Fact]
    public async Task WhatNobodyUsesIsWorthALook()
    {
        Used("Requests", ("2026-10-02", 1), ("2026-10-20", 4));
        var shop = await Shop();
        Assert.Equal((new DateOnly(2026, 10, 20), 0), (shop.Usage.Last.Value, shop.Usage.Count));
        Assert.Equal(["No requests since Oct 20."], shop.Concerns);
    }

    [Theory]
    [InlineData("2026-01-01T00:00:00Z", "No requests in three months.")]
    // It may still be waiting for its first use.
    [InlineData("2026-12-01T00:00:00Z", null)]
    public async Task WhatWasNeverUsedIsWorthALookUnlessItIsNew(string created, string expected)
    {
        Used("Requests");
        app.Providers.Answer("sub-1/resources", $$"""
            {"value":[{"id":"/subscriptions/sub-1/resourceGroups/web/providers/Microsoft.Web/sites/shop","name":"shop","type":"Microsoft.Web/sites","location":"eastus","createdTime":"{{created}}"}]}
            """);
        var shop = await Shop();
        Assert.Null(shop.Usage.Last);
        Assert.Equal(expected, shop.Concerns.SingleOrDefault());
    }

    [Theory]
    // Azure's own five-minute pings, and a visitor now and then.
    [InlineData(288, true)]
    [InlineData(296, true)]
    [InlineData(350, false)]
    // An app that isn't kept awake gets none, so all of these are real.
    [InlineData(120, false)]
    public async Task AnAppThatOnlyAzureAsksForIsHardlyUsed(int aDay, bool expected)
    {
        Used("Requests", [.. Enumerable.Range(0, 30).Select(day => ($"{new DateOnly(2026, 11, 15).AddDays(day):yyyy-MM-dd}", day == 20 ? 5000 : aDay))]);
        var shop = await Shop();
        Assert.Equal(expected ? ["Hardly used. Nearly all of its requests are Azure's own, to keep it awake."] : [], shop.Concerns);
    }

    [Fact]
    public async Task AFunctionAppThatCountsExecutionsIsAskedForThose()
    {
        Used("OnDemandFunctionExecutionCount", ("2026-12-13", 3));
        Assert.Equal(new(new(2026, 12, 13), 3, "requests"), (await Shop()).Usage);
    }

    [Fact]
    public async Task WhatIsOutOfDateOrLeftBehindIsWorthALook()
    {
        app.Providers.Answer("sub-1/resources", """
            {"value":[{"id":"/subscriptions/sub-1/resourceGroups/web/providers/Microsoft.Web/sites/shop","name":"shop","type":"Microsoft.Web/sites","location":"eastus"},
                      {"id":"/subscriptions/sub-1/resourceGroups/web/providers/microsoft.insights/components/shop","name":"shop insights","type":"microsoft.insights/components","location":"eastus"},
                      {"id":"/subscriptions/sub-1/resourceGroups/web/providers/microsoft.alertsmanagement/smartDetectorAlertRules/current","name":"current","type":"microsoft.alertsmanagement/smartDetectorAlertRules","location":"global"},
                      {"id":"/subscriptions/sub-1/resourceGroups/web/providers/microsoft.alertsmanagement/smartDetectorAlertRules/elsewhere","name":"elsewhere","type":"microsoft.alertsmanagement/smartDetectorAlertRules","location":"global"},
                      {"id":"/subscriptions/sub-1/resourceGroups/web/providers/microsoft.alertsmanagement/smartDetectorAlertRules/old","name":"old","type":"microsoft.alertsmanagement/smartDetectorAlertRules","location":"global"}]}
            """);
        // These two APIs answer in small letters.
        app.Providers.Answer("smartDetectorAlertRules", """
            {"value":[{"id":"/subscriptions/sub-1/resourcegroups/web/providers/microsoft.alertsmanagement/smartdetectoralertrules/current","properties":{"scope":["/subscriptions/sub-1/resourcegroups/web/providers/microsoft.insights/components/shop"]}},
                      {"id":"/subscriptions/sub-1/resourcegroups/web/providers/microsoft.alertsmanagement/smartdetectoralertrules/elsewhere","properties":{"scope":["/subscriptions/sub-9/resourcegroups/web/providers/microsoft.insights/components/shop"]}},
                      {"id":"/subscriptions/sub-1/resourcegroups/web/providers/microsoft.alertsmanagement/smartdetectoralertrules/old","properties":{"scope":["/subscriptions/sub-1/resourcegroups/web/providers/microsoft.insights/components/blog"]}}]}
            """);
        static object Advice(string kind, string problem, string feature = null, string date = null) => new
        {
            properties = new
            {
                resourceMetadata = new { resourceId = "/subscriptions/sub-1/resourcegroups/web/providers/microsoft.web/sites/shop" },
                shortDescription = new { problem },
                extendedProperties = kind is null ? null : new { recommendationSubCategory = kind, retirementFeatureName = feature, retirementDate = date }
            }
        };
        app.Providers.Answer("Microsoft.Advisor/recommendations", JsonSerializer.Serialize(new
        {
            value = new[]
            {
                Advice("ServiceUpgradeAndRetirement", "Migrate", ".NET 8", "2026-11-10"),
                Advice("ServiceUpgradeAndRetirement", "Prepare", "Something", "2028-09-30"),
                Advice("ServiceUpgradeAndRetirement", "Use the latest API"),
                Advice("ZoneResiliency", "Pay for a second zone"),
                Advice(null, "No details")
            }
        }));
        await Connect();
        var resources = (await app.Dashboard()).Connections[0].Snapshots.Single(snapshot => snapshot.Source == "resources").Data.Resources;
        Assert.Equal(["shop Now: Support for .NET 8 ended Nov 10, 2026.|Support for Something ends Sep 30, 2028.",
                "old IfItCosts: Left over. The Application Insights it watched, blog, was deleted."],
            resources.Where(resource => resource.Concerns.Count > 0).Select(resource => $"{resource.Name} {resource.Urgency}: {string.Join("|", resource.Concerns)}"));
    }

    [Theory]
    [InlineData("2027-12-14", "Worth a look Name Why This month shop Support for .NET 8 ends Dec 14, 2027. Dismiss – 1 resource")]
    [InlineData("2027-12-15", "Worth a look 1 that costs nothing or can wait Name Why This month shop Support for .NET 8 ends Dec 15, 2027. Dismiss – 1 resource")]
    public async Task WhatStaysSupportedForAYearCanWait(string end, string expected)
    {
        app.Providers.Answer("sub-1/more", """{"value":[]}""");
        app.Providers.Answer("CostManagement/query", NoCosts);
        Ends((".NET 8", end));
        await Connect();
        await app.Start();
        Assert.Contains(expected, await app.Read("/"));
    }

    [Fact]
    public async Task WhatIsDismissedIsFoldedUntilItIsShownAgain()
    {
        const string Listed = "Worth a look Name Why This month shop No requests in three months. Dismiss $3.75 All 2 resources";
        Used("Requests");
        var shop = await Shop();
        await app.Start();
        Assert.Contains(Listed, await app.Read("/"));

        var dashboards = app.Get<DashboardService>();
        await dashboards.Dismiss(shop, Urgency.IfItCosts);
        // A second click changes nothing.
        await dashboards.Dismiss(shop, Urgency.IfItCosts);
        var home = await app.Read("/");
        Assert.Contains("1 dismissed Name Why This month shop No requests in three months. Show again $3.75 All 2 resources", home);
        Assert.DoesNotContain("Worth a look", home);
        await dashboards.Fold("Azure", isOpen: false);
        Assert.Contains("Azure Updated 10:00 AM 2 resources $4.50 this month", await app.Read("/"));
        await dashboards.Fold("Azure", isOpen: true);

        // Azure isn't particular about capitals in its IDs.
        await dashboards.ShowAgain(shop with { Id = shop.Id.ToUpperInvariant() });
        Assert.Contains(Listed, await app.Read("/"));
    }

    [Fact]
    public async Task WhatIsDismissedShowsAgainOnceItsSupportEndsWithinAYearOrThereIsAnotherReason()
    {
        const string DotNet = "Support for .NET 8 ends Jan 20, 2028.", Tls = "Support for TLS 1.1 ends Jan 25, 2028.";
        app.Providers.Answer("CostManagement/query", NoCosts);
        // Not being used would be another reason.
        Used("Requests", ("2026-12-14", 20), ("2027-01-18", 20));
        Ends((".NET 8", "2028-01-20"));
        var shop = await Shop();
        await app.Start();
        async Task Shows(string expected) => Assert.Contains($"Azure Updated {expected}", (await app.Read("/")).Replace("10:00 AM ", ""));
        async Task Dismiss(Urgency urgency) => await app.Get<DashboardService>().Dismiss(shop = await Listed(), urgency);

        await Shows($"Worth a look 1 that costs nothing or can wait Name Why This month shop {DotNet} Dismiss – All");
        await Dismiss(Urgency.Later);
        await app.Restart();
        await app.Start();
        await app.SyncAfter(TimeSpan.FromDays(35));
        await Shows($"1 dismissed Name Why This month shop {DotNet} Show again – All");

        // January 20, 2027 has passed.
        await app.SyncAfter(TimeSpan.FromDays(2));
        await Shows($"Worth a look Name Why This month shop {DotNet} Dismiss – All");
        await Dismiss(Urgency.Now);
        await app.SyncAfter(TimeSpan.FromDays(1));
        await Shows($"1 dismissed Name Why This month shop {DotNet} Show again – All");

        Ends((".NET 8", "2028-01-20"), ("TLS 1.1", "2028-01-25"));
        await app.SyncAfter(TimeSpan.FromDays(1));
        await Shows($"Worth a look Name Why This month shop {DotNet} {Tls} Dismiss – All");
        await Dismiss(Urgency.Now);
        // One that's solved isn't another reason.
        Ends(("TLS 1.1", "2028-01-25"));
        await app.SyncAfter(TimeSpan.FromDays(1));
        await Shows($"1 dismissed Name Why This month shop {Tls} Show again – All");

        // Once there was nothing left to look at, whatever comes up is new.
        Ends();
        await app.SyncAfter(TimeSpan.FromDays(1));
        await Shows("All 2 resources");
        Ends(("TLS 1.1", "2028-01-25"));
        await app.SyncAfter(TimeSpan.FromDays(1));
        await Shows($"Worth a look Name Why This month shop {Tls} Dismiss – All");
    }

    [Fact]
    public async Task WhatIsDismissedWhileItIsFreeShowsAgainOnceItCostsSomething()
    {
        Used("Requests");
        app.Providers.Answer("CostManagement/query", NoCosts);
        var shop = await Shop();
        await app.Start();
        await app.Get<DashboardService>().Dismiss(shop, Urgency.Later);
        Assert.Contains("1 dismissed Name Why This month shop No requests in three months. Show again –", await app.Read("/"));
        app.Providers.Answer("CostManagement/query", Costs);
        await app.SyncAfter(TimeSpan.FromDays(1));
        Assert.Contains("Worth a look Name Why This month shop No requests in three months. Dismiss $3.75", await app.Read("/"));

        // It was dismissed although it cost something, so it stays that when it no longer does.
        await app.Get<DashboardService>().Dismiss(shop, Urgency.IfItCosts);
        app.Providers.Answer("CostManagement/query", NoCosts);
        await app.SyncAfter(TimeSpan.FromDays(1));
        Assert.Contains("1 dismissed Name Why This month shop No requests in three months. Show again –", await app.Read("/"));
    }

    [Fact]
    public async Task ResourcesShowWithoutTheAdvice()
    {
        const string NotRegistered = """{"error":{"code":"MissingSubscriptionRegistration","message":"The subscription is not registered."}}""";
        app.Providers.Answer("smartDetectorAlertRules", NotRegistered, HttpStatusCode.Conflict);
        app.Providers.Answer("Microsoft.Advisor/recommendations", """{"error":{"code":"AuthorizationFailed","message":"No access."}}""", HttpStatusCode.Forbidden);
        Assert.Empty((await Shop()).Concerns);
        Assert.Empty((await app.Dashboard()).Alerts);
    }

    [Fact]
    public async Task HomeShowsWhatIsThereAndWhatItCostsAndTheAccountsPageOnlySettings()
    {
        Used("Requests");
        app.Providers.Answer("smartDetectorAlertRules", """
            {"value":[{"id":"/subscriptions/sub-1/resourceGroups/data/providers/Microsoft.Sql/servers/main","properties":{"scope":["/subscriptions/sub-1/resourceGroups/web/providers/microsoft.insights/components/blog"]}}]}
            """);
        AlsoCharged(("resourcegroups/web/providers/microsoft.web/sites/old", "20261130", 5), ("resourcegroups/web/providers/microsoft.web/sites/older", "20261130", 4));
        app.Providers.Answer("sub-1/more", """
            {"value":[{"id":"/subscriptions/sub-1/resourceGroups/Web/providers/Microsoft.Web/serverFarms/plan","name":"plan","type":"Microsoft.Web/serverFarms","location":"eastus"},
                      {"id":"/subscriptions/sub-1/resourceGroups/data/providers/Microsoft.Sql/servers/main","name":"main","type":"Microsoft.Sql/servers","location":"eastus"}]}
            """);
        var id = await Connect();
        await app.Start();
        var home = await app.Read("/");
        // What costs something comes first, and what doesn't is left for whoever wants to see it.
        Assert.Contains("Worth a look Name Why This month shop No requests in three months. Dismiss $3.75", home);
        Assert.Contains("1 that costs nothing or can wait Name Why This month main Left over. The Application Insights it watched, blog, was deleted. Dismiss –", home);
        Assert.Contains("All 3 resources By group", home);
        Assert.Contains("web 2 resources Not in 90 days $3.75 $7.50 data 1 resource – – –", home);
        // What's gone still counts in its month, and can still be picked for the graph.
        Assert.Contains("Azure – – – $16.50 $4.50 shop (Azure App Service) – – – $7.50 $3.75 Support – – – – $0.75 2 deleted – – – $9.00 –", home);
        Assert.Contains("All services Azure shop (Azure App Service) Support old (Azure App Service), deleted older (Azure App Service), deleted $0", home);
        await app.Get<DashboardService>().Fold("Azure", isOpen: false);
        Assert.Contains("Azure Updated 10:00 AM ! 1 worth a look 3 resources $4.50 this month Herrick.Dev", await app.Read("/"));

        var account = await app.Read($"/connections/{id}");
        Assert.Contains("Sync status", account);
        Assert.DoesNotContain("shop", account);
        Assert.DoesNotContain("$", account);
    }

    [Theory]
    [InlineData("pdf", true)]
    [InlineData("SITES", true)]
    [InlineData(" shop  pdf ", true)]
    [InlineData("pdf sql", false)]
    // It would find everything.
    [InlineData("microsoft", false)]
    public void AResourceIsFoundByTheWordsInItsNameGroupAndType(string text, bool isFound) =>
        Assert.Equal(isFound, new Resource("make-pdf", "Microsoft.Web/sites", "Shop", "eastus", null).Has(text));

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
    public async Task EveryPageOfThePastMonthsCounts()
    {
        var asked = new List<string>();
        app.Providers.Answer("CostManagement/query", (request, body) =>
        {
            asked.Add(body);
            // Azure ends several pages with an empty address, and a single one with null.
            return FakeProviders.Json(Costs.Replace("null", asked.Count == 1 ? $"\"{request.RequestUri}&$skiptoken=2\"" : "\"\""));
        });
        await Connect();
        Assert.Equal("$9.00", Assert.Single((await app.Dashboard()).Total).ToString());
        Assert.Equal(2, asked.Count);
        Assert.All(asked, body => Assert.Contains("2026-08-01T00:00:00Z", body));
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

        // The month those figures are for is over. The new one starts without any, and says what it leaves out.
        dashboard = await app.SyncAfter(TimeSpan.FromDays(17));
        Assert.Empty(dashboard.Total);
        Assert.Equal("Azure (last updated Dec 15, 2026)", Assert.Single(dashboard.Missing));
    }

    [Fact]
    public async Task ANewMonthTakesNothingAwayFromTheOnesBefore()
    {
        // The morning of December 31.
        app.Time.Now += TimeSpan.FromDays(16);
        await Connect();
        // Four hours into January, before Azure was asked about it.
        app.Time.Now += TimeSpan.FromHours(18);
        var dashboard = await app.Dashboard();
        Assert.Empty(dashboard.Total);
        Assert.Equal("$4.50", Assert.Single(dashboard.LastMonth).ToString());
        Assert.Equal("Azure (last updated yesterday, 10:00 AM)", Assert.Single(dashboard.Missing));
        Assert.Equal(["Nov $7.50", "Dec $4.50", "Jan $0.00"], dashboard.Trend.Months.Select(month => $"{month.Start:MMM} {month.Total}"));

        // January has nothing yet, rather than something to wonder about.
        await using var home = await OpenHome.In(app);
        var page = await home.Read();
        Assert.Contains("None yet this month. Last month was $4.50. Leaves out Azure (last updated yesterday, 10:00 AM)", page);
        Assert.Contains("Charges Sep Oct Nov Dec Jan Azure – – $7.50 $4.50 – shop (Azure App Service) – – $7.50 $3.75 – Support – – – $0.75 –", page);
        Assert.Contains("Nov $7.50 Dec $4.50 Jan $0.00 Charges", page);
        Assert.Contains("18 days ago 20 requests – $3.75", page);
        Assert.DoesNotContain("?", page);

        // It's due already, and then nothing is left out anymore.
        Assert.Empty((await app.SyncAfter(TimeSpan.Zero)).Missing);
    }

    [Fact]
    public async Task WhatIsAlreadyNextMonthForAzureGoesThereOnceItBegins()
    {
        // It's 8:00 PM on December 31, and January already for Azure.
        app.Providers.Answer("CostManagement/query", Costs.Replace("[0.75,20261214", "[0.75,20270101"));
        app.Time.Now += TimeSpan.FromDays(16) + TimeSpan.FromHours(10);
        await Connect();
        Assert.Equal("$4.50", Assert.Single((await app.Dashboard()).Total).ToString());
        app.Time.Now += TimeSpan.FromHours(5);
        var dashboard = await app.Dashboard();
        Assert.Equal(("$0.75", "$3.75"), (Assert.Single(dashboard.Total).ToString(), Assert.Single(dashboard.LastMonth).ToString()));
        // By February, a few hours aren't what January cost.
        app.Time.Now += TimeSpan.FromDays(31);
        dashboard = await app.Dashboard();
        Assert.Null(dashboard.LastMonth);
        Assert.Equal(["Nov $7.50", "Dec $3.75", "Feb $0.00"], dashboard.Trend.Months.Select(month => $"{month.Start:MMM} {month.Total}"));
        Assert.Equal("shop (Azure App Service)", Assert.Single(Assert.Single(dashboard.Spending).Charges).Item);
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
        var dashboard = await app.SyncAfter(TimeSpan.FromDays(1));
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
