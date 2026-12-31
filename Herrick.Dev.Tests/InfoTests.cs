using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Herrick.Dev.Data;
using Herrick.Dev.Providers;
using Herrick.Dev.Services;
using Microsoft.AspNetCore.WebUtilities;

namespace Herrick.Dev.Tests;

/// <summary>What the user may want to know though nothing's wrong, as GitHub has it. Today is December 15, 2026.</summary>
public sealed partial class InfoTests : IAsyncDisposable
{
    const string Tool = "https://github.com/grace/tool";
    // The only repository of the user's, who is ada.
    const string Tides = "https://github.com/ada/tides";

    readonly TestApp app = new();

    // What GitHub tells the user.
    readonly List<Thread> threads = [];

    // Issues and pull requests. Any others are grace's, and nobody wrote anything there.
    readonly List<Page> pages = [];

    // How the app last asked for what other people opened.
    string asked;

    /// <param name="Folder">Where GitHub's address for apps has it, or null when it gives none.</param>
    sealed record Thread(int Id, string Reason, string Type = "Issue", string Folder = "issues", string At = "2026-12-15T14:40:00Z", string Repo = Tool);

    /// <param name="By">Null when their account is gone. A bot's ends with "[bot]".</param>
    sealed record Page(string Address, string By = "grace", string Closed = null)
    {
        public List<Text> Comments { get; } = [];

        public List<Text> Reviews { get; } = [];
    }

    /// <param name="Sent">When others could see it. Only a review can wait for that.</param>
    sealed record Text(string By, string At, string Sent = null);

    static readonly TimeSpan Later = TimeSpan.FromMinutes(5);

    public InfoTests()
    {
        app.Providers.Answer("api.github.com/user", """{"id":42,"login":"ada"}""");
        app.Providers.Answer("/user/repos", "[]");
        app.Providers.Answer("/settings/billing/usage", """{"usageItems":[]}""");
        // Fifty at a time is the most it gives, whatever it's asked for.
        app.Providers.Answer("/notifications", (request, _) =>
        {
            var query = QueryHelpers.ParseQuery(request.RequestUri.Query);
            Assert.Equal("true 50", $"{query["participating"]} {query["per_page"]}");
            return FakeProviders.Json(JsonSerializer.Serialize(threads.Skip((int.Parse(query["page"]) - 1) * 50).Take(50).Select(thread => new
            {
                id = $"{thread.Id}",
                reason = thread.Reason,
                updated_at = thread.At,
                subject = new
                {
                    title = $"Title {thread.Id}",
                    type = thread.Type,
                    url = thread.Folder is null ? null : $"{thread.Repo.Replace("github.com", "api.github.com/repos")}/{thread.Folder}/{thread.Id}"
                },
                repository = new { full_name = NameOf(thread.Repo), html_url = thread.Repo }
            })));
        });
        app.Providers.Answer("resource(", (_, body) =>
        {
            var questions = Question().Matches((string)JsonNode.Parse(body)["query"]);
            Assert.InRange(questions.Count, 1, 100);
            // It has nothing to say about other pages than those of issues and pull requests.
            return Data(questions.ToDictionary(question => question.Groups[1].Value, question =>
                question.Groups[2].Value is var address && (address.Contains("/issues/") || address.Contains("/pull/")) ? Look(pages.Find(page => page.Address == address) ?? new(address)) : null));
        });
        app.Providers.Answer("search(", (_, body) =>
        {
            var question = JsonNode.Parse(body);
            asked = (string)question["query"];
            Assert.Contains("\"user:@me -author:@me is:open archived:false\", first: 100,", asked);
            var from = int.Parse((string)question["variables"]["after"] ?? "0");
            var open = pages.FindAll(page => page.Address.StartsWith(Tides) && page.By != "ada" && page.Closed is null);
            return Data(new { search = new { pageInfo = new { hasNextPage = open.Count > from + 100, endCursor = $"{from + 100}" }, nodes = open.Skip(from).Take(100).Select(Look) } });
        });
    }

    [GeneratedRegex("""(t\d+): resource\(url: "([^"]*)"\)""")]
    private static partial Regex Question();

    static HttpResponseMessage Data(object data) => FakeProviders.Json(JsonSerializer.Serialize(new { data }));

    static string NameOf(string repository) => repository.Replace("https://github.com/", "");

