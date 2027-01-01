using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Herrick.Dev.Data;
using Herrick.Dev.Providers;
using Herrick.Dev.Services;
using Microsoft.AspNetCore.WebUtilities;

namespace Herrick.Dev.Tests;

public sealed class GitHubTests : IAsyncDisposable
{
    readonly TestApp app = new();

    // Every repository has these workflows. The first ran last, and one that's "never" ran didn't.
    readonly List<(string Name, string Conclusion)> workflows = [("CI", "SUCCESS")];

    // When the jobs of every build ended.
    string[] ended = [];

    // What the user has. GitHub only says so to a sign-in that may see billing.
    string plan;

    public GitHubTests()
    {
        app.Providers.Answer("api.github.com/user", (_, _) =>
            FakeProviders.Json(JsonSerializer.Serialize(new { id = 42, login = "ada", plan = plan is null ? null : new { name = plan } })));
        app.Providers.Answer("/settings/billing/usage", """{"usageItems":[]}""");
        app.Providers.AnswerNoNews();
        app.Providers.Answer("/actions/workflows", (request, _) =>
        {
            var repository = request.RequestUri.Segments[3].TrimEnd('/');
            return FakeProviders.Json(JsonSerializer.Serialize(new
            {
                workflows = workflows.Select((_, index) => new { node_id = $"{repository} {index}", state = "active" })
                    .Append(new { node_id = "off", state = "disabled_manually" })
            }));
        });
        app.Providers.Answer("nodes(ids: $ids)", (_, body) =>
        {
            var ids = JsonNode.Parse(body)["variables"]["ids"].AsArray();
            Assert.InRange(ids.Count, 1, 100);
            return FakeProviders.Json(JsonSerializer.Serialize(new { data = new { nodes = ids.Select(id => LatestRun((string)id)) } }));
        });
        Repositories(1);
    }

    object LatestRun(string id)
    {
        var (repository, index) = (id.Split(' ')[0], int.Parse(id.Split(' ')[1]));
        var (name, conclusion) = workflows[index];
        var run = new
        {
            url = $"https://github.com/ada/{repository}/actions/runs/{index}",
            createdAt = $"2026-12-15T{14 - index:00}:00:00Z",
            checkSuite = new { conclusion, branch = new { name = "main" }, checkRuns = new { nodes = ended.Select(completedAt => new { completedAt }) } }
        };
        return new { id, name, runs = new { nodes = conclusion == "never" ? [] : new[] { run } } };
    }

    public ValueTask DisposeAsync() => app.DisposeAsync();

