using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Herrick.Dev.Data;
using Herrick.Dev.Services;

namespace Herrick.Dev.Tests;

/// <summary>How the month is going, and how amounts and estimates are worded. Today is December 15, 2026.</summary>
public sealed class SpendingTests : IAsyncDisposable
{
    readonly TestApp app = new();

    public SpendingTests()
    {
        app.Providers.Answer("brightdata.com/status", """{"customer":"example"}""");
        app.Providers.Answer("/customer/balance", """{"balance":50}""");
        app.Providers.Answer("/2/usage/tweets", """{"data":{"project_id":"1234"}}""");
        app.Providers.Answer("/2/usage/credits", """{"data":{"total_balance":20}}""");
    }

    public ValueTask DisposeAsync() => app.DisposeAsync();

    // Bright Data only gives the days it's asked for.
    void Charge(params (string Date, decimal Amount)[] days) => app.Providers.Answer("/costs/export/json", (_, body) =>
    {
        var (from, to) = ((string)JsonNode.Parse(body)["from"], (string)JsonNode.Parse(body)["to"]);
        return FakeProviders.Json(JsonSerializer.Serialize(days.Where(day => string.CompareOrdinal(day.Date, from) >= 0 && string.CompareOrdinal(day.Date, to) < 0)
            .ToDictionary(day => day.Date, day => new Dictionary<string, decimal> { ["Web Unlocker"] = day.Amount })));
    });

    async Task<Dashboard> Connect()
    {
        await app.Connect("brightdata", new() { Secrets = new() { ["ApiKey"] = "bright-key" } });
        return await app.Dashboard();
    }

    Task ConnectX() => app.Connect("x", new() { Secrets = new() { ["BearerToken"] = "x-token" } });

    [Fact]
    public async Task ChargesAddUpDayByDayBesideLastMonths()
    {
        Charge(("2026-11-02", 4), ("2026-11-30", 6), ("2026-12-01", 1.5m), ("2026-12-14", 2));
        var trend = (await Connect()).Trend;
        Assert.Equal([.. Enumerable.Repeat("$1.50", 13), "$3.50", "$3.50"], trend.ThisMonth.Select(money => $"{money}"));
        Assert.Equal(["$0.00", .. Enumerable.Repeat("$4.00", 28), "$10.00"], trend.LastMonth.Select(money => $"{money}"));
    }

    [Theory]
    [InlineData("2026-08-01", "$0.00 Aug $5.00 Sep $0.00 Oct $0.00 Nov $0.00 Dec $2.00")]
    [InlineData("2026-10-31", "$0.00 Oct $5.00 Nov $0.00 Dec $2.00")]
    // The lines already show these two, and July was too long ago.
    [InlineData("2026-11-01", "$5.00")]
    [InlineData("2026-07-31", "$0.00")]
    public async Task ThePastMonthsAreThereFromTheFirstWithCharges(string first, string expected)
    {
        Charge((first, 5), ("2026-12-14", 2));
        await Connect();
        await app.Start();
        Assert.Contains($"November 30: {expected} Bright Data balance", await app.Read("/"));
    }

    [Fact]
    public async Task TheGraphCanShowOneAccountOrServiceOverTheSameMonths()
    {
        app.Providers.Answer("/costs/export/json", """
            {"2026-09-02":{"SERP API":3},"2026-11-02":{"Web Unlocker":4},"2026-12-14":{"Web Unlocker":1,"SERP API":2}}
            """);
        var dashboard = await Connect();
        var account = Assert.Single(dashboard.Spending);
        Assert.Equal(["Sep $3.00", "Oct $0.00", "Nov $4.00", "Dec $3.00"], dashboard.TrendOf(account).Months.Select(month => $"{month.Start:MMM} {month.Total}"));
        var (serp, unlocker) = (dashboard.TrendOf(account, account.Charges[0]), dashboard.TrendOf(account, account.Charges[1]));
        Assert.Equal(["Sep $3.00", "Oct $0.00", "Nov $0.00", "Dec $2.00"], serp.Months.Select(month => $"{month.Start:MMM} {month.Total}"));
        Assert.Equal([.. Enumerable.Repeat("$0.00", 13), "$2.00", "$2.00"], serp.ThisMonth.Select(money => $"{money}"));
        // September is there too, although this one cost nothing yet.
        Assert.Equal(["Sep $0.00", "Oct $0.00", "Nov $4.00", "Dec $1.00"], unlocker.Months.Select(month => $"{month.Start:MMM} {month.Total}"));
        // At first it's all of them, in this month and the last.
        await app.Start();
        var home = await app.Read("/");
        Assert.Contains("All services Bright Data SERP API Web Unlocker $0 $2 $4", home);
        Assert.Contains("December 15: $3.00 November 15: $4.00 November 16: $4.00", home);
        Assert.Contains("November 30: $4.00 Sep $3.00 Oct $0.00 Nov $4.00 Dec $3.00", home);
    }