    static object Look(Page page)
    {
        var parts = page.Address.Split('/');
        return new
        {
            __typename = parts[^2] == "pull" ? "PullRequest" : "Issue",
            title = $"Title {parts[^1]}",
            url = page.Address,
            viewerDidAuthor = page.By == "ada",
            author = Writer(page.By),
            at = "2026-12-15T14:40:00Z",
            closedAt = page.Closed,
            repository = new { nameWithOwner = $"{parts[^4]}/{parts[^3]}", owner = new { isViewer = parts[^4] == "ada" } },
            comments = new { nodes = page.Comments.Select(Look) },
            reviews = parts[^2] == "pull" ? new { nodes = page.Reviews.Select(Look) } : null
        };
    }

    static object Look(Text text) => new { viewerDidAuthor = text.By == "ada", author = Writer(text.By), at = text.Sent ?? text.At };

    static object Writer(string name) => name is null ? null : new { __typename = name.EndsWith("[bot]") ? "Bot" : "User", login = name.Replace("[bot]", "") };

    public ValueTask DisposeAsync() => app.DisposeAsync();

    async Task<Dashboard> Connect(params List<Thread> told)
    {
        threads.AddRange(told);
        await app.Connect("github", new());
        return await app.Dashboard();
    }

    static IEnumerable<string> Titles(List<Alert> alerts) => alerts.Select(alert => alert.Title);

    [Theory]
    [InlineData("mention", "PullRequest", "pulls", "You were mentioned in grace/tool.", "Open pull request", "https://github.com/grace/tool/pull/7")]
    [InlineData("mention", "Discussion", "discussions", "You were mentioned in grace/tool.", "Open discussion", "https://github.com/grace/tool/discussions/7")]
    [InlineData("mention", "Commit", "commits", "You were mentioned in grace/tool.", "Open commit", "https://github.com/grace/tool/commit/7")]
    // Its address for apps says nothing about its page.
    [InlineData("mention", "Release", "releases", "You were mentioned in grace/tool.", "Open notifications", "https://github.com/notifications")]
    [InlineData("mention", "Discussion", null, "You were mentioned in grace/tool.", "Open notifications", "https://github.com/notifications")]
    [InlineData("assign", "Issue", "issues", "You were assigned to this issue in grace/tool.", "Open issue", "https://github.com/grace/tool/issues/7")]
    [InlineData("review_requested", "PullRequest", "pulls", "You were asked for a review in grace/tool.", "Open pull request", "https://github.com/grace/tool/pull/7")]
    [InlineData("author", "PullRequest", "pulls", "Your pull request in grace/tool.", "Open pull request", "https://github.com/grace/tool/pull/7")]
    [InlineData("author", "Discussion", null, "Your discussion in grace/tool.", "Open notifications", "https://github.com/notifications")]
    public async Task ItSaysWhatTheUserHasToDoWithIt(string reason, string type, string folder, string detail, string action, string url)
    {
        var dashboard = await Connect(new Thread(7, reason, type, folder));
        var info = Assert.Single(dashboard.Info);
        Assert.Equal(("Title 7", $"{detail} Last activity 9:40 AM.", action, url), (info.Title, info.Detail, info.Action, info.Url));
        // Nothing's wrong.
        Assert.Empty(dashboard.Alerts);
    }

    [Theory]
    [InlineData("comment", "PullRequest", "pulls", "https://github.com/grace/tool/pull/7", "Your pull request in grace/tool. Last activity 9:40 AM.")]
    // Such as when they closed it.
    [InlineData("state_change", "Issue", "issues", "https://github.com/grace/tool/issues/7", "Your issue in grace/tool. Last activity 9:40 AM.")]
    [InlineData("comment", "Issue", "issues", "https://github.com/grace/tool/issues/8", null)]
    [InlineData("state_change", "PullRequest", "pulls", null, null)]
    [InlineData("team_mention", "Issue", "issues", null, null)]
    [InlineData("comment", "Discussion", "discussions", null, null)]
    [InlineData("comment", "Discussion", null, null, null)]
    public async Task WhatTheUserOpenedShowsWhateverReasonGitHubGives(string reason, string type, string folder, string opened, string expected)
    {
        if (opened is not null)
        {
            pages.Add(new(opened, "ada"));
        }
        Assert.Equal(expected, (await Connect(new Thread(7, reason, type, folder))).Info.SingleOrDefault()?.Detail);
    }

    [Fact]
    public async Task WhoOpenedThemIsAskedOnceForAll()
    {
        await Connect();
        // What other people opened.
        Assert.Single(app.Providers.Requests, url => url.Contains("/graphql"));
        app.Providers.Requests.Clear();
        threads.AddRange([new(1, "mention"), new(2, "author"), new(3, "comment"), new(4, "comment"), new(5, "state_change")]);
        pages.Add(new($"{Tool}/issues/4", "ada"));
        Assert.Equal(["Title 1", "Title 2", "Title 4"], Titles((await app.SyncAfter(Later)).Info));
        Assert.Equal(2, app.Providers.Requests.Count(url => url.Contains("/graphql")));
    }

