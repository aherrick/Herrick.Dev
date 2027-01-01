using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Herrick.Dev.Providers;
using Herrick.Dev.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Logging;

namespace Herrick.Dev.Tests;

/// <summary>Site checks make real connections, to see real certificates. Here they go to a site on this PC.</summary>
public sealed class WebsiteTests : IAsyncLifetime
{
    readonly TestApp app = new();
    readonly List<string> visits = [];
    WebApplication site;
    X509Certificate2 certificate;
    string http;
    string https;

    public async ValueTask InitializeAsync()
    {
        app.Providers.Answer("data.iana.org/rdap/dns.json", """{"services":[[["com","net"],["https://registry.example/v1/"]]]}""");
        app.Providers.Answer("registry.example/v1/domain/example.com", """
            {"events":[{"eventAction":"registration","eventDate":"2020-01-02T00:00:00Z"},{"eventAction":"expiration","eventDate":"2026-12-30T12:00:00Z"}],
             "entities":[{"roles":["abuse"]},{"roles":["registrar"],"vcardArray":["vcard",[["version",{},"text","4.0"],["fn",{},"text","Example Registrar"]]],
               "links":[{"rel":"self","type":"application/rdap+json","href":"https://registry.example/7"},{"rel":"about","type":"text/html","href":"https://registrar.example"}]}]}
            """);

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
        using var draft = request.CreateSelfSigned(app.Time.Now.AddYears(-1), app.Time.Now.AddDays(5));
        // Windows only serves a certificate whose key it has stored.
        certificate = X509CertificateLoader.LoadPkcs12(draft.Export(X509ContentType.Pfx), null);

        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.Listen(IPAddress.Loopback, 0);
            kestrel.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate));
        });
        site = builder.Build();
        site.MapGet("/{page}", (string page) =>
        {
            visits.Add(page);
            // A blip fails once.
            return page == "down" || (page == "blip" && visits.Count == 1) ? Results.StatusCode(503) : Results.Ok();
        });
        await site.StartAsync();
        (http, https) = (site.Urls.First(url => url.StartsWith("http:")), site.Urls.First(url => url.StartsWith("https:")));
    }

    public async ValueTask DisposeAsync()
    {
        await app.DisposeAsync();
        await site.DisposeAsync();
        certificate.Dispose();
    }

    Task Connect(string sites, string domains = "") => app.Connect("websites", new() { Settings = new() { ["Pages"] = sites, ["Domains"] = domains } });

    [Fact]
    public async Task ASiteThatAnswersIsUp()
    {
        await Connect($"{http}/home");
        var dashboard = await app.Dashboard();
        Assert.Equal((true, null), Assert.Single(dashboard.Sites).Item is var check ? (check.IsUp, check.CertificateExpires) : default);
        Assert.Empty(dashboard.Alerts);
    }

    [Fact]
    public async Task ASiteThatFailsTwiceIsDown()
    {
        await Connect($"{http}/down");
        var alert = Assert.Single((await app.Dashboard()).Alerts);
        Assert.Equal((true, "127.0.0.1 is down.", "Visitors get 503 Service Unavailable.", "Open site"),
            (alert.IsCritical, alert.Title, alert.Detail, alert.Action));
        Assert.Equal(["down", "down"], visits);
    }

    [Theory]
    [InlineData(0, "Websites Updated 10:00 AM ✕ 2 down ✓ 1 up First certificate expires Dec 20 (in 5 days) Renewals Updated 10:00 AM example.com Dec 30 (in 15 days) Herrick.Dev")]
    [InlineData(6, "✕ 2 down ✓ 1 up A certificate expired Dec 20 (yesterday) Renewals Updated Dec 15 example.com Dec 30 (in 9 days) Herrick.Dev")]
    public async Task ClosedCardsSayHowTheSitesAreAndWhatExpiresNext(int daysLater, string expected)
    {
        await Connect($"{http}/home\n{http}/down\n{https}/home", "example.com");
        await app.Start();
        await app.Get<DashboardService>().Fold("Websites", isOpen: false);
        await app.Get<DashboardService>().Fold("Renewals", isOpen: false);
        app.Time.Now += TimeSpan.FromDays(daysLater);
        Assert.Contains(expected, await app.Read("/"));
    }

    [Fact]
    public async Task ASiteThatFailsOnceIsStillUp()
    {
        await Connect($"{http}/blip");
        Assert.True(Assert.Single((await app.Dashboard()).Sites).Item.IsUp);
        Assert.Equal(2, visits.Count);
    }

    [Fact]
    public async Task ACertificateAboutToExpireNeedsAttention()
    {
        await Connect($"{https}/home");
        var dashboard = await app.Dashboard();
        Assert.Equal(new DateTimeOffset(certificate.NotAfter), Assert.Single(dashboard.Sites).Item.CertificateExpires);
        Assert.Equal(["The certificate for 127.0.0.1 expires in 5 days.", "127.0.0.1 is down."], dashboard.Alerts.Select(alert => alert.Title));
        Assert.Equal("Visitors get a certificate browsers don't trust.", dashboard.Alerts[1].Detail);
        var news = app.Get<News>();
        Assert.Equal(2, news.Take(dashboard).Count);
        app.Time.Now += TimeSpan.FromDays(1);
        Assert.Empty(news.Take(await app.Dashboard()));

        // Once it has expired, that's all there is to say.
        app.Time.Now += TimeSpan.FromDays(5);
        Assert.Equal("The certificate for 127.0.0.1 expired yesterday.", Assert.Single(news.Take(await app.Dashboard())).Title);
    }

    [Fact]
    public async Task ASiteNobodyAnswersForIsDown()
    {
        await site.StopAsync();
        await Connect($"{http}/home");
        Assert.Equal("a refused connection", Assert.Single((await app.Dashboard()).Sites).Item.Problem);
    }

    [Fact]
    public async Task ASiteIsNotCalledDownWhenThisPcIsOffline()
    {
        await Connect($"{http}/home");
        await site.StopAsync();
        app.Providers.IsOffline = true;
        var dashboard = await app.SyncAfter(TimeSpan.FromMinutes(5));
        Assert.Equal("This PC is offline.", Assert.Single(dashboard.Alerts).Title);
        Assert.True(Assert.Single(dashboard.Sites).Item.IsUp);
    }

    [Fact]
    public async Task DomainsShowWhenTheirRegistrationRunsOut()
    {
        await Connect($"{http}/home", "example.com");
        var dashboard = await app.Dashboard();
        Assert.Equal(("example.com", "Domain", new DateOnly(2026, 12, 30)), Assert.Single(dashboard.Renewals) is var line ? (line.Name, line.Kind, line.Date) : default);
        Assert.Equal(("example.com expires in 15 days.", "Renew it with Example Registrar, or its sites and email stop.", "https://registrar.example"),
            Assert.Single(dashboard.Alerts) is var alert ? (alert.Title, alert.Detail, alert.Url) : default);
    }

    [Theory]
    [InlineData("2027-01-15", null, false)]
    [InlineData("2027-01-14", "example.com expires in 30 days.", false)]
    [InlineData("2026-12-15", "example.com expires today.", false)]
    [InlineData("2026-12-12", "example.com expired 3 days ago.", true)]
    [InlineData("2026-12-01", null, false)]
    public async Task WhatExpiresIsAnnouncedAMonthAhead(string date, string expected, bool isCritical)
    {
        app.Providers.Answer("domain/example.com", $$"""{"events":[{"eventAction":"expiration","eventDate":"{{date}}T12:00:00Z"}]}""");
        await Connect($"{http}/home", "example.com");
        var alert = (await app.Dashboard()).Alerts.SingleOrDefault();
        Assert.Equal((expected, isCritical), (alert?.Title, alert?.IsCritical ?? false));
    }

    [Fact]
    public async Task ARegistryMayNotSayWhoTheRegistrarIs()
    {
        app.Providers.Answer("domain/example.com", """{"events":[{"eventAction":"expiration","eventDate":"2026-12-30T12:00:00Z"}]}""");
        await Connect($"{http}/home", "example.com");
        Assert.Equal(("Renew it with your registrar, or its sites and email stop.", null),
            Assert.Single((await app.Dashboard()).Alerts) is var alert ? (alert.Detail, alert.Url) : default);
    }

    [Theory]
    [InlineData("example.io", "The .io registry doesn't publish expiry dates, so leave out example.io.")]
    [InlineData("typo.net", "The .net registry has no domain called typo.net.")]
    public async Task ADomainThatCannotBeLookedUpIsExplainedRightAway(string domain, string expected)
    {
        app.Providers.Answer("domain/typo.net", "", HttpStatusCode.NotFound);
        Assert.Equal(expected, (await Assert.ThrowsAsync<ProviderException>(() => Connect($"{http}/home", domain))).Message);
    }

    [Fact]
    public async Task AddressesAreCheckedAndCompleted()
    {
        var access = new Access { Settings = new() { ["Pages"] = " example.com \n\nhttp://example.net/shop\nexample.com", ["Domains"] = "" } };
        Assert.Equal("2 sites", (await app.Provider("websites").Verify(access, default)).Name);
        Assert.Equal("https://example.com\nhttp://example.net/shop", access.Settings["Pages"]);
        Assert.Equal("ftp://example.com isn't a web address.", (await Assert.ThrowsAsync<ProviderException>(() => Connect("ftp://example.com"))).Message);
    }
}
