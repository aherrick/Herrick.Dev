using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Herrick.Dev.Components;
using Herrick.Dev.Components.Layout;
using Herrick.Dev.Components.Pages;
using Herrick.Dev.Data;
using Herrick.Dev.Providers;
using Herrick.Dev.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.Web.HtmlRendering;
using Microsoft.AspNetCore.Server.Kestrel.Transport.Sockets;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

// Every test has an app, a port and a data folder of its own, so they can all run at once.
[assembly: Xunit.v3.Parallelization(Mode = Xunit.Sdk.ParallelMode.All)]

namespace Herrick.Dev.Tests;

/// <summary>
/// The whole app, with fake providers, a clock to move and a data folder of its own. It only listens or syncs when a test
/// says so, and nothing reaches a real provider.
/// </summary>
public sealed partial class TestApp : IAsyncDisposable
{
    static TestApp() => CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");

    readonly string[] args;
    WebApplication app;
    Socket[] sockets;

    /// <param name="args">Added to the app's command line.</param>
    public TestApp(params string[] args)
    {
        this.args = args;
        Network = new FakeNetwork(Providers);
        Cli = new(Network);
        app = Build();
    }

    Network Network { get; }

    public FakeProviders Providers { get; } = new();

    public FakeCli Cli { get; }

    public TestClock Time { get; } = new();

    public string Folder { get; } = Directory.CreateTempSubdirectory("herrick-dev-test-").FullName;

    /// <summary>Another one each time the app opens.</summary>
    public int Port { get; private set; }

    public string Url => $"http://localhost:{Port}";

    public string SettingsPath => Path.Combine(Folder, "appsettings.json");

    WebApplication Build()
    {
        TakePort();
        return Server.Build(["--Port", $"{Port}", "--DataFolder", Folder, .. args], services =>
        {
            services.AddSingleton<HttpMessageHandler>(Providers);
            services.AddSingleton<TimeProvider>(Time);
            services.AddSingleton(Network);
            services.AddSingleton<Cli>(Cli);
            // Whatever the developer has cloned stays out of it.
            services.AddSingleton(new Clones(null));
            // The app listens with the sockets that have its port. Anywhere else it listens as usual, for a test to notice.
            services.Configure<SocketTransportOptions>(options => options.CreateBoundListenSocket = address =>
                Array.Find(sockets, socket => socket.LocalEndPoint.Equals(address)) ?? SocketTransportOptions.CreateDefaultBoundListenSocket(address));
        });
    }

    /// <summary>
    /// Keeps a port for the app until it listens, at both addresses of localhost. One that's only known to be free could be
    /// another program's by then.
    /// </summary>
    void TakePort()
    {
        // Windows picks one that's free at both.
        var first = SocketTransportOptions.CreateDefaultBoundListenSocket(new IPEndPoint(IPAddress.Loopback, 0));
        Port = ((IPEndPoint)first.LocalEndPoint).Port;
        sockets = [first, SocketTransportOptions.CreateDefaultBoundListenSocket(new IPEndPoint(IPAddress.IPv6Loopback, Port))];
    }

    public T Get<T>() => app.Services.GetRequiredService<T>();

    public Provider Provider(string id) => Get<IEnumerable<Provider>>().Single(provider => provider.Id == id);

    /// <summary>What the pages show. Whatever can be dismissed also has to be on its account's list of warnings or info.</summary>
    public async Task<Dashboard> Dashboard()
    {
        var dashboard = await Get<DashboardService>().Load();
        // These aren't about an account.
        string[] listed = ["the next time this PC is offline", "the next time something's wrong with the file", "if you change the settings and they still don't work",
            .. dashboard.Connections.SelectMany(dashboard.WarningsOf).Select(cause => cause.Again)];
        Assert.All(dashboard.Alerts, alert => Assert.Contains(alert.Again, listed));
        Assert.All(dashboard.Info, info => Assert.Contains(info.Again, dashboard.Connections.SelectMany(dashboard.InfoOf).Select(cause => cause.Again)));
        return dashboard;
    }

    /// <summary>The balances on record for an account, connected or not.</summary>
    public async Task<List<decimal>> Balances(int id)
    {
        await using var db = await Get<IDbContextFactory<AppDb>>().CreateDbContextAsync();
        return await db.Balances.Where(reading => reading.ConnectionId == id).Select(reading => reading.Amount).ToListAsync();
    }

    /// <summary>Lets some time pass, then does what the app does in the background every few seconds.</summary>
    public async Task<Dashboard> SyncAfter(TimeSpan time)
    {
        Time.Now += time;
        await Get<Worker>().Round(default);
        return await Dashboard();
    }

    /// <summary>Changes one part of the settings file, as the user would in an editor.</summary>
    public void FillIn(string part, string json)
    {
        var settings = JsonNode.Parse(File.ReadAllText(SettingsPath));
        settings[part] = JsonNode.Parse(json);
        File.WriteAllText(SettingsPath, settings.ToJsonString());
    }