    [Theory]
    // The last page can be full.
    [InlineData(100)]
    [InlineData(120)]
    public async Task AllOfThemAreRead(int count)
    {
        pages.AddRange(Enumerable.Range(1, count).Select(number => new Page($"{Tool}/issues/{number}", "ada")));
        // One comes in while they're read, so another is on two pages.
        var dashboard = await Connect([.. Enumerable.Range(1, count - 1).Select(number => new Thread(number, number > 2 ? "comment" : "mention")).Prepend(new(1, "mention"))]);
        Assert.Equal(count - 1, dashboard.Info.Count);
    }

    [Theory]
    [InlineData("issues", "grace", "grace opened this issue in ada/tides.", "Open issue")]
    [InlineData("pull", "grace", "grace opened this pull request in ada/tides.", "Open pull request")]
    [InlineData("issues", null, "Someone opened this issue in ada/tides.", "Open issue")]
    public async Task WhatOtherPeopleOpenInTheUsersRepositoriesShows(string folder, string by, string detail, string action)
    {
        pages.Add(new($"{Tides}/{folder}/7", by));
        // The user's own answer isn't news.
        pages[0].Comments.Add(new("ada", "2026-12-15T14:50:00Z"));
        var dashboard = await Connect();
        Assert.Empty(dashboard.Alerts);
        var info = Assert.Single(dashboard.Info);
        Assert.Equal(("Title 7", $"{detail} Last activity 9:40 AM.", action, pages[0].Address, "the next time someone else comments on it"),
            (info.Title, info.Detail, info.Action, info.Url, info.Again));
    }

    [Fact]
    public async Task WhatBotsOpenThereDoesNot()
    {
        pages.AddRange([new($"{Tides}/pull/7", "dependabot[bot]"), new($"{Tides}/pull/8", "renovate[bot]")]);
        pages[1].Comments.Add(new("grace", "2026-12-15T14:50:00Z"));
        Assert.Empty((await Connect()).Info);
    }

    [Theory]
    [InlineData("grace", "grace commented on this pull request in ada/tides. Last activity 10:02 AM.")]
    [InlineData("linus", "linus commented on this pull request in ada/tides. Last activity 10:02 AM.")]
    [InlineData(null, "Someone commented on this pull request in ada/tides. Last activity 10:02 AM.")]
    [InlineData("ada", null)]
    [InlineData("vercel[bot]", null)]
    public async Task OnceDismissedItShowsAgainWhenSomeoneElseWritesThere(string by, string expected)
    {
        pages.Add(new($"{Tides}/pull/7"));
        await app.Get<DashboardService>().Dismiss((await Connect()).Info);
        Assert.Empty((await app.SyncAfter(Later)).Info);
        pages[0].Comments.Add(new(by, "2026-12-15T15:02:00Z"));
        Assert.Equal(expected, (await app.SyncAfter(Later)).Info.SingleOrDefault()?.Detail);
    }

    [Fact]
    public async Task AReviewCountsFromWhenItWasSent()
    {
        pages.Add(new($"{Tides}/pull/7"));
        pages[0].Comments.Add(new("linus", "2026-12-15T14:58:00Z"));
        await app.Get<DashboardService>().Dismiss((await Connect()).Info);
        // It was begun before that comment.
        pages[0].Reviews.Add(new("alan", "2026-12-15T14:55:00Z", "2026-12-15T15:03:00Z"));
        Assert.Equal("alan commented on this pull request in ada/tides. Last activity 10:03 AM.", Assert.Single((await app.SyncAfter(Later)).Info).Detail);
        Assert.Contains("reviews(last: 100) { nodes { ...Text at: submittedAt } }", asked);
    }