    [Fact]
    public async Task ChargesFromLongAgoAloneAreStillInTheGraph()
    {
        Charge(("2026-09-10", 7));
        Assert.Null((await Connect()).Pace);
        await app.Start();
        var home = await app.Read("/");
        Assert.Contains("None yet this month. Last month had no charges.", home);
        Assert.Contains("November 30: $0.00 Sep $7.00 Oct $0.00 Nov $0.00 Dec $0.00", home);
    }

    [Theory]
    [InlineData(0, "$31.00")]
    // Today isn't over, so what's usual still counts.
    [InlineData(0.5, "$31.00")]
    [InlineData(6, "$36.00")]
    public async Task ThePaceIsWhatTheMonthComesToAtTheUsualRate(decimal today, string expected)
    {
        Charge(("2026-12-01", 10), ("2026-12-14", 4), ("2026-12-15", today));
        Assert.Equal(expected, $"{(await Connect()).Pace}");
    }

    [Fact]
    public async Task ThePaceTakesAFewDaysAndEveryAccount()
    {
        Charge(("2026-12-10", 5));
        Assert.NotNull((await Connect()).Pace);
        Charge(("2027-01-01", 5));
        Assert.Null((await app.SyncAfter(TimeSpan.FromDays(19))).Pace);
        Assert.Equal("$51.67", $"{(await app.SyncAfter(TimeSpan.FromDays(1))).Pace}");
        // It would only go down while nothing new is known.
        app.Providers.Answer("/costs/export/json", "", HttpStatusCode.BadGateway);
        Assert.NotNull((await app.SyncAfter(TimeSpan.FromDays(1))).Pace);
        Assert.Null((await app.SyncAfter(TimeSpan.FromDays(1))).Pace);
    }

    [Fact]
    public async Task WithoutChargesThereIsNothingToDraw()
    {
        Charge();
        var dashboard = await Connect();
        Assert.Null(dashboard.Trend);
        Assert.Null(dashboard.Pace);
        // A refund isn't a charge.
        Charge(("2026-12-03", -5));
        Assert.Null((await app.SyncAfter(TimeSpan.FromDays(1))).Trend);
    }

    [Fact]
    public async Task HomeSaysHowTheMonthIsGoing()
    {
        Charge(("2026-11-15", 8), ("2026-12-01", 14));
        await Connect();
        await ConnectX();
        await app.Start();
        var home = await app.Read("/");
        Assert.Contains("$14.00 so far, on pace for about $31. Last month was $8.00. Leaves out X (before 10:00 AM)", home);
        Assert.Contains("December 14: $14.00 November 14: $0.00 December 15: $14.00 November 15: $8.00 November 16: $8.00", home);
        // The 30 days begin on November 16.
        Assert.Contains("Bright Data balance $50.00 Lasts about 3 months $0.00 spent in the last 7 days $14.00 spent in the last 30 days", home);
        // It was only just connected.
        Assert.Contains("X balance $20.00 $0.00 spent since 10:00 AM", home);
    }

    [Fact]
    public async Task ANewMonthBeginsWithNothing()
    {
        Charge(("2026-12-03", 6));
        await Connect();
        app.Time.Now += TimeSpan.FromDays(17);
        await app.Start();
        var home = await app.Read("/");
        while (!home.Contains("January"))
        {
            await Task.Delay(50);
            home = await app.Read("/");
        }
        Assert.Contains("None yet this month. Last month was $6.00.", home);
        Assert.Contains("January 1: $0.00 December 1: $0.00", home);
    }

