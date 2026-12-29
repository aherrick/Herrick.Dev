using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Herrick.Dev.Data;
using Herrick.Dev.Providers;
using Herrick.Dev.Services;
using Microsoft.AspNetCore.WebUtilities;

namespace Herrick.Dev.Tests;

/// <summary>What the user may want to know though nothing's wrong, which GitHub has. Today is December 15, 2026.</summary>
public sealed partial class InfoTests : IAsyncDisposable
{
    readonly TestApp app = new();

    // What GitHub tells the user, all of it in one repository.
    readonly List<Thread> threads = [];

    // The pages of what the user opened.
    readonly HashSet<string> own = [];

    /// <param name="Folder">Where GitHub's address for apps has it, or null when it gives none.</param>
    sealed record Thread(int Id, string Reason, string Type = "Issue", string Folder = "issues", string At = "2026-12-15T14:40:00Z");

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
                    url = thread.Folder is null ? null : $"https://api.github.com/repos/grace/tool/{thread.Folder}/{thread.Id}"
                },
                repository = new { full_name = "grace/tool", html_url = "https://github.com/grace/tool" }
            })));
        });
        app.Providers.Answer("api.github.com/graphql", (_, body) =>
        {
            var questions = Question().Matches((string)JsonNode.Parse(body)["query"]);
            Assert.InRange(questions.Count, 1, 100);
            return FakeProviders.Json(JsonSerializer.Serialize(new
            {
                // It has nothing to say about other pages than those of issues and pull requests.
                data = questions.ToDictionary(question => question.Groups[1].Value, question =>
                    question.Groups[2].Value is var page && (page.Contains("/issues/") || page.Contains("/pull/")) ? new { viewerDidAuthor = own.Contains(page) } : null)
            }));
        });
    }

    [GeneratedRegex("""(t\d+): resource\(url: "([^"]*)"\)""")]
    private static partial Regex Question();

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
            own.Add(opened);
        }
        Assert.Equal(expected, (await Connect(new Thread(7, reason, type, folder))).Info.SingleOrDefault()?.Detail);
    }

    [Fact]
    public async Task WhoOpenedThemIsAskedOnceForAllAndOnlyWhenGitHubDoesNotSay()
    {
        await Connect(new Thread(1, "mention"), new Thread(2, "author"));
        Assert.DoesNotContain(app.Providers.Requests, url => url.Contains("/graphql"));
        threads.AddRange([new(3, "comment"), new(4, "comment"), new(5, "state_change")]);
        own.Add("https://github.com/grace/tool/issues/4");
        Assert.Equal(["Title 1", "Title 2", "Title 4"], Titles((await app.SyncAfter(Later)).Info));
        Assert.Single(app.Providers.Requests, url => url.Contains("/graphql"));
    }

    [Theory]
    // The last page can be full.
    [InlineData(100)]
    [InlineData(120)]
    public async Task AllOfThemAreRead(int count)
    {
        own.UnionWith(Enumerable.Range(1, count).Select(number => $"https://github.com/grace/tool/issues/{number}"));
        // One comes in while they're read, so another is on two pages.
        var dashboard = await Connect([.. Enumerable.Range(1, count - 1).Select(number => new Thread(number, number > 2 ? "comment" : "mention")).Prepend(new(1, "mention"))]);
        Assert.Equal(count - 1, dashboard.Info.Count);
    }

    [Fact]
    public async Task InfoComesAfterWhatNeedsAttentionWithTheNewestFirst()
    {
        app.Providers.Answer("/settings/billing/usage", """{"message":"Not Found"}""", HttpStatusCode.NotFound);
        await Connect(new Thread(1, "author", "PullRequest", "pulls", "2026-12-14T21:12:00Z"), new Thread(2, "mention"));
        await app.Start();
        var home = await app.Read("/");
        Assert.Contains("Needs attention ! GitHub needs your OK to show what you pay. Builds and notifications are current. "
            + "You get a code to enter on GitHub's page, just once. Allow it on GitHub Dismiss "
            + "Info Dismiss all Title 2 You were mentioned in grace/tool. Last activity 9:40 AM. Open issue Dismiss "
            + "Title 1 Your pull request in grace/tool. Last activity yesterday, 4:12 PM. Open pull request Dismiss", home);
        using var http = new HttpClient();
        var page = await http.GetStringAsync(app.Url);
        Assert.Contains("title=\"Shows again the next time something happens there.\"", page);
        Assert.Contains("title=\"Each one only shows again when something happens there.\"", page);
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
        threads.Add(new(3, "mention"));
        Assert.Equal("1 thing needs attention, 1 new GitHub notification: GitHub needs your OK to show what you pay. Title 3",
            News(await app.SyncAfter(TimeSpan.FromHours(1))));
        Assert.Equal(": ", News(await app.SyncAfter(Later)));
    }

    [Theory]
    [InlineData(1, 0, "1 thing needs attention")]
    [InlineData(3, 0, "3 things need attention")]
    [InlineData(0, 1, "1 new GitHub notification")]
    [InlineData(2, 3, "2 things need attention, 3 new GitHub notifications")]
    public void ANotificationCountsThemApart(int alerts, int info, string expected)
    {
        static Alert About(bool isInfo) => new(false, "", "", "", null) { IsInfo = isInfo, Again = "" };
        Assert.Equal(expected, Services.News.Count([.. Enumerable.Repeat(About(false), alerts), .. Enumerable.Repeat(About(true), info)]));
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
