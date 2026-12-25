using System.Globalization;
using System.Text.Json.Nodes;
using Herrick.Dev.Data;

namespace Herrick.Dev.Providers;

/// <summary>The most recently pushed repositories, with the latest GitHub Actions run of each.</summary>
public sealed class GitHub(Api api) : Provider
{
    const int Shown = 15;
    const int PageSize = 100;

    public override string Id => "github";

    public override string Name => "GitHub";

    public override string Shows => $"Last push and latest build for your {Shown} most active repositories";

    // Fills in the permission as well.
    public override string SetupUrl => "https://github.com/settings/personal-access-tokens/new?name=Herrick.Dev&actions=read";

    public override string[] Steps =>
    [
        "Create a fine-grained personal access token. The setup page has its permission filled in: Actions, read-only. GitHub adds Metadata by itself.",
        "Under Repository access, choose all your repositories, or only the ones to show.",
        "Copy the token when GitHub shows it. It's shown only once."
    ];

    public override string Charges => "Free.";

    public override Field[] Fields => [new("Token", "Personal access token") { IsSecret = true }];

    public override Source[] Sources =>
    [
        new("builds", "builds", Section.GitHub, TimeSpan.FromMinutes(5), "read access to Actions and Metadata", Builds)
    ];

    public override string ManageUrl => "https://github.com/settings/personal-access-tokens";

    public override string Choices => "repositories";

    public override string Rejected => "GitHub rejected the saved token.";

    public override string Replace => "Update token";

    public override async Task<Account> Verify(Access access, CancellationToken ct)
    {
        var user = await api.Send(Request("/user", access), ct);
        var (repositories, _) = await Repositories(access, _ => true, int.MaxValue, ct);
        return new(user["id"].ToString(), (string)user["login"],
            [.. repositories.Select(repo => new Choice(repo["id"].ToString(), (string)repo["full_name"]))]);
    }

    async Task<SourceData> Builds(Access access, CancellationToken ct)
    {
        var (repositories, tokenExpires) = await Repositories(access, access.Tracks, Shown, ct);
        var repos = await Task.WhenAll(repositories.Take(Shown).Select(repo => WithBuild(repo, access, ct)));
        // One repository can hide its builds. When they all do, it's the token that lacks access.
        if (repos.Length > 0 && repos.All(repo => repo.Build.Result == BuildResult.Unknown))
        {
            throw new ProviderException(Problem.Permission, "The token can see repositories but not their Actions runs.");
        }
        return new()
        {
            Repos = [.. repos],
            Renewals = tokenExpires is { } expires ? [new("GitHub token", RenewalKind.Token, expires, ManageUrl)] : []
        };
    }

    // The most recently pushed come first, so it stops asking for more once there are enough.
    async Task<(List<JsonNode> Repositories, DateTimeOffset? TokenExpires)> Repositories(Access access, Func<string, bool> isWanted,
        int enough, CancellationToken ct)
    {
        var repositories = new List<JsonNode>();
        DateTimeOffset? tokenExpires = null;
        for (var page = 1; repositories.Count < enough; page++)
        {
            using var response = await api.Respond(Request($"/user/repos?sort=pushed&per_page={PageSize}&page={page}", access), ct);
            tokenExpires = TokenExpiry(response);
            var batch = (await Api.Read(response, ct)).AsArray();
            repositories.AddRange(batch.Where(repo => !(bool)repo["archived"] && isWanted(repo["id"].ToString())));
            if (batch.Count < PageSize)
            {
                break;
            }
        }
        return (repositories, tokenExpires);
    }

    async Task<Repo> WithBuild(JsonNode repo, Access access, CancellationToken ct) => new((string)repo["full_name"],
        (string)repo["html_url"], (DateTimeOffset?)repo["pushed_at"], await LatestBuild((string)repo["full_name"], access, ct));

    async Task<Build> LatestBuild(string repository, Access access, CancellationToken ct)
    {
        JsonNode runs;
        try
        {
            runs = await api.Send(Request($"/repos/{repository}/actions/runs?per_page=1", access), ct);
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

    // GitHub sends when a token expires with every answer, such as "2027-01-23 14:05:31 UTC".
    static DateTimeOffset? TokenExpiry(HttpResponseMessage response) =>
        DateTimeOffset.TryParse(Api.Header(response, "github-authentication-token-expiration")?.Replace("UTC", "+00:00"),
            CultureInfo.InvariantCulture, out var expires) ? expires : null;

    static HttpRequestMessage Request(string path, Access access)
    {
        var request = Api.Request(HttpMethod.Get, "https://api.github.com" + path, access.Secrets["Token"]);
        request.Headers.Add("X-GitHub-Api-Version", "2026-03-10");
        return request;
    }
}
