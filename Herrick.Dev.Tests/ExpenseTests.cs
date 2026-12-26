using Herrick.Dev.Data;
using Herrick.Dev.Services;
using Microsoft.EntityFrameworkCore;

namespace Herrick.Dev.Tests;

/// <summary>What the user adds by hand, and totals that mix it with the rest. Today is December 15, 2026.</summary>
public sealed class ExpenseTests : IAsyncDisposable
{
    readonly TestApp app = new();

    public ValueTask DisposeAsync() => app.DisposeAsync();

    async Task<Dashboard> Add(params ManualEntry[] entries)
    {
        await using var db = await app.Get<IDbContextFactory<AppDb>>().CreateDbContextAsync();
        db.ManualEntries.AddRange(entries);
        await db.SaveChangesAsync();
        return await app.Dashboard();
    }

    static ManualEntry Entry(string name, decimal? amount, string date, Repeats repeats = Repeats.Never, string currency = "USD") =>
        new() { Name = name, Amount = amount, Date = DateOnly.Parse(date), Repeats = repeats, Currency = currency };

    [Theory]
    [InlineData(Repeats.Never, "2026-03-31", "2026-03-31")]
    [InlineData(Repeats.Monthly, "2026-03-31", "2026-12-31")]
    // The day comes back after a shorter month.
    [InlineData(Repeats.Monthly, "2026-10-31", "2026-12-31")]
    [InlineData(Repeats.Monthly, "2026-12-15", "2026-12-15")]
    [InlineData(Repeats.Yearly, "2024-12-14", "2027-12-14")]
    [InlineData(Repeats.Yearly, "2027-05-01", "2027-05-01")]
    public void TheNextDateCountsForwardFromTheFirst(Repeats repeats, string date, string expected) =>
        Assert.Equal(DateOnly.Parse(expected), Entry("", null, date, repeats).Next(new(2026, 12, 15)));

    [Theory]
    [InlineData(Repeats.Never, "2026-12-01", 1)]
    [InlineData(Repeats.Never, "2026-11-30", 0)]
    [InlineData(Repeats.Never, "2026-12-16", 0)]
    [InlineData(Repeats.Monthly, "2026-01-10", 1)]
    [InlineData(Repeats.Monthly, "2026-01-20", 0)]
    [InlineData(Repeats.Yearly, "2020-12-05", 1)]
    [InlineData(Repeats.Yearly, "2020-06-05", 0)]
    public void OnlyChargesSoFarThisMonthCount(Repeats repeats, string date, int expected) =>
        Assert.Equal(expected, Entry("", 1, date, repeats).Charges(new(2026, 12, 1), new(2026, 12, 15)));

    [Fact]
    public async Task ExpensesAddedByHandAreInTheTotal()
    {
        var dashboard = await Add(Entry("Conference", 25, "2026-12-03"), Entry("Hosting", 10, "2026-01-05", Repeats.Monthly), Entry("Server", 8, "2026-12-04", currency: "EUR"));
        Assert.Equal(["$35.00", "€8.00"], dashboard.Total.Select(money => money.ToString()).Order());
        var line = Assert.Single(dashboard.Spending);
        Assert.Equal(["Conference $25.00 $0.00", "Hosting $10.00 $10.00", "Server €8.00 €0.00"], line.Charges.Select(charge => $"{charge.Item} {charge.ThisMonth} {charge.LastMonth}"));
        Assert.Equal("$10.00", Assert.Single(line.LastMonth).ToString());
        Assert.Empty(dashboard.Missing);
        // A purchase that was made once doesn't come back.
        Assert.Equal(["Hosting"], dashboard.Renewals.Select(line => line.Name));
        Assert.Equal("$10.00", Assert.Single(dashboard.DueSoon).ToString());
    }

    [Theory]
    [InlineData(Repeats.Yearly, "2020-12-22", "Membership is due in 7 days.")]
    [InlineData(Repeats.Yearly, "2020-12-23", null)]
    [InlineData(Repeats.Monthly, "2020-12-16", null)]
    [InlineData(Repeats.Never, "2027-01-14", "Membership is due in 30 days.")]
    [InlineData(Repeats.Never, "2027-01-15", null)]
    public async Task PaymentsAreAnnouncedInTimeToCancel(Repeats repeats, string date, string expected) =>
        Assert.Equal(expected, (await Add(Entry("Membership", 99, date, repeats))).Alerts.SingleOrDefault()?.Title);

    [Theory]
    [InlineData("2027-01-10", "example.io expires in 26 days.", false)]
    [InlineData("2026-12-15", "example.io expires today.", false)]
    [InlineData("2026-12-12", "example.io expired 3 days ago.", true)]
    [InlineData("2026-12-01", null, false)]
    public async Task WhatExpiresIsAnnouncedAMonthAhead(string date, string expected, bool isCritical)
    {
        var alert = (await Add(Entry("example.io", null, date))).Alerts.SingleOrDefault();
        Assert.Equal((expected, isCritical), (alert?.Title, alert?.IsCritical ?? false));
    }

    [Theory]
    [InlineData(1234.5, "USD", "$1,234.50")]
    [InlineData(-3, "USD", "-$3.00")]
    [InlineData(0.001, "GBP", "<£0.01")]
    [InlineData(12, "SEK", "SEK 12.00")]
    public void MoneyIsWrittenInItsCurrency(double amount, string currency, string expected) =>
        Assert.Equal(expected, new Money((decimal)amount, currency).ToString());
}
