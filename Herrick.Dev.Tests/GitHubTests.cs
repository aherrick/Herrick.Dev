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

    public GitHubTests()
    {
        app.Providers.Answer("api.github.com/user", """{"id":42,"login":"ada"}""");
        app.Providers.Answer("/settings/billing/usage", """{"usageItems":[]}""");
        app.Providers.Answer("/actions/workflows", (request, _) =>
        {
            var repository = request.RequestUri.Segments[3].TrimEnd('/');
            return FakeProviders.Json(JsonSerializer.Serialize(new
            {
                workflows = workflows.Select((_, index) => new { node_id = $"{repository} {index}", state = "active" })
                    .Append(new { node_id = "off", state = "disabled_manually" })
            }));
        });
        app.Providers.Answer("api.github.com/graphql", (_, body) =>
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
        Assert.Equal(("Its latest run on main was 8:00 AM.", "Open build", "https://github.com/ada/repo-1/actions/runs/1"),
            (dashboard.Alerts[0].Detail, dashboard.Alerts[0].Action, dashboard.Alerts[0].Url));
        Assert.Empty((await app.SyncAfter(TimeSpan.FromDays(8))).Alerts);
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
        Assert.Equal(2, app.Providers.Requests.Count(url => url.Contains("/graphql")));
    }

    [Fact]
    public async Task ARepositoryThatHidesItsBuildsIsUnknown()
    {
        Repositories(3);
        app.Providers.Answer("/repo-3/actions/workflows", """{"message":"Not Found"}""", HttpStatusCode.NotFound);
        var dashboard = await Connect();
        Assert.Equal(["ada/repo-1 Passed", "ada/repo-3 Unknown"], dashboard.Repos.Select(row => $"{row.Item.Name} {Assert.Single(row.Item.Builds).Result}"));
        Assert.Empty(dashboard.Alerts);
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
        var dashboard = await Connect();
        Assert.Equal("$7.40", Assert.Single(dashboard.Total).ToString());
        var line = Assert.Single(dashboard.Spending);
        Assert.Equal(["Copilot Premium Request $4.40 $0.00", "site (Actions Linux) $3.00 $5.00"],
            line.Charges.Select(charge => $"{charge.Item} {charge.ThisMonth} {charge.LastMonth}"));
        Assert.Equal("$5.00", Assert.Single(line.LastMonth).ToString());
    }

    [Fact]
    public async Task BillingWaitsForTheUsersOk()
    {
        app.Providers.Answer("/settings/billing/usage", """{"message":"Not Found"}""", HttpStatusCode.NotFound);
        var dashboard = await Connect();
        var id = dashboard.Connections[0].Id;
        var alert = Assert.Single(dashboard.Alerts);
        Assert.Equal(("GitHub needs your OK to show what you pay.", "Builds are current. You get a code to enter on GitHub's page, just once."), (alert.Title, alert.Detail));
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
        Assert.Equal(("GitHub builds have never synced.", "Spending is current. Your account needs read access to the repositories and their Actions.", "Check permissions"),
            (alert.Title, alert.Detail, alert.Action));
    }

    [Fact]
    public async Task ASignInThatWasTakenBackIsRepeated()
    {
        await Connect();
        app.Providers.Answer("api.github.com", """{"message":"Bad credentials"}""", HttpStatusCode.Unauthorized);
        var alert = Assert.Single((await app.SyncAfter(TimeSpan.FromMinutes(5))).Alerts);
        Assert.Equal(("GitHub needs you to sign in again.", "GitHub: Builds and spending stopped updating after 10:00 AM.", "Reconnect GitHub"),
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