    /// <summary>Listens and syncs, as it does for a user.</summary>
    public Task Start() => app.StartAsync();

    [GeneratedRegex("<[^>]*>|\\s+")]
    private static partial Regex Markup();

    [GeneratedRegex("<use href=\"([^#\"]*)#([^\"]*)\"")]
    private static partial Regex Icons();

    /// <summary>What a page says, without its markup, once the app has started. All of its icons have to exist.</summary>
    public async Task<string> Read(string page)
    {
        using var http = new HttpClient { BaseAddress = new(Url) };
        var html = await http.GetStringAsync(page);
        foreach (var file in Icons().Matches(html).GroupBy(icon => icon.Groups[1].Value, icon => icon.Groups[2].Value))
        {
            var drawn = await http.GetStringAsync(file.Key);
            Assert.All(file, icon => Assert.Contains($"<symbol id=\"{icon}\"", drawn));
        }
        return TextOf(html);
    }

    /// <summary>What a page says, without its markup.</summary>
    public static string TextOf(string html) =>
        string.Join(' ', Markup().Replace(WebUtility.HtmlDecode(html), " ").Split(' ', StringSplitOptions.RemoveEmptyEntries));

    /// <summary>Gives what takes a moment the time it needs, however busy the PC is.</summary>
    public static async Task Until(Func<Task<bool>> isSo)
    {
        for (var tries = 0; tries < 200 && !await isSo(); tries++)
        {
            await Task.Delay(50);
        }
    }

    /// <summary>Closes the app and opens it again with the same data.</summary>
    public async Task Restart()
    {
        await Close();
        app = Build();
    }

    async Task Close()
    {
        await app.StopAsync();
        await app.DisposeAsync();
        // An app that never listened still has them.
        Array.ForEach(sockets, socket => socket.Dispose());
    }

    /// <summary>Connects an account the way the page does: verify, test, save.</summary>
    public async Task<int> Connect(string providerId, Access access)
    {
        var (provider, connections) = (Provider(providerId), Get<ConnectionService>());
        var account = await connections.Verify(provider, access, default);
        var tests = new Dictionary<Source, Outcome>();
        foreach (var source in provider.SourcesFor(access.Settings))
        {
            tests[source] = await Get<SyncService>().Fetch(provider, source, access, default);
        }
        return await connections.Save(provider, account, access, tests, default);
    }

    /// <summary>Everything the app has written to disk but the settings file, as text.</summary>
    public string EverythingElseOnDisk()
    {
        SqliteConnection.ClearAllPools();
        return string.Concat(Directory.GetFiles(Folder, "*", SearchOption.AllDirectories).Where(file => file != SettingsPath)
            .Select(file => System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(file))));
    }

    public async ValueTask DisposeAsync()
    {
        await Close();
        // SQLite keeps its file open for the next connection until it's told to let go.
        SqliteConnection.ClearAllPools();
        Directory.Delete(Folder, recursive: true);
    }

    sealed class FakeNetwork(FakeProviders providers) : Network
    {
        public override bool IsOffline => providers.IsOffline;
    }
}

/// <summary>
/// The Home page for as long as it's open, when it changes by itself. There's no browser, so the test says when its tab comes
/// to the front or goes to the back.
/// </summary>
public sealed class OpenHome : IAsyncDisposable
{
    readonly AsyncServiceScope scope;
    readonly HtmlRenderer renderer;
    HtmlRootComponent page;
    Inside inside;

    OpenHome(TestApp app)
    {
        scope = app.Get<IServiceScopeFactory>().CreateAsyncScope();
        renderer = new(scope.ServiceProvider, app.Get<ILoggerFactory>());
        ((IHostEnvironmentNavigationManager)scope.ServiceProvider.GetRequiredService<NavigationManager>()).Initialize($"{app.Url}/", $"{app.Url}/");
    }

    public static async Task<OpenHome> In(TestApp app)
    {
        var home = new OpenHome(app);
        RenderFragment body = builder =>
        {
            builder.OpenComponent<Home>(0);
            builder.CloseComponent();
            builder.OpenComponent<Inside>(1);
            builder.AddComponentReferenceCapture(2, inside => home.inside = (Inside)inside);
            builder.CloseComponent();
        };
        home.page = await home.renderer.Dispatcher.InvokeAsync(() => home.renderer.RenderComponentAsync<MainLayout>(
            ParameterView.FromDictionary(new Dictionary<string, object> { [nameof(MainLayout.Body)] = body })));
        return home;
    }

    public Task Turn(bool isHere, bool isFollowing = false) => renderer.Dispatcher.InvokeAsync(() => inside.Tab.Turn(isHere, isFollowing));

