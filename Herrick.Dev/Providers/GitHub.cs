using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Herrick.Dev.Data;

namespace Herrick.Dev.Providers;

/// <summary>
/// The most recently pushed repositories, with the latest GitHub Actions run of each, read with the GitHub CLI's sign-in.
/// </summary>
public sealed partial class GitHub(Api api, Cli cli) : Provider
{
    const int Shown = 15;
    const int PageSize = 100;

    public override string Id => "github";

    public override string Name => "GitHub";

    public override string Shows => $"Last push and latest build for your {Shown} most active repositories";

    public override string SetupUrl => "https://cli.github.com";

    public override string[] Steps =>
    [
        "Install the GitHub CLI, GitHub's free command-line tool, unless you have it already.",
        "If it isn't signed in on this PC yet, continuing gives you a code to enter on GitHub's page."
    ];

    public override string Charges => "Free.";

    public override Tool Tool { get; } = new("GitHub CLI", "gh.exe", @"%ProgramFiles%\GitHub CLI", "no oauth token found", "gh auth login");

    public override Field[] Fields => [];

    public override Source[] Sources =>
    [
        new("builds", "builds", Section.GitHub, TimeSpan.FromMinutes(5), "read access to the repositories and their Actions", Builds)
    ];

    public override string ManageUrl => "https://github.com/settings/applications";

    public override string Choices => "repositories";

    public override string Rejected => "GitHub needs you to sign in again.";

    public override string Replace => "Reconnect GitHub";

    public override Task SignIn(Connection connection, Action<SignInCode> show, CancellationToken ct) =>
        cli.SignIn(Tool, "auth login --hostname github.com --web", line =>
        {
            if (OneTimeCode().Match(line) is { Success: true } code)
            {
                show(new(code.Value, "https://github.com/login/device"));
            }
        }, ct);

    [GeneratedRegex("[0-9A-Z]{4}-[0-9A-Z]{4}")]
    private static partial Regex OneTimeCode();

    public override async Task<Account> Verify(Access access, CancellationToken ct)
    {
        var user = await Get("/user", access, ct);
        // It stays with the account it was connected for, whichever one the user switches to later.
        access.Settings.TryAdd("Login", (string)user["login"]);
        return new(user["id"].ToString(), (string)user["login"], [.. (await Repositories(access, _ => true, int.MaxValue, ct))
            .Select(repo => new Choice(repo["id"].ToString(), (string)repo["full_name"]))]);
    }

    async Task<SourceData> Builds(Access access, CancellationToken ct)
    {
        var repositories = await Repositories(access, access.Tracks, Shown, ct);
        var repos = await Task.WhenAll(repositories.Take(Shown).Select(repo => WithBuild(repo, access, ct)));
        // One repository can hide its builds. When they all do, it's the sign-in that lacks access.
        if (repos.Length > 0 && repos.All(repo => repo.Build.Result == BuildResult.Unknown))
        {
            throw new ProviderException(Problem.Permission, "The sign-in can see repositories but not their Actions runs.");
        }
        return new() { Repos = [.. repos] };
    }

    // The most recently pushed come first, so it stops asking for more once there are enough.
    async Task<List<JsonNode>> Repositories(Access access, Func<string, bool> isWanted, int enough, CancellationToken ct)
    {
        var repositories = new List<JsonNode>();
        for (var page = 1; repositories.Count < enough; page++)
        {
            var batch = (await Get($"/user/repos?sort=pushed&per_page={PageSize}&page={page}", access, ct)).AsArray();
            repositories.AddRange(batch.Where(repo => !(bool)repo["archived"] && isWanted(repo["id"].ToString())));
            if (batch.Count < PageSize)
            {
                break;
            }
        }
        return repositories;
    }

    async Task<Repo> WithBuild(JsonNode repo, Access access, CancellationToken ct) => new((string)repo["full_name"],
        (string)repo["html_url"], (DateTimeOffset?)repo["pushed_at"], await LatestBuild((string)repo["full_name"], access, ct));

    async Task<Build> LatestBuild(string repository, Access access, CancellationToken ct)
    {
        JsonNode runs;
        try
        {
            runs = await Get($"/repos/{repository}/actions/runs?per_page=1", access, ct);
        }
        catch (ProviderException e) when (e.Problem is Problem.Permission or Problem.Setup)
        {
            return new(BuildResult.Unknown);
        }

        if (runs["workflow_runs"].AsArray() is not [{ } run, ..])
        {
            return new(BuildResult.None);
        }
        var conclusion = (string)run["conclusion"];
        var result = conclusion switch
        {
            null => BuildResult.Running,
            "success" => BuildResult.Passed,
            "failure" or "timed_out" or "startup_failure" => BuildResult.Failed,
            _ => BuildResult.Other
        };
        return new(result, conclusion, (string)run["name"], (string)run["head_branch"], (DateTimeOffset?)run["run_started_at"],
            (string)run["html_url"]);
    }

    async Task<JsonNode> Get(string path, Access access, CancellationToken ct)
    {
        var request = Api.Request(HttpMethod.Get, "https://api.github.com" + path, access.Token ??= await Token(access, ct));
        request.Headers.Add("X-GitHub-Api-Version", "2026-03-10");
        return await api.Send(request, ct);
    }

    async Task<string> Token(Access access, CancellationToken ct)
    {
        var user = access.Settings.GetValueOrDefault("Login") is { } login ? $" --user {login}" : "";
        return (await cli.Ask(Tool, $"auth token --hostname github.com{user}", ct)).Trim();
    }
}
