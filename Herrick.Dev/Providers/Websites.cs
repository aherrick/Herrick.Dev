using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using Herrick.Dev.Data;

namespace Herrick.Dev.Providers;

/// <summary>Whether the user's sites answer, when their certificates expire, and when their domains do.</summary>
public sealed class Websites(Api api, Network network) : Provider
{
    static readonly TimeSpan Patience = TimeSpan.FromSeconds(15);

    public override string Id => "websites";

    public override string Name => "Websites";

    public override string Shows => "Whether your sites are up, and when their certificates and domains expire";

    public override string SetupUrl => null;

    public override string[] Steps =>
    [
        "List the pages to visit. Each is opened every five minutes, as a visitor would.",
        "List any domains you own to see when their registration runs out. The answer comes from the domain's registry."
    ];

    public override string Charges => "Free. Your sites see an ordinary visit from this PC.";

    public override Field[] Fields =>
    [
        new("Pages", "Pages to check", "One on each line, such as https://example.com") { IsList = true },
        new("Domains", "Domains you own", "One on each line, such as example.com") { IsList = true, IsOptional = true }
    ];

    public override Source[] Sources =>
    [
        new("checks", "checks", Section.Websites, TimeSpan.FromMinutes(5), "nothing", Checks),
        new("domains", "domains", Section.Renewals, TimeSpan.FromDays(1), "nothing", Domains) { Setting = "Domains" }
    ];

    public override string ManageUrl => null;

    public override string Replace => "Edit list";

    public override async Task<Account> Verify(Access access, CancellationToken ct)
    {
        var sites = access.Lines("Pages").Select(line => line.Contains("://") ? line : $"https://{line}").Distinct().ToList();
        foreach (var site in sites)
        {
            if (!Uri.TryCreate(site, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            {
                throw new ProviderException(Problem.Setup, $"{site} isn't a web address.");
            }
        }
        access.Settings["Pages"] = string.Join('\n', sites);
        // Not every registry publishes expiry dates, so find out now rather than in every sync.
        await Domains(access, ct);
        return new(Id, sites.Count == 1 ? "1 site" : $"{sites.Count} sites", []);
    }

    async Task<SourceData> Checks(Access access, CancellationToken ct) =>
        new() { Sites = [.. await Task.WhenAll(access.Lines("Pages").Select(site => Check(site, ct)))] };

    // One failed visit is often a blip, so a site is only called down when two in a row fail.
    async Task<SiteCheck> Check(string site, CancellationToken ct) => await Visit(site, ct) is { IsUp: true } up ? up : await Visit(site, ct);

    async Task<SiteCheck> Visit(string site, CancellationToken ct)
    {
        DateTimeOffset? expires = null;
        var isTrusted = true;
        // A client of its own for each visit, as only a new connection shows the certificate. A redirect can bring a
        // second one, and visitors need both, so the earliest date counts.
        using var handler = new SocketsHttpHandler();
        handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
        {
            var date = new DateTimeOffset(((X509Certificate2)certificate).NotAfter);
            expires = expires < date ? expires : date;
            isTrusted &= errors == SslPolicyErrors.None;
            return errors == SslPolicyErrors.None;
        };
        using var http = new HttpClient(handler) { Timeout = Patience };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; Herrick.Dev)");
        try
        {
            using var response = await http.GetAsync(site, HttpCompletionOption.ResponseHeadersRead, ct);
            return new(site, response.IsSuccessStatusCode ? null : $"{(int)response.StatusCode} {response.ReasonPhrase}", expires);
        }
        catch (HttpRequestException e)
        {
            if (network.IsOffline)
            {
                throw new ProviderException(Problem.Offline, "This PC is offline.");
            }
            return new(site, isTrusted ? Reason(e.HttpRequestError) : "a certificate browsers don't trust", expires);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return new(site, $"no answer within {Patience.TotalSeconds} seconds", expires);
        }
    }

    static string Reason(HttpRequestError error) => error switch
    {
        HttpRequestError.NameResolutionError => "an address that can't be found",
        HttpRequestError.ConnectionError => "a refused connection",
        HttpRequestError.SecureConnectionError => "a failed secure connection",
        _ => "a broken answer"
    };

    async Task<SourceData> Domains(Access access, CancellationToken ct)
    {
        var domains = access.Lines("Domains");
        if (domains.Length == 0)
        {
            return new();
        }
        // IANA's list of which registry answers for which ending.
        var registries = (await api.Get("https://data.iana.org/rdap/dns.json", null, ct))["services"].AsArray();
        return new() { Renewals = [.. await Task.WhenAll(domains.Select(domain => Registration(domain, registries, ct)))] };
    }

    async Task<Renewal> Registration(string domain, JsonArray registries, CancellationToken ct)
    {
        var ending = domain[(domain.LastIndexOf('.') + 1)..].ToLowerInvariant();
        var registry = registries.FirstOrDefault(service => service[0].AsArray().Any(name => (string)name == ending))
            ?? throw new ProviderException(Problem.Setup, $"The .{ending} registry doesn't publish expiry dates. Add {domain} under Expenses instead.");
        JsonNode record;
        try
        {
            record = await api.Get($"{(string)registry[1][0]}domain/{Uri.EscapeDataString(domain)}", null, ct);
        }
        catch (ProviderException e) when (e.Problem == Problem.Setup)
        {
            throw new ProviderException(Problem.Setup, $"The .{ending} registry has no domain called {domain}.");
        }
        var expiry = record["events"]?.AsArray().FirstOrDefault(item => (string)item["eventAction"] == "expiration")
            ?? throw new ProviderException(Problem.Setup, $"The .{ending} registry doesn't say when {domain} expires. Add it under Expenses instead.");
        var registrar = record["entities"]?.AsArray().FirstOrDefault(entity => entity["roles"]?.AsArray().Any(role => (string)role == "registrar") == true);
        // Some registries add the registrar's own site. All of them give its name, on one line of a contact card.
        var page = registrar?["links"]?.AsArray().FirstOrDefault(link => (string)link["rel"] == "about" && (string)link["type"] == "text/html");
        var name = registrar?["vcardArray"]?[1].AsArray().FirstOrDefault(line => (string)line[0] == "fn");
        return new(domain, RenewalKind.Domain, (DateTimeOffset)expiry["eventDate"], (string)page?["href"], (string)name?[3]);
    }
}