    [Fact]
    public async Task ItIsGoneOnceClosedUntilSomeoneElseWritesThere()
    {
        pages.Add(new($"{Tides}/issues/7"));
        // That it's also a mention doesn't make it two things.
        var dashboard = await Connect(new Thread(7, "mention", Repo: Tides));
        Assert.Equal("grace opened this issue in ada/tides. Last activity 9:40 AM.", Assert.Single(dashboard.Info).Detail);
        pages[0] = pages[0] with { Closed = "2026-12-15T15:03:00Z" };
        Assert.Empty((await app.SyncAfter(Later)).Info);

        pages[0].Comments.Add(new("stale[bot]", "2026-12-15T15:04:00Z"));
        threads[0] = threads[0] with { At = "2026-12-15T15:04:00Z" };
        Assert.Empty((await app.SyncAfter(Later)).Info);

        pages[0].Comments.Add(new("grace", "2026-12-15T15:11:00Z"));
        threads[0] = threads[0] with { At = "2026-12-15T15:11:00Z", Reason = "state_change" };
        Assert.Equal("grace commented on this issue in ada/tides. Last activity 10:11 AM.", Assert.Single((await app.SyncAfter(Later)).Info).Detail);
        // The user read it on GitHub.
        threads.Clear();
        Assert.Empty((await app.SyncAfter(Later)).Info);
    }

    [Theory]
    [InlineData("dependabot[bot]", "mention", "You were mentioned in ada/tides. Last activity 9:40 AM.")]
    [InlineData("dependabot[bot]", "comment", null)]
    [InlineData("ada", "comment", "Your issue in ada/tides. Last activity 9:40 AM.")]
    public async Task WhatNoOtherPersonOpenedThereIsLikeAnywhereElse(string by, string reason, string expected)
    {
        pages.Add(new($"{Tides}/issues/7", by));
        Assert.Equal(expected, (await Connect(new Thread(7, reason, Repo: Tides))).Info.SingleOrDefault()?.Detail);
    }

    [Theory]
    // The last page can be full.
    [InlineData(100)]
    [InlineData(250)]
    public async Task EverythingOthersOpenedIsRead(int count)
    {
        pages.AddRange(Enumerable.Range(1, count).Select(number => new Page($"{Tides}/issues/{number}")));
        Assert.Equal(count, (await Connect()).Info.Count);
    }

    [Fact]
    public async Task InfoComesAfterWhatNeedsAttentionWithTheNewestFirst()
    {
        app.Providers.Answer("/settings/billing/usage", """{"message":"Not Found"}""", HttpStatusCode.NotFound);
        pages.Add(new($"{Tides}/issues/3"));
        pages[0].Comments.Add(new("linus", "2026-12-15T14:52:00Z"));
        await Connect(new Thread(1, "author", "PullRequest", "pulls", "2026-12-14T21:12:00Z"), new Thread(2, "mention"));
        await app.Start();
        var home = await app.Read("/");
        Assert.Contains("! Needs attention 1 GitHub needs your OK to show what you pay. New Builds and notifications are current. "
            + "You get a code to enter on GitHub's page, just once. Allow it on GitHub Dismiss "
            + "i Info 3 Dismiss all Title 3 New linus commented on this issue in ada/tides. Last activity 9:52 AM. Open issue Dismiss "
            + "Title 2 New You were mentioned in grace/tool. Last activity 9:40 AM. Open issue Dismiss "
            + "Title 1 New Your pull request in grace/tool. Last activity yesterday, 4:12 PM. Open pull request Dismiss", home);
        using var http = new HttpClient();
        var page = await http.GetStringAsync(app.Url);
        Assert.Contains("title=\"Shows again the next time something happens there.\"", page);
        Assert.Contains("title=\"Shows again the next time someone else comments on it.\"", page);
        Assert.Contains("title=\"Each one only shows again when something happens there.\"", page);
    }

    [Fact]
    public async Task InfoOpensForWhatHappensNextAndTheOtherCardDoesNot()
    {
        app.Providers.Answer("/settings/billing/usage", """{"message":"Not Found"}""", HttpStatusCode.NotFound);
        var dashboard = await Connect(new Thread(1, "mention"), new Thread(2, "author"));
        await app.Start();
        await app.Get<DashboardService>().See(dashboard.Alerts);
        Assert.Contains("! Needs attention 1 i Info 2 Dismiss all Title 1", await app.Read("/"));
        await app.Get<DashboardService>().See(dashboard.Info);
        Assert.Contains("! Needs attention 1 i Info 2 Spending", await app.Read("/"));
        threads[1] = threads[1] with { At = "2026-12-15T15:04:00Z" };
        await app.SyncAfter(Later);
        Assert.Contains("! Needs attention 1 i Info 2 Dismiss all Title 2 New Your issue in grace/tool. Last activity 10:04 AM. Open issue Dismiss "
            + "Title 1 You were mentioned", await app.Read("/"));
    }