    [Fact]
    public async Task ACardThatIsClosedKeepsItsOverviewAndStaysThatWay()
    {
        Charge(("2026-11-02", 6), ("2026-12-03", 2));
        await Connect();
        await app.Start();
        Assert.Contains("Charges by service", await app.Read("/"));
        await app.Get<DashboardService>().Fold("Spending", isOpen: false);
        // Twice, as it can be on two pages at once.
        await app.Get<DashboardService>().Fold("Spending", isOpen: false);
        await app.Restart();
        await app.Start();
        var home = await app.Read("/");
        Assert.Contains("Spending Updated 10:00 AM $2.00 so far", home);
        Assert.Contains("Last month was $6.00.", home);
        Assert.DoesNotContain("Charges by service", home);
        Assert.DoesNotContain("balance", home);
        await app.Get<DashboardService>().Fold("Spending", isOpen: true);
        Assert.Contains("Charges by service", await app.Read("/"));
    }

    [Fact]
    public async Task AnAccountThatDoesNotKnowTheNewMonthStillKnowsTheOnesBefore()
    {
        Charge(("2026-10-02", 3), ("2026-12-03", 6));
        await Connect();
        await ConnectX();
        app.Providers.Answer("/costs/export/json", "", HttpStatusCode.BadGateway);
        var dashboard = await app.SyncAfter(TimeSpan.FromDays(17));
        string[] months = ["Oct $3.00", "Nov $0.00", "Dec $6.00", "Jan $0.00"];
        Assert.Equal(months, dashboard.Trend.Months.Select(month => $"{month.Start:MMM} {month.Total}"));
        Assert.Equal(months, dashboard.TrendOf(dashboard.Spending[0]).Months.Select(month => $"{month.Start:MMM} {month.Total}"));
        await using var home = await OpenHome.In(app);
        var page = await home.Read();
        Assert.Contains("$0.00 so far. Last month was $6.00, without X. Leaves out Bright Data (last updated Dec 15, 2026)", page);
        Assert.Contains("Charges Sep Oct Nov Dec Jan Bright Data – $3.00 – $6.00 – Web Unlocker – $3.00 – $6.00 – X – – – – $0.00", page);
        Assert.DoesNotContain("?", page);

        // By February, January is over and nobody asked what it cost. X still knows.
        dashboard = await app.SyncAfter(TimeSpan.FromDays(31));
        var account = dashboard.Spending[0];
        Assert.Equal(["$3.00", "", "$6.00", null, ""], account.Months.Select(month => month is null ? null : string.Join(" + ", month)));
        Assert.Equal(["Oct $3.00", "Nov $0.00", "Dec $6.00", "Jan $0.00", "Feb $0.00"], dashboard.Trend.Months.Select(month => $"{month.Start:MMM} {month.Total}"));
        string[] known = ["Oct $3.00", "Nov $0.00", "Dec $6.00", "Feb $0.00"];
        Assert.Equal(known, dashboard.TrendOf(account).Months.Select(month => $"{month.Start:MMM} {month.Total}"));
        Assert.Equal(known, dashboard.TrendOf(account, account.Charges[0]).Months.Select(month => $"{month.Start:MMM} {month.Total}"));
        Assert.Empty(dashboard.TrendOf(account).LastMonth);
    }

    [Theory]
    [InlineData(0, "less than a day")]
    [InlineData(1, "about a day")]
    [InlineData(13, "about 13 days")]
    [InlineData(14, "about 2 weeks")]
    [InlineData(59, "about 8 weeks")]
    [InlineData(60, "about 2 months")]
    [InlineData(729, "about 24 months")]
    [InlineData(730, "over two years")]
    public void HowLongSomethingLastsIsRounded(int days, string expected) => Assert.Equal(expected, Clock.Roughly(days));

    [Theory]
    [InlineData(1234.5, "USD", "$1,234.50", "$1,235")]
    [InlineData(-3, "USD", "-$3.00", "-$3")]
    [InlineData(2.5, "EUR", "€2.50", "€2.50")]
    [InlineData(0.001, "GBP", "<£0.01", "<£0.01")]
    [InlineData(12, "SEK", "SEK 12.00", "SEK 12")]
    public void MoneyIsWrittenInItsCurrency(decimal amount, string currency, string exactly, string roughly) =>
        Assert.Equal((exactly, roughly), new Money(amount, currency) is var money ? ($"{money}", money.Roughly) : default);
}