    // GitHub gives a hundred at a time.
    void Repositories(int count) => app.Providers.Answer("/user/repos", (request, _) =>
    {
        var page = int.Parse(QueryHelpers.ParseQuery(request.RequestUri.Query)["page"]);
        return FakeProviders.Json($"[{string.Join(",", Enumerable.Range(1, count).Skip((page - 1) * 100).Take(100).Select(number => $$"""
            {"id":{{number}},"full_name":"ada/repo-{{number}}","html_url":"https://github.com/ada/repo-{{number}}","archived":{{(number == 2 ? "true" : "false")}},"pushed_at":"2026-12-14T20:00:00Z"}
            """))}]");
    });

    async Task<Dashboard> Connect(params List<string> tracked)
    {
        await app.Connect("github", new() { Tracked = tracked });
        return await app.Dashboard();
    }

    [Fact]
    public async Task TheGitHubClisSignInIsAllItTakes()
    {
        Assert.Equal("ada", Assert.Single((await Connect()).Connections).AccountName);
        Assert.DoesNotContain(app.Cli.Commands, command => command.Contains("login"));
        // It stays with that account, whichever one the user switches to later.
        app.Cli.Commands.Clear();
        await app.SyncAfter(TimeSpan.FromMinutes(5));
        Assert.Equal("auth token --hostname github.com --user ada", Assert.Single(app.Cli.Commands));
    }

    [Theory]
    [InlineData(FakeCli.GitHubSignedOut, Problem.SignIn, "no oauth token found for github.com")]
    [InlineData("the token for github.com has expired; please run 'gh auth login' to re-authenticate\n", Problem.SignIn,
        "the token for github.com has expired; please run 'gh auth login' to re-authenticate")]
    // What it says while it waits doesn't matter anymore.
    [InlineData("Open this URL to continue in your web browser: https://github.com/login/device\r\nfailed to authenticate via web browser: timed out\r\n",
        Problem.Temporary, "failed to authenticate via web browser: timed out")]
    public async Task WhatTheGitHubCliSaysIsSortedByWhatHelps(string error, Problem problem, string message)
    {
        app.Cli.Error = error;
        var refusal = await Assert.ThrowsAsync<ProviderException>(() => Connect());
        Assert.Equal((problem, message), (refusal.Problem, refusal.Message));
    }

    [Theory]
    // Adds billing to a sign-in that's there, so that it can still do everything else it could.
    [InlineData(null, "auth refresh --hostname github.com --scopes user")]
    [InlineData(FakeCli.GitHubSignedOut, "auth login --hostname github.com --web --scopes user")]
    public async Task SigningInShowsTheCodeGitHubAsksFor(string error, string command)
    {
        app.Cli.Error = error;
        SignInCode shown = null;
        await app.Provider("github").SignIn(null, code => shown = code, default);
        Assert.Equal(new("ABCD-1234", "https://github.com/login/device"), shown);
        Assert.Equal(command, app.Cli.Commands[^1]);
    }

    [Fact]
    public async Task TheFifteenMostRecentlyPushedActiveRepositoriesAreShown()
    {
        Repositories(20);
        // All of them are chosen, as a new connection starts with fifteen.
        var repos = (await Connect([.. Enumerable.Range(1, 20).Select(number => $"{number}")])).Repos;
        Assert.Equal(15, repos.Count);
        // The second is archived.
        Assert.Equal(["ada/repo-1", "ada/repo-3"], repos.Take(2).Select(row => row.Item.Name));
        Assert.Equal(15, app.Providers.Requests.Count(url => url.Contains("/actions/workflows")));
    }

    [Theory]
    // One is archived, so these are all shown, and so is any that's added later.
    [InlineData(16, 0)]
    [InlineData(17, 15)]
    public async Task ANewConnectionStartsWithNoMoreThanItShows(int count, int selected)
    {
        Repositories(count);
        Assert.Equal(selected, Assert.Single((await Connect()).Connections).Tracked.Count);
    }

    [Theory]
    // The last page can be full.
    [InlineData(200)]
    [InlineData(250)]
    public async Task EveryRepositoryCanBeChosen(int count)
    {
        Repositories(count);
        var dashboard = await Connect($"{count}");
        Assert.Equal($"ada/repo-{count}", Assert.Single(dashboard.Repos).Item.Name);
        // Without the archived one.
        Assert.Equal(count - 1, (await app.Get<ConnectionService>().Choices(dashboard.Connections[0], default)).Count);
    }

    [Fact]
    public async Task ASyncOnlyReadsAsMuchOfTheListAsItShows()
    {
        Repositories(250);
        await Connect();
        app.Providers.Requests.Clear();
        await app.SyncAfter(TimeSpan.FromMinutes(5));
        Assert.Single(app.Providers.Requests, url => url.Contains("/user/repos"));
    }

    [Theory]
    [InlineData("SUCCESS", BuildResult.Passed)]
    [InlineData("FAILURE", BuildResult.Failed)]
    [InlineData("TIMED_OUT", BuildResult.Failed)]
    [InlineData(null, BuildResult.Running)]
    // Neither passed nor failed, so it can't look healthy.
    [InlineData("ACTION_REQUIRED", BuildResult.Other)]
    [InlineData("CANCELLED", BuildResult.Other)]
    public async Task ABuildIsShownAsItEnded(string conclusion, BuildResult expected)
    {
        workflows[0] = ("CI", conclusion);
        var build = Assert.Single(Assert.Single((await Connect()).Repos).Item.Builds);
        Assert.Equal((expected, "CI", "main", "https://github.com/ada/repo-1/actions/runs/0"), (build.Result, build.Workflow, build.Branch, build.Url));
    }

    [Fact]
    public async Task EveryWorkflowShowsItsLatestBuildAndAnyThatFailedNeedsAttentionForAWeek()
    {
        workflows.AddRange([("Release", "FAILURE"), ("Unused", "never"), ("Nightly", "FAILURE")]);
        var dashboard = await Connect();
        Assert.Equal(["CI Passed", "Release Failed", "Nightly Failed"],
            Assert.Single(dashboard.Repos).Item.Builds.Select(build => $"{build.Workflow} {build.Result}"));
        Assert.Equal(["Release failed in ada/repo-1.", "Nightly failed in ada/repo-1."], dashboard.Alerts.Select(alert => alert.Title));
        Assert.Equal(("Its latest run on main was 8:00 AM. This goes away when it passes, or after a week.", "Open build", "https://github.com/ada/repo-1/actions/runs/1"),
            (dashboard.Alerts[0].Detail, dashboard.Alerts[0].Action, dashboard.Alerts[0].Url));
        Assert.Empty((await app.SyncAfter(TimeSpan.FromDays(8))).Alerts);
    }

    [Fact]
    public async Task ADismissedFailureIsGoneUntilTheWorkflowFailsAgain()
    {
        workflows.Add(("Release", "FAILURE"));
        ended = ["2026-12-15T14:05:00Z"];
        await Connect();
        await app.Start();
        Assert.Contains("! Needs attention 1 Release failed in ada/repo-1. New Its latest run on main was 9:05 AM. "
            + "This goes away when it passes, or after a week. Run again Open build Dismiss", await app.Read("/"));
        using var http = new HttpClient();
        Assert.Contains("title=\"Shows again the next time it fails.\"", await http.GetStringAsync(app.Url));
        await app.Get<DashboardService>().Dismiss(Assert.Single((await app.Dashboard()).Alerts));
        // It still shows with the repository.
        var page = await app.Read("/");
        Assert.DoesNotContain("attention", page);
        Assert.Contains("Release failed", page);

        // Nothing changes at first, then it runs again and is cancelled.
        foreach (var conclusion in (string[])["FAILURE", null, "CANCELLED"])
        {
            workflows[1] = ("Release", conclusion);
            Assert.Empty((await app.SyncAfter(TimeSpan.FromMinutes(5))).Alerts);
        }
        workflows[1] = ("Release", "FAILURE");
        ended = ["2026-12-15T15:14:00Z"];
        Assert.Equal("Release failed in ada/repo-1.", Assert.Single((await app.SyncAfter(TimeSpan.FromMinutes(5))).Alerts).Title);
    }

    [Fact]
    public async Task EachFailureIsToldOnce()
    {
        workflows[0] = ("CI", "FAILURE");
        ended = ["2026-12-15T14:05:00Z"];
        List<string> News(Dashboard dashboard) => [.. app.Get<News>().Take(dashboard).Select(alert => alert.Title)];
        Assert.Equal(["CI failed in ada/repo-1."], News(await Connect()));
        Assert.Empty(News(await app.SyncAfter(TimeSpan.FromMinutes(5))));
        // The next one failed before the app saw it run.
        ended = ["2026-12-15T15:09:00Z"];
        Assert.Equal(["CI failed in ada/repo-1."], News(await app.SyncAfter(TimeSpan.FromMinutes(5))));
        Assert.Empty(News(await app.SyncAfter(TimeSpan.FromMinutes(5))));
    }

    [Fact]
    public async Task AFailedBuildCanBeRunAgain()
    {
        workflows.Add(("Release", "FAILURE"));
        var build = Assert.Single((await Connect()).Alerts).Build;
        app.Providers.Answer("/rerun-failed-jobs", (request, _) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            workflows[1] = ("Release", null);
            return FakeProviders.Json("{}", HttpStatusCode.Created);
        });
        app.Providers.Requests.Clear();
        await app.Get<ConnectionService>().RunAgain(build.Feed.Connection, build.Item, default);
        Assert.Equal("https://api.github.com/repos/ada/repo-1/actions/runs/1/rerun-failed-jobs", app.Providers.Requests[0]);
        // It shows right away, and what it costs wasn't asked for.
        var dashboard = await app.Dashboard();
        Assert.Equal(["CI Passed", "Release Running"], Assert.Single(dashboard.Repos).Item.Builds.Select(now => $"{now.Workflow} {now.Result}"));
        Assert.Empty(dashboard.Alerts);
        Assert.DoesNotContain(app.Providers.Requests, url => url.Contains("/billing/"));
    }

    [Fact]
    public async Task WhyABuildCannotRunAgainIsWhatGitHubSays()
    {
        workflows[0] = ("CI", "FAILURE");
        var build = Assert.Single((await Connect()).Alerts).Build;
        app.Providers.Answer("/rerun-failed-jobs", """{"message":"This workflow run cannot be retried"}""", HttpStatusCode.Forbidden);
        var refusal = await Assert.ThrowsAsync<ProviderException>(() =>
            app.Get<ConnectionService>().RunAgain(build.Feed.Connection, build.Item, default));
        Assert.Equal("This workflow run cannot be retried", refusal.Message);
        Assert.Equal(BuildResult.Failed, Assert.Single(Assert.Single((await app.Dashboard()).Repos).Item.Builds).Result);
    }

    [Fact]
    public async Task ABuildThatRanAgainShowsWhenThatWas()
    {
        // The first job is the one that ran again. It was created at 2:00 PM on December 15.
        ended = ["2026-12-15T14:50:00Z", "2026-12-15T14:05:00Z", null];
        Assert.Equal(DateTimeOffset.Parse("2026-12-15T14:50:00Z"), Assert.Single(Assert.Single((await Connect()).Repos).Item.Builds).At);
        ended = [];
        Assert.Equal(DateTimeOffset.Parse("2026-12-15T14:00:00Z"),
            Assert.Single(Assert.Single((await app.SyncAfter(TimeSpan.FromMinutes(5))).Repos).Item.Builds).At);
    }

    [Fact]
    public async Task ManyWorkflowsAreAskedAboutAHundredAtATime()
    {
        Repositories(16);
        workflows.AddRange(Enumerable.Range(1, 9).Select(number => ($"Workflow {number}", "SUCCESS")));
        Assert.Equal(Enumerable.Repeat(10, 15), (await Connect()).Repos.Select(row => row.Item.Builds.Count));
        // The third asks what other people opened.
        Assert.Equal(3, app.Providers.Requests.Count(url => url.Contains("/graphql")));
    }

    [Fact]
    public async Task ARepositoryThatHidesItsBuildsIsUnknown()
    {
        Repositories(3);
        app.Providers.Answer("/repo-3/actions/workflows", """{"message":"Not Found"}""", HttpStatusCode.NotFound);
        var dashboard = await Connect();
        Assert.Equal(["ada/repo-1 Passed", "ada/repo-3 Unknown"], dashboard.Repos.Select(row => $"{row.Item.Name} {Assert.Single(row.Item.Builds).Result}"));
        Assert.Empty(dashboard.Alerts);
        await app.Start();
        await app.Get<DashboardService>().Fold("GitHub", isOpen: false);
        Assert.Contains("GitHub Updated 10:00 AM ! 1 with unknown builds ✓ 1 passed 2 repositories", await app.Read("/"));
    }

    [Fact]
    public async Task GitHubBeingBusyPassesByItself()
    {
        await Connect();
        app.Providers.Answer("api.github.com/graphql", """{"data":null,"errors":[{"message":"Something went wrong while executing your query."}]}""");
        var dashboard = await app.SyncAfter(TimeSpan.FromMinutes(5));
        var snapshot = Builds(dashboard);
        Assert.Equal((Problem.Temporary, "Something went wrong while executing your query."), (snapshot.Problem, snapshot.Error));
        Assert.Empty(dashboard.Alerts);
        Assert.Single(dashboard.Repos);
    }

    static Snapshot Builds(Dashboard dashboard) => dashboard.Connections[0].Snapshots.Single(snapshot => snapshot.Source == "builds");

    [Theory]
    [InlineData("✓ repo-1 2 passed yesterday ✓ First 9:00 AM ✓ Second 8:00 AM", "✓ 1 passed", "SUCCESS", "SUCCESS")]
    [InlineData("✕ repo-1 Second failed yesterday ✓ First 9:00 AM ✕ Second failed, 8:00 AM Run again", "✕ 1 failed", "SUCCESS", "FAILURE")]
    [InlineData("✕ repo-1 2 failed yesterday", "✕ 1 failed", "FAILURE", "TIMED_OUT")]
    [InlineData("✕ repo-1 Second failed yesterday … First running", "✕ 1 failed", null, "FAILURE")]
    [InlineData("… repo-1 First running yesterday", "… 1 running", null, "SUCCESS")]
    [InlineData("– repo-1 First action required yesterday – First action required, 9:00 AM", "– 1 action required", "ACTION_REQUIRED", "SUCCESS")]
    [InlineData("– repo-1 No builds yet yesterday", "– 1 without builds", "never", "never")]
    public async Task ARepositoryIsOneLineThatSaysWhatMattersMost(string expected, string overview, string first, string second)
    {
        workflows.Clear();
        workflows.AddRange([("First", first), ("Second", second)]);
        await Connect();
        await app.Start();
        // They're all the same user's, so the name goes without.
        Assert.Contains($"GitHub Updated 10:00 AM Times are the last push {expected}", await app.Read("/"));
        await app.Get<DashboardService>().Fold("GitHub", isOpen: false);
        Assert.Contains($"GitHub Updated 10:00 AM {overview} 1 repository", await app.Read("/"));
    }

    [Fact]
    public async Task WhatGitHubChargesIsInTheTotalWithoutWhatAPlanIncludes()
    {
        app.Providers.Answer("/users/ada/settings/billing/usage?year=2026&month=12", """
            {"usageItems":[
              {"date":"2026-12-02T00:00:00Z","product":"actions","sku":"Actions Linux","grossAmount":3.5,"discountAmount":1.5,"netAmount":2,"repositoryName":"ada/site"},
              {"date":"2026-12-14T00:00:00Z","product":"actions","sku":"Actions Linux","grossAmount":1,"discountAmount":0,"netAmount":1,"repositoryName":"ada/site"},
              {"date":"2026-12-14T00:00:00Z","product":"actions","sku":"Actions Windows","grossAmount":9,"discountAmount":9,"netAmount":0,"repositoryName":"ada/app"},
              {"date":"2026-12-14T00:00:00Z","product":"copilot","sku":"Copilot Premium Request","grossAmount":4.4,"discountAmount":0,"netAmount":4.4}]}
            """);
        app.Providers.Answer("/users/ada/settings/billing/usage?year=2026&month=11", """
            {"usageItems":[{"date":"2026-11-30T00:00:00Z","product":"actions","sku":"Actions Linux","grossAmount":5,"discountAmount":0,"netAmount":5,"repositoryName":"ada/site"}]}
            """);
        app.Providers.Answer("/users/ada/settings/billing/usage?year=2026&month=8", """
            {"usageItems":[{"date":"2026-08-03T00:00:00Z","product":"actions","sku":"Actions Linux","grossAmount":2.5,"discountAmount":0,"netAmount":2.5,"repositoryName":"ada/site"}]}
            """);
        var dashboard = await Connect();
        Assert.Equal("$7.40", Assert.Single(dashboard.Total).ToString());
        Assert.Equal(["Aug $2.50", "Sep $0.00", "Oct $0.00", "Nov $5.00", "Dec $7.40"], dashboard.Trend.Months.Select(month => $"{month.Start:MMM} {month.Total}"));
        var line = Assert.Single(dashboard.Spending);
        Assert.Equal(["site (Actions Linux) $2.50 $0.00 $0.00 $5.00 $3.00", "Copilot Premium Request $0.00 $0.00 $0.00 $0.00 $4.40"],
            line.Charges.Select(charge => $"{charge.Item} {string.Join(' ', charge.Months)}"));
        Assert.Equal("$5.00", Assert.Single(line.LastMonth).ToString());
    }

    [Fact]
    public async Task OnlyTheLargestChargesOfAllAccountsHaveARowAtFirst()
    {
        app.Providers.Answer("/users/ada/settings/billing/usage?year=2026&month=11", """
            {"usageItems":[
              {"date":"2026-11-30T00:00:00Z","product":"actions","sku":"Actions Linux","grossAmount":0.5,"discountAmount":0,"netAmount":0.5,"repositoryName":"ada/site"},
              {"date":"2026-11-30T00:00:00Z","product":"actions","sku":"Actions Linux","grossAmount":0.25,"discountAmount":0,"netAmount":0.25,"repositoryName":"ada/app"}]}
            """);
        app.Providers.Answer("brightdata.com/status", """{"customer":"example"}""");
        app.Providers.Answer("/customer/balance", """{"balance":50}""");
        app.Providers.Answer("/costs/export/json", JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["2026-10-05"] = Enumerable.Range(1, 12).ToDictionary(dollars => $"zone-{dollars}")
        }));
        await app.Connect("brightdata", new() { Secrets = new() { ["ApiKey"] = "bright-key" } });
        await Connect();
        await app.Start();
        var home = await app.Read("/");
        Assert.Contains("Bright Data – – $78.00 – – zone-12 – – $12.00 – –", home);
        Assert.Contains("zone-3 – – $3.00 – – 2 more – – $3.00 – – GitHub – – – $0.75 – 2 charges – – – $0.75 –", home);
    }

    // What builds in a private repository used, in minutes on Linux. December's is this month's.
    void Used(int minutes, int month = 12) => app.Providers.Answer($"/settings/billing/usage?year=2026&month={month}", $$"""
        {"usageItems":[{"date":"2026-{{month}}-02T00:00:00Z","product":"actions","sku":"Actions Linux","unitType":"Minutes","quantity":{{minutes}},"grossAmount":{{minutes * 0.006m}},"discountAmount":{{minutes * 0.006m}},"netAmount":0,"repositoryName":"app"}]}
        """);

    [Theory]
    [InlineData("free", "800 of 2,000 left.")]
    [InlineData("pro", "1,800 of 3,000 left.")]
    // What another one includes isn't known.
    [InlineData("enterprise", null)]
    [InlineData(null, null)]
    public async Task ThePlansMinutesAreCountedTheWayGitHubCountsThem(string name, string expected)
    {
        plan = name;
        app.Providers.Answer("/user/repos?visibility=public", """[{"full_name":"ada/site"}]""");
        app.Providers.Answer("/settings/billing/usage?year=2026&month=12", """
            {"usageItems":[
              {"date":"2026-12-02T00:00:00Z","product":"actions","sku":"Actions Linux","unitType":"Minutes","quantity":600,"grossAmount":3.6,"discountAmount":3.6,"netAmount":0,"repositoryName":"app"},
              {"date":"2026-12-03T00:00:00Z","product":"actions","sku":"Actions Linux","unitType":"Minutes","quantity":100,"grossAmount":0.6,"discountAmount":0.6,"netAmount":0,"repositoryName":"api"},
              {"date":"2026-12-03T00:00:00Z","product":"actions","sku":"Actions Windows","unitType":"Minutes","quantity":300,"grossAmount":3,"discountAmount":3,"netAmount":0,"repositoryName":"app"},
              {"date":"2026-12-03T00:00:00Z","product":"actions","sku":"Actions Linux","unitType":"Minutes","quantity":900,"grossAmount":5.4,"discountAmount":5.4,"netAmount":0,"repositoryName":"site"},
              {"date":"2026-12-03T00:00:00Z","product":"actions","sku":"Actions storage","unitType":"GigabyteHours","quantity":9000,"grossAmount":3.02,"discountAmount":3.02,"netAmount":0,"repositoryName":"app"}]}
            """);
        Used(1999, month: 11);
        var minutes = (await Connect()).Minutes;
        await app.Start();
        var home = await app.Read("/");
        Assert.Equal(expected is not null, home.Contains("Actions minutes"));
        if (expected is not null)
        {
            // The 300 on Windows cost as much as 500 on Linux, and those of a public repository are free.
            Assert.Contains($"GitHub Actions minutes Updated 10:00 AM {expected} You get new ones in 17 days. 1,200 used app Linux 600 app Windows 500 api Linux 100 GitHub Updated", home);
            Assert.Equal(["https://github.com/ada/app/actions", "https://github.com/ada/api/actions"], minutes.Item.Runners.Select(runner => runner.Url).Distinct());
            await app.Get<DashboardService>().Fold("GitHub Actions minutes", isOpen: false);
            Assert.Contains($"{expected} You get new ones in 17 days. GitHub Updated", await app.Read("/"));
        }
    }

    [Theory]
    // One more takes no more room than a row that says so.
    [InlineData(6, "app-6 Linux 60 app-5 Linux 50 app-4 Linux 40 app-3 Linux 30 app-2 Linux 20 app-1 Linux 10 GitHub Updated")]
    [InlineData(8, "app-8 Linux 80 app-7 Linux 70 app-6 Linux 60 app-5 Linux 50 app-4 Linux 40 3 others 60 GitHub Updated")]
    public async Task WhatUsedTheMostMinutesComesFirst(int count, string expected)
    {
        plan = "free";
        app.Providers.Answer("/settings/billing/usage?year=2026&month=12", JsonSerializer.Serialize(new
        {
            usageItems = Enumerable.Range(1, count).Select(number => new
            {
                date = "2026-12-02T00:00:00Z", sku = "Actions Linux", unitType = "Minutes", grossAmount = number * 0.06m, netAmount = 0, repositoryName = $"app-{number}"
            })
        }));
        await Connect();
        await app.Start();
        Assert.Contains(expected, await app.Read("/"));
    }

    [Fact]
    public async Task MinutesCountWithoutTheirRepository()
    {
        plan = "free";
        app.Providers.Answer("/settings/billing/usage?year=2026&month=12", """
            {"usageItems":[{"date":"2026-12-02T00:00:00Z","product":"actions","sku":"Actions macOS 3-core","unitType":"Minutes","quantity":3,"grossAmount":0.186,"discountAmount":0.186,"netAmount":0}]}
            """);
        await Connect();
        await app.Start();
        Assert.Contains("1,969 of 2,000 left. You get new ones in 17 days. 31 used Unknown macOS 3-core 31 GitHub Updated", await app.Read("/"));
    }

    [Theory]
    [InlineData(0, "Updated 10:00 AM 2,000 of 2,000 left. You get new ones in 17 days. GitHub Updated")]
    [InlineData(2300, "Updated 10:00 AM 0 of 2,000 left. You get new ones in 17 days. 2,300 used app Linux 2,300 GitHub Updated")]
    public async Task ThereAreNeverFewerThanNoMinutesLeft(int minutes, string expected)
    {
        plan = "free";
        Used(minutes);
        await Connect();
        await app.Start();
        Assert.Contains(expected, await app.Read("/"));
    }

    [Fact]
    public async Task TheMinutesSayWhenTheyWereRead()
    {
        plan = "free";
        await Connect();
        // Builds are due again before they are.
        await app.SyncAfter(TimeSpan.FromMinutes(5));
        await app.Start();
        var home = await app.Read("/");
        Assert.Contains("GitHub Actions minutes Updated 10:00 AM", home);
        Assert.Contains("GitHub Updated 10:05 AM", home);
    }

    [Theory]
    [InlineData(1600, "! Needs attention 2 Dismiss all Release failed in ada/repo-1.")]
    [InlineData(2000, "✕ Needs attention 2 Dismiss all Your GitHub plan's Actions minutes are used up.")]
    public async Task TheTitleHasTheSignOfTheWorst(int minutes, string expected)
    {
        plan = "free";
        workflows.Add(("Release", "FAILURE"));
        Used(minutes);
        await Connect();
        await app.Start();
        Assert.Contains(expected, await app.Read("/"));
    }

    [Theory]
    [InlineData(1599, null, false)]
    [InlineData(1600, "You've used 80% of your GitHub plan's Actions minutes.", false)]
    [InlineData(1999, "You've used 99% of your GitHub plan's Actions minutes.", false)]
    [InlineData(2000, "Your GitHub plan's Actions minutes are used up.", true)]
    [InlineData(2300, "Your GitHub plan's Actions minutes are used up.", true)]
    public async Task RunningOutOfMinutesNeedsAttention(int minutes, string expected, bool isCritical)
    {
        plan = "free";
        Used(minutes);
        var alert = (await Connect()).Alerts.SingleOrDefault();
        Assert.Equal((expected, isCritical), (alert?.Title, alert?.IsCritical ?? false));
        if (alert is not null)
        {
            Assert.EndsWith("in 17 days.", alert.Detail);
            Assert.Equal(("Open billing", "https://github.com/settings/billing"), (alert.Action, alert.Url));
        }
    }

    [Fact]
    public async Task TheAccountsPageSaysWhenEachWarningShowsAgain()
    {
        plan = "free";
        var id = Assert.Single((await Connect()).Connections).Id;
        await app.Start();
        Assert.Contains("Warnings What can need your attention, and when it shows again after you dismiss it. Warning Shows again "
            + "A build failed the next time it fails "
            + "80% of your plan's Actions minutes are used when they're used up, or when next month's run low "
            + "Your plan's Actions minutes are used up when next month's run low "
            + "GitHub needs you to sign in again the next time you have to sign in "
            + "Something stopped updating the next time it stops updating "
            + "Info What you may want to know, and when it shows again after you dismiss it. Info Shows again "
            + "Someone mentioned you, assigned you or asked for your review the next time something happens there "
            + "There's news in a pull request or issue you opened the next time something happens there "
            + "Someone else opened a pull request or issue in one of your repositories the next time someone else comments on it", await app.Read($"/connections/{id}"));
        // There was no budget to go over.
        await app.Get<ConnectionService>().WarnAbove(id, 5, default);
        Assert.Contains("A month went over your budget the next time you go over, such as next month", await app.Read($"/connections/{id}"));
    }

    [Fact]
    public async Task ANewMonthBringsNewMinutes()
    {
        plan = "free";
        Used(1900);
        Assert.Single((await Connect()).Alerts);
        // Within the hour, as they can run out within a day.
        Used(1960);
        Assert.Equal(1960, (await app.SyncAfter(TimeSpan.FromHours(1))).Minutes.Item.Used);
        app.Time.Now += TimeSpan.FromDays(17);
        var dashboard = await app.Dashboard();
        Assert.Null(dashboard.Minutes);
        Assert.Empty(dashboard.Alerts);
        dashboard = await app.SyncAfter(TimeSpan.Zero);
        Assert.Equal((0, 2000), (dashboard.Minutes.Item.Used, dashboard.Minutes.Item.Included));
        Assert.Empty(dashboard.Alerts);
    }

    [Fact]
    public async Task BillingWaitsForTheUsersOk()
    {
        app.Providers.Answer("/settings/billing/usage", """{"message":"Not Found"}""", HttpStatusCode.NotFound);
        var dashboard = await Connect();
        var id = dashboard.Connections[0].Id;
        var alert = Assert.Single(dashboard.Alerts);
        Assert.Equal(("GitHub needs your OK to show what you pay.", "Builds and notifications are current. You get a code to enter on GitHub's page, just once."), (alert.Title, alert.Detail));
        Assert.Equal(("Allow it on GitHub", $"/connections/{id}/reconnect"), (alert.Action, alert.Url));
        Assert.Null(dashboard.Total);

        app.Providers.Answer("/settings/billing/usage", """{"usageItems":[]}""");
        var (connections, access) = (app.Get<ConnectionService>(), new Access { Settings = dashboard.Connections[0].Settings });
        await connections.Reconnect(id, await connections.Verify(app.Provider("github"), access, default), access, default);
        dashboard = await app.Dashboard();
        Assert.Empty(dashboard.Alerts);
        Assert.Empty(dashboard.Total);
    }

    [Fact]
    public async Task OnlyTheChosenRepositoriesAreAskedAbout()
    {
        Repositories(5);
        Assert.Equal("ada/repo-4", Assert.Single((await Connect("4")).Repos).Item.Name);
        Assert.Single(app.Providers.Requests, url => url.Contains("/actions/workflows"));
    }

    [Fact]
    public async Task ASignInThatCannotSeeBuildsNeedsAccess()
    {
        app.Providers.Answer("/actions/workflows", """{"message":"Resource not accessible"}""", HttpStatusCode.Forbidden);
        var alert = Assert.Single((await Connect()).Alerts);
        Assert.Equal(("GitHub builds have never synced.", "Notifications and spending are current. Your account needs read access to the repositories and their Actions.", "Check permissions"),
            (alert.Title, alert.Detail, alert.Action));
    }

    [Fact]
    public async Task ASignInThatWasTakenBackIsRepeated()
    {
        await Connect();
        app.Providers.Answer("api.github.com", """{"message":"Bad credentials"}""", HttpStatusCode.Unauthorized);
        var alert = Assert.Single((await app.SyncAfter(TimeSpan.FromMinutes(5))).Alerts);
        Assert.Equal(("GitHub needs you to sign in again.", "GitHub: Builds, notifications and spending stopped updating after 10:00 AM.", "Reconnect GitHub"),
            (alert.Title, alert.Detail, alert.Action));
    }

    [Fact]
    public async Task ARateLimitWaitsUntilItResets()
    {
        await Connect();
        app.Providers.Answer("api.github.com", (_, _) =>
        {
            var response = FakeProviders.Json("""{"message":"API rate limit exceeded"}""", HttpStatusCode.Forbidden);
            response.Headers.Add("x-ratelimit-remaining", "0");
            response.Headers.Add("x-ratelimit-reset", $"{app.Time.Now.AddMinutes(40).ToUnixTimeSeconds()}");
            return response;
        });
        var dashboard = await app.SyncAfter(TimeSpan.FromMinutes(5));
        var snapshot = Builds(dashboard);
        // It isn't missing access, though the answer has the same status.
        Assert.Equal((Problem.Temporary, app.Time.Now.AddMinutes(40)), (snapshot.Problem, snapshot.NextAttemptAt));
        Assert.Single(dashboard.Repos);
    }
}
