using System.Net;
using Herrick.Dev.Data;
using Herrick.Dev.Providers;
using Herrick.Dev.Services;
using Microsoft.AspNetCore.WebUtilities;

namespace Herrick.Dev.Tests;

public sealed class GitHubTests : IAsyncDisposable
{
    readonly TestApp app = new();

    public GitHubTests()
    {
        app.Providers.Answer("api.github.com/user", """{"id":42,"login":"ada"}""");
        app.Providers.Answer("/actions/runs", """{"workflow_runs":[]}""");
        Repositories(1);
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

    void LatestRun(string conclusion) => app.Providers.Answer("/actions/runs", $$"""
        {"workflow_runs":[{"name":"CI","head_branch":"main","conclusion":{{(conclusion is null ? "null" : $"\"{conclusion}\"")}},"run_started_at":"2026-12-15T14:00:00Z","html_url":"https://github.com/ada/repo-1/actions/runs/7"}]}
        """);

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
    [InlineData("no oauth token found for github.com\n", Problem.SignIn, "no oauth token found for github.com")]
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

    [Fact]
    public async Task SigningInShowsTheCodeGitHubAsksFor()
    {
        SignInCode shown = null;
        await app.Provider("github").SignIn(null, code => shown = code, default);
        Assert.Equal(new("ABCD-1234", "https://github.com/login/device"), shown);
    }

    [Fact]
    public async Task TheFifteenMostRecentlyPushedActiveRepositoriesAreShown()
    {
        Repositories(20);
        var repos = (await Connect()).Repos;
        Assert.Equal(15, repos.Count);
        // The second is archived.
        Assert.Equal(["ada/repo-1", "ada/repo-3"], repos.Take(2).Select(row => row.Item.Name));
        Assert.Equal(15, app.Providers.Requests.Count(url => url.Contains("/actions/runs")));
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
    [InlineData("success", BuildResult.Passed)]
    [InlineData("failure", BuildResult.Failed)]
    [InlineData("timed_out", BuildResult.Failed)]
    [InlineData(null, BuildResult.Running)]
    // Neither passed nor failed, so it can't look healthy.
    [InlineData("action_required", BuildResult.Other)]
    [InlineData("cancelled", BuildResult.Other)]
    public async Task TheLatestBuildIsShownAsItEnded(string conclusion, BuildResult expected)
    {
        LatestRun(conclusion);
        var build = Assert.Single((await Connect()).Repos).Item.Build;
        Assert.Equal((expected, "CI", "main", "https://github.com/ada/repo-1/actions/runs/7"), (build.Result, build.Workflow, build.Branch, build.Url));
    }

    [Fact]
    public async Task AFailedBuildNeedsAttentionForAWeek()
    {
        LatestRun("failure");
        var alert = Assert.Single((await Connect()).Alerts);
        Assert.Equal(("The latest build of ada/repo-1 failed.", "CI on main, 9:00 AM.", "Open build"), (alert.Title, alert.Detail, alert.Action));
        Assert.Empty((await app.SyncAfter(TimeSpan.FromDays(8))).Alerts);
    }

    [Fact]
    public async Task OnlyTheChosenRepositoriesAreAskedAbout()
    {
        Repositories(5);
        Assert.Equal("ada/repo-4", Assert.Single((await Connect("4")).Repos).Item.Name);
        Assert.Single(app.Providers.Requests, url => url.Contains("/actions/runs"));
    }

    [Fact]
    public async Task ASignInThatCannotSeeBuildsNeedsAccess()
    {
        app.Providers.Answer("/actions/runs", """{"message":"Resource not accessible"}""", HttpStatusCode.Forbidden);
        var alert = Assert.Single((await Connect()).Alerts);
        Assert.Equal(("GitHub builds have never synced.", "Your account needs read access to the repositories and their Actions.", "Check permissions"),
            (alert.Title, alert.Detail, alert.Action));
    }

    [Fact]
    public async Task ASignInThatWasTakenBackIsRepeated()
    {
        await Connect();
        app.Providers.Answer("api.github.com", """{"message":"Bad credentials"}""", HttpStatusCode.Unauthorized);
        var alert = Assert.Single((await app.SyncAfter(TimeSpan.FromMinutes(5))).Alerts);
        Assert.Equal(("GitHub needs you to sign in again.", "GitHub: Builds stopped updating after 10:00 AM.", "Reconnect GitHub"),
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
        var snapshot = Assert.Single(dashboard.Connections[0].Snapshots);
        // It isn't missing access, though the answer has the same status.
        Assert.Equal((Problem.Temporary, app.Time.Now.AddMinutes(40)), (snapshot.Problem, snapshot.NextAttemptAt));
        Assert.Single(dashboard.Repos);
    }
}