    public Task<string> Read() => renderer.Dispatcher.InvokeAsync(() => TestApp.TextOf(page.ToHtmlString()));

    /// <summary>Waits for the page to say something, as it takes a moment to change.</summary>
    public async Task Says(string expected)
    {
        await TestApp.Until(async () => (await Read()).Contains(expected));
        Assert.Contains(expected, await Read());
    }

    public async ValueTask DisposeAsync()
    {
        await renderer.DisposeAsync();
        await scope.DisposeAsync();
    }

    // Is on the page to get hold of what's around it.
    sealed class Inside : ComponentBase
    {
        [CascadingParameter] public TabWatch Tab { get; set; }
    }
}

/// <summary>A clock that starts on December 15, 2026 at 10:00 AM, five hours behind UTC.</summary>
public sealed class TestClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 12, 15, 15, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => Now;

    public override TimeZoneInfo LocalTimeZone { get; } = TimeZoneInfo.CreateCustomTimeZone("Test", TimeSpan.FromHours(-5), "Test", "Test");
}

/// <summary>Answers in place of every provider, with what the test says.</summary>
public sealed class FakeProviders : HttpMessageHandler
{
    // Everything else the app sends has to be a GET. These only read, too, apart from the last, which runs a build again.
    static readonly string[] Posts =
        ["oauth2.googleapis.com/token", "Microsoft.CostManagement/query", "bigquery.googleapis.com", "/costs/export/json", "api.github.com/graphql",
            "/rerun-failed-jobs"];

    readonly List<(string Part, Func<HttpRequestMessage, string, HttpResponseMessage> Answer)> answers = [];

    public List<string> Requests { get; } = [];

    public bool IsOffline { get; set; }

    /// <summary>Answers requests whose address or question contains this. The latest answer given for one counts.</summary>
    public void Answer(string part, string json, HttpStatusCode status = HttpStatusCode.OK) =>
        Answer(part, (_, _) => Json(json, status));

    /// <summary>GitHub has no notifications, and nobody opened anything in the user's repositories.</summary>
    public void AnswerNoNews()
    {
        Answer("/notifications", "[]");
        Answer("search(", """{"data":{"search":{"pageInfo":{"hasNextPage":false,"endCursor":null},"nodes":[]}}}""");
    }

    public void Answer(string part, Func<HttpRequestMessage, string, HttpResponseMessage> answer) => answers.Insert(0, (part, answer));

    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json) };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var url = request.RequestUri.ToString();
        Assert.True(request.Method == HttpMethod.Get || Posts.Any(url.Contains), $"{request.Method} {url} might change something.");
        lock (Requests)
        {
            Requests.Add(url);
        }
        if (IsOffline)
        {
            throw new HttpRequestException("No such host is known.");
        }
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
        var (_, answer) = answers.Find(entry => url.Contains(entry.Part) || body.Contains(entry.Part));
        return answer?.Invoke(request, body) ?? throw new InvalidOperationException($"The test has no answer for {url}");
    }
}

/// <summary>The Azure and GitHub CLIs, signed in as whoever the test says.</summary>
public sealed class FakeCli(Network network) : Cli(network)
{
    public const string AzureSignedOut = "ERROR: Please run 'az login' to setup account.\r\n";
    public const string GitHubSignedOut = "no oauth token found for github.com\n";
    public const string GitHubToken = "gho_token-nobody-should-see";

    /// <summary>Who's signed in to Azure.</summary>
    public string User { get; set; } = "ada@example.com";

    /// <summary>The directory they're working in.</summary>
    public string Tenant { get; set; } = "example-tenant";

    /// <summary>What a CLI says instead of handing out a token. Signing in clears it.</summary>
    public string Error { get; set; }

    public List<string> Commands { get; } = [];

    protected override Task<(bool HasWorked, string Output, string Error)> Start(Tool tool, string command, Action<string> hear,
        CancellationToken ct)
    {
        lock (Commands)
        {
            Commands.Add(command);
        }
        if (command.StartsWith("auth refresh") && Error == GitHubSignedOut)
        {
            return Task.FromResult((false, "", "not logged in to any hosts. Use 'gh auth login' to authenticate with a host\n"));
        }
        if (command.Contains("login ") || command.StartsWith("auth refresh"))
        {
            hear?.Invoke("! First copy your one-time code: ABCD-1234");
            Error = null;
            return Task.FromResult((true, "", ""));
        }
        // Who's signed in to Azure is still known when the sign-in no longer works.
        return Task.FromResult(command.StartsWith("account show") && Error != AzureSignedOut
            ? (true, $$$"""{"tenantId":"{{{Tenant}}}","user":{"name":"{{{User}}}","type":"user"}}""", "")
            : (Error is null, command.StartsWith("auth token") ? $"{GitHubToken}\n" : """{"accessToken":"access"}""", Error));
    }
}
