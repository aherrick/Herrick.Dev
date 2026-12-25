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

    static Access Access() => new() { Secrets = new() { ["Token"] = "github_pat_example" } };

    // GitHub gives a hundred at a time.
    void Repositories(int count, string expires = null) => app.Providers.Answer("/user/repos", (request, _) =>
    {
        var page = int.Parse(QueryHelpers.ParseQuery(request.RequestUri.Query)["page"]);
        var response = FakeProviders.Json($"[{string.Join(",", Enumerable.Range(1, count).Skip((page - 1) * 100).Take(100).Select(number => $$"""
            {"id":{{number}},"full_name":"ada/repo-{{number}}","html_url":"https://github.com/ada/repo-{{number}}","archived":{{(number == 2 ? "true" : "false")}},"pushed_at":"2026-12-14T20:00:00Z"}
            """))}]");
        if (expires is not null)
        {
            response.Headers.Add("github-authentication-token-expiration", expires);
        }
        return response;
    });

    void LatestRun(string conclusion) => app.Providers.Answer("/actions/runs", $$"""
        {"workflow_runs":[{"name":"CI","head_branch":"main","conclusion":{{(conclusion is null ? "null" : $"\"{conclusion}\"")}},"run_started_at":"2026-12-15T14:00:00Z","html_url":"https://github.com/ada/repo-1/actions/runs/7"}]}
        """);

    async Task<Dashboard> Connect()
    {
        await app.Connect("github", Access());
        return await app.Dashboard();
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
        var access = Access();
        access.Tracked = [$"{count}"];
        await app.Connect("github", access);
        var dashboard = await app.Dashboard();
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
        var access = Access();
        access.Tracked = ["4"];
        await app.Connect("github", access);
        Assert.Equal("ada/repo-4", Assert.Single((await app.Dashboard()).Repos).Item.Name);
        Assert.Single(app.Providers.Requests, url => url.Contains("/actions/runs"));
    }

    [Fact]
    public async Task ATokenThatCannotSeeBuildsNeedsAccess()
    {
        app.Providers.Answer("/actions/runs", """{"message":"Resource not accessible by personal access token"}""", HttpStatusCode.Forbidden);
        var alert = Assert.Single((await Connect()).Alerts);
        Assert.Equal(("GitHub builds have never synced.", "Your account needs read access to Actions and Metadata.", "Check permissions"),
            (alert.Title, alert.Detail, alert.Action));
    }

    [Fact]
    public async Task ARejectedTokenIsReplaced()
    {
        await Connect();
        app.Providers.Answer("api.github.com", """{"message":"Bad credentials"}""", HttpStatusCode.Unauthorized);
        var alert = Assert.Single((await app.SyncAfter(TimeSpan.FromMinutes(5))).Alerts);
        Assert.Equal(("GitHub rejected the saved token.", "GitHub: Builds stopped updating after 10:00 AM.", "Update token"),
            (alert.Title, alert.Detail, alert.Action));
    }

    [Fact]
    public async Task TheTokenItselfIsARenewal()
    {
        Repositories(1, "2027-01-05 09:30:00 UTC");
        var dashboard = await Connect();
        Assert.Equal(("GitHub token", "Access token", new DateOnly(2027, 1, 5)), Assert.Single(dashboard.Renewals) is var line ? (line.Name, line.Kind, line.Date) : default);
        Assert.Equal("GitHub token expires in 21 days.", Assert.Single(dashboard.Alerts).Title);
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