    [Fact]
    public async Task InfoIsGoneOnceDismissedUntilSomethingHappensThere()
    {
        var dashboard = await Connect(new Thread(1, "mention"), new Thread(2, "author"));
        await app.Get<DashboardService>().Dismiss(dashboard.Info[0]);
        Assert.Equal(["Title 2"], Titles((await app.SyncAfter(Later)).Info));
        await app.Restart();
        // It isn't new when GitHub can't be reached for a while.
        app.Providers.IsOffline = true;
        Assert.Equal(["Title 2"], Titles((await app.SyncAfter(Later)).Info));
        app.Providers.IsOffline = false;
        Assert.Equal(["Title 2"], Titles((await app.SyncAfter(Later)).Info));

        threads[0] = threads[0] with { At = "2026-12-15T15:14:00Z" };
        dashboard = await app.SyncAfter(Later);
        Assert.Equal(["Title 1", "Title 2"], Titles(dashboard.Info));
        await app.Get<DashboardService>().Dismiss(dashboard.Info);
        Assert.Empty((await app.SyncAfter(Later)).Info);
    }

    [Fact]
    public async Task InfoIsGoneOnceItsReadOnGitHub()
    {
        await Connect(new Thread(1, "mention"));
        var read = threads[0];
        threads.Clear();
        Assert.Empty((await app.SyncAfter(Later)).Info);
        threads.Add(read with { At = "2026-12-15T15:09:00Z" });
        Assert.Equal(["Title 1"], Titles((await app.SyncAfter(Later)).Info));
    }

    [Fact]
    public async Task EachThingThatHappensIsToldOnce()
    {
        string News(Dashboard dashboard)
        {
            var fresh = app.Get<News>().Take(dashboard);
            return $"{Services.News.Count(fresh)}: {string.Join(' ', Titles(fresh))}";
        }
        Assert.Equal("2 new GitHub notifications: Title 1 Title 2", News(await Connect(new Thread(1, "mention"), new Thread(2, "author"))));
        Assert.Equal(": ", News(await app.SyncAfter(Later)));
        threads[1] = threads[1] with { At = "2026-12-15T15:09:00Z" };
        Assert.Equal("1 new GitHub notification: Title 2", News(await app.SyncAfter(Later)));
        // What needs attention is told along with it.
        app.Providers.Answer("/settings/billing/usage", """{"message":"Not Found"}""", HttpStatusCode.NotFound);
        pages.Add(new($"{Tides}/pull/3"));
        Assert.Equal("1 thing needs attention, 1 new GitHub notification: GitHub needs your OK to show what you pay. Title 3",
            News(await app.SyncAfter(TimeSpan.FromHours(1))));
        Assert.Equal(": ", News(await app.SyncAfter(Later)));
    }

    [Theory]
    [InlineData(1, 0, 0, "1 thing needs attention")]
    [InlineData(3, 0, 0, "3 things need attention")]
    [InlineData(0, 1, 0, "1 new GitHub notification")]
    [InlineData(2, 3, 0, "2 things need attention, 3 new GitHub notifications")]
    [InlineData(0, 0, 1, "1 new App Store review")]
    [InlineData(2, 1, 1, "2 things need attention, 2 new notifications")]
    public void ANotificationCountsThemApart(int alerts, int threads, int reviews, string expected)
    {
        static Alert About(string info) => new(false, "", "", "", null) { Info = info, Again = "" };
        Assert.Equal(expected, Services.News.Count([.. Enumerable.Repeat(About(null), alerts),
            .. Enumerable.Repeat(About("GitHub notification"), threads), .. Enumerable.Repeat(About("App Store review"), reviews)]));
    }

    [Fact]
    public async Task ASignInThatCannotSeeNotificationsNeedsAccess()
    {
        app.Providers.Answer("/notifications", """{"message":"Resource not accessible by personal access token"}""", HttpStatusCode.Forbidden);
        var dashboard = await Connect();
        var alert = Assert.Single(dashboard.Alerts);
        Assert.Equal(("GitHub notifications have never synced.", "Builds and spending are current. Your account needs read access to your notifications.", "Check permissions"),
            (alert.Title, alert.Detail, alert.Action));
        Assert.Empty(dashboard.Info);
    }

    [Fact]
    public async Task WhatWasLastSavedStaysWhileGitHubIsBusy()
    {
        await Connect(new Thread(1, "mention"));
        threads.Add(new(2, "comment"));
        app.Providers.Answer("api.github.com/graphql", """{"data":null,"errors":[{"message":"Something went wrong while executing your query."}]}""");
        var dashboard = await app.SyncAfter(Later);
        Assert.Equal(["Title 1"], Titles(dashboard.Info));
        Assert.Equal(Problem.Temporary, dashboard.Connections[0].Snapshots.Single(snapshot => snapshot.Source == "notifications").Problem);
    }
}
