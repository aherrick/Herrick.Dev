using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Herrick.Dev.Data;

namespace Herrick.Dev.Providers;

/// <summary>
/// The most recently pushed repositories with the latest GitHub Actions run of each workflow, the notifications that are
/// about the user, what other people opened in the user's repositories, and what GitHub charges, read with the GitHub CLI's
/// sign-in.
/// </summary>
public sealed partial class GitHub(Api api, Cli cli, TimeProvider time) : Provider
{
    const int Shown = 15;
    const int PageSize = 100;
    // The most GitHub gives of these at a time.
    const int NotificationsPageSize = 50;

    // What a plan includes is an amount of money, which GitHub words as minutes on Linux. Those on Windows and macOS cost
    // more, so they use it up faster.
    const decimal LinuxMinute = 0.006m;
    static readonly Dictionary<string, int> Included = new() { ["free"] = 2000, ["pro"] = 3000 };

    // What a notification can be about, and where in the repository its page is.
    static readonly Dictionary<string, (string Name, string Folder)> Subjects = new()
    {
        ["PullRequest"] = ("pull request", "pull"),
        ["Issue"] = ("issue", "issues"),
        ["Discussion"] = ("discussion", "discussions"),
        ["Commit"] = ("commit", "commit")
    };

    // One request for a hundred workflows. GitHub's other API takes one for each. A build that's run again keeps the time it
    // was created, and GitHub also updates old ones long after they ran, so only the jobs tell when it was.
    const string LatestRuns = """
        query($ids: [ID!]!) {
          nodes(ids: $ids) {
            ... on Workflow { id name runs(first: 1) { nodes { url createdAt checkSuite { conclusion branch { name } checkRuns(first: 100) { nodes { completedAt } } } } } }
          }
        }
        """;

    // An issue or pull request, with who wrote what there. A review counts from when it was sent: nobody else sees it before,
    // and it can take its writer a while.
    const string Page = """
        fragment Page on RepositoryNode {
          ... on Issue { ...Text at: createdAt closedAt title url repository { ...Place } comments(last: 100) { nodes { ...Text at: createdAt } } }
          ... on PullRequest { ...Text at: createdAt closedAt title url repository { ...Place } comments(last: 100) { nodes { ...Text at: createdAt } } reviews(last: 100) { nodes { ...Text at: submittedAt } } }
        }
        fragment Text on Comment { __typename viewerDidAuthor author { __typename login } }
        fragment Place on Repository { nameWithOwner owner { ... on User { isViewer } } }
        """;

    // GitHub itself only tells the user about these in repositories they watch. Archived ones can't change anymore.
    const string OpenPages = $$"""
        query($after: String) {
          search(type: ISSUE, query: "user:@me -author:@me is:open archived:false", first: 100, after: $after) {
            pageInfo { hasNextPage endCursor }
            nodes { ...Page }
          }
        }
        {{Page}}
        """;

    public override string Id => "github";

    public override string Name => "GitHub";

    public override string Shows => $"The latest build of every workflow in your {Shown} most active repositories, mentions of you, what's new in your own pull requests and issues, what other people open in your repositories, month-to-date charges, and which repositories use up your plan's Actions minutes";

    public override Step[] Steps =>
    [
        new("Install the GitHub CLI, GitHub's free command-line tool, unless you have it already.", "Get the GitHub CLI", "https://cli.github.com"),
        new("If it isn't signed in on this PC yet, or can't see your billing, you get a code to enter on GitHub's page.")
    ];

    public override string Changes => "Herrick.Dev only reads, unless you run a failed build again.";

    public override string Charges => "Free.";

    public override Tool Tool { get; } = new("GitHub CLI", "gh.exe", @"%ProgramFiles%\GitHub CLI", "no oauth token found", "gh auth login");

    public override Field[] Fields => [];

    public override Source[] Sources =>
    [
        new("builds", "builds", Section.GitHub, TimeSpan.FromMinutes(5), "read access to the repositories and their Actions", Builds),
        new("notifications", "notifications", Section.Info, TimeSpan.FromMinutes(5), "read access to your notifications", Notifications),
        // The minutes a plan includes can run out within a day.
        new(Source.Spending, "spending", Section.Spending, TimeSpan.FromHours(1), "access to billing, which GitHub asks you for once", Spending)
    ];

    public override string ManageUrl => "https://github.com/settings/applications";

    public override string Choices => "repositories";

    public override string Rejected => "GitHub needs you to sign in again.";

    public override string Replace => "Reconnect GitHub";

    // Billing is part of "user", which the CLI doesn't ask for by itself.
    public override async Task SignIn(Connection connection, Action<SignInCode> show, CancellationToken ct)
    {
        void Hear(string line)
        {
            if (OneTimeCode().Match(line) is { Success: true } code)
            {
                show(new(code.Value, "https://github.com/login/device"));
            }
        }

        try
        {
            // Adds to what the sign-in may do already. A new one would take that from the user's other tools.
            await cli.SignIn(Tool, "auth refresh --hostname github.com --scopes user", Hear, ct);
        }
        catch (ProviderException e) when (e.Problem == Problem.SignIn)
        {
            await cli.SignIn(Tool, "auth login --hostname github.com --web --scopes user", Hear, ct);
        }
    }

    [GeneratedRegex("[0-9A-Z]{4}-[0-9A-Z]{4}")]
    private static partial Regex OneTimeCode();

    public override async Task<Account> Verify(Access access, CancellationToken ct)
    {
        var user = await Get("/user", access, ct);
        // It stays with the account it was connected for, whichever one the user switches to later.
        access.Settings.TryAdd("Login", (string)user["login"]);
        var repositories = await Repositories(access, ct)
            .Select(repo => new Choice(repo["id"].ToString(), (string)repo["full_name"])).ToListAsync(ct);
        // It starts with no more than it shows. When they all fit, the choice stays empty, so that new ones show, too.
        if (access.Tracked is [] && repositories.Count > Shown)
        {
            access.Tracked = [.. repositories.Take(Shown).Select(repo => repo.Id)];
        }
        return new(user["id"].ToString(), (string)user["login"], repositories);
    }

    async Task<SourceData> Builds(Access access, CancellationToken ct)
    {
        var repositories = await Repositories(access, ct).Where(repo => access.Tracks(repo["id"].ToString())).Take(Shown).ToListAsync(ct);
        var workflows = await Task.WhenAll(repositories.Select(repo => Workflows((string)repo["full_name"], access, ct)));
        // One repository can hide its builds. When they all do, it's the sign-in that lacks access.
        if (workflows.Length > 0 && Array.TrueForAll(workflows, ids => ids is null))
        {
            throw new ProviderException(Problem.Permission, "The sign-in can see repositories but not their Actions runs.");
        }
        var builds = await LatestBuilds(workflows.SelectMany(ids => ids ?? []), access, ct);
        return new()
        {
            Repos = [.. repositories.Zip(workflows, (repo, ids) =>
                new Repo((string)repo["full_name"], (string)repo["html_url"], (DateTimeOffset?)repo["pushed_at"])
                {
                    Builds = ids is null ? [new(BuildResult.Unknown)]
                        : [.. ids.Where(builds.ContainsKey).Select(id => builds[id]).OrderByDescending(build => build.At)]
                })]
        };
    }

    // The most recently pushed come first.
    IAsyncEnumerable<JsonNode> Repositories(Access access, CancellationToken ct) =>
        List("/user/repos?sort=pushed", PageSize, access, ct).Where(repo => !(bool)repo["archived"]);

    // It asks for the next page only once that's needed.
    async IAsyncEnumerable<JsonNode> List(string path, int size, Access access, [EnumeratorCancellation] CancellationToken ct)
    {
        JsonArray batch;
        var page = 1;
        do
        {
            batch = (await Get($"{path}&per_page={size}&page={page++}", access, ct)).AsArray();
            foreach (var item in batch)
            {
                yield return item;
            }
        }
        while (batch.Count == size);
    }

    // The IDs of those that are turned on, or null when the repository hides them.
    async Task<List<string>> Workflows(string repository, Access access, CancellationToken ct)
    {
        try
        {
            var answer = await Get($"/repos/{repository}/actions/workflows?per_page={PageSize}", access, ct);
            return [.. answer["workflows"].AsArray().Where(workflow => (string)workflow["state"] == "active")
                .Select(workflow => (string)workflow["node_id"])];
        }
        catch (ProviderException e) when (e.Problem is Problem.Permission or Problem.Setup)
        {
            return null;
        }
    }

    // By the ID of the workflow. One that never ran isn't there.
    async Task<Dictionary<string, Build>> LatestBuilds(IEnumerable<string> workflows, Access access, CancellationToken ct)
    {
        var builds = new Dictionary<string, Build>();
        foreach (var ids in workflows.Chunk(PageSize))
        {
            var answer = await Ask(new { query = LatestRuns, variables = new { ids } }, access, ct);
            foreach (var workflow in answer["nodes"].AsArray())
            {
                if (workflow?["runs"]["nodes"].AsArray() is [{ } run])
                {
                    builds.Add((string)workflow["id"], Latest((string)workflow["name"], run));
                }
            }
        }
        return builds;
    }

    static Build Latest(string workflow, JsonNode run)
    {
        var suite = run["checkSuite"];
        var conclusion = ((string)suite["conclusion"])?.ToLowerInvariant();
        var result = conclusion switch
        {
            null => BuildResult.Running,
            "success" => BuildResult.Passed,
            "failure" or "timed_out" or "startup_failure" => BuildResult.Failed,
            _ => BuildResult.Other
        };
        // Those that didn't have to run again keep their time.
        var ended = suite["checkRuns"]["nodes"].AsArray().Max(job => (DateTimeOffset?)job["completedAt"]);
        return new(result, conclusion, workflow, (string)suite["branch"]?["name"], ended ?? (DateTimeOffset)run["createdAt"], (string)run["url"]);
    }

    // Only the jobs that failed and those that waited for them, so that nothing that worked is deployed twice.
    public override async Task RunAgain(Build build, Access access, CancellationToken ct) =>
        await Send(HttpMethod.Post, $"/repos{new Uri(build.Url).AbsolutePath}/rerun-failed-jobs", access, ct);

    // What the user hasn't read yet and is about them: somebody mentioned or assigned them or asked for their review, or
    // it's an issue or the like that they opened. And what other people opened in their repositories, for as long as it's open.
    async Task<SourceData> Notifications(Access access, CancellationToken ct)
    {
        // One that comes in meanwhile moves another to the next page, which then has it again.
        var threads = await List("/notifications?participating=true", NotificationsPageSize, access, ct)
            .DistinctBy(thread => (string)thread["id"]).ToListAsync(ct);
        var pages = await Pages(threads.Select(AddressOf), access, ct);
        return new()
        {
            // Someone can also mention the user in what they opened. That's still one thing.
            Notices = [.. threads.Select(thread => Describe(thread, pages.GetValueOrDefault(AddressOf(thread) ?? "")))
                .Concat(await OpenedByOthers(access, ct).ToListAsync(ct)).Where(notice => notice is not null).DistinctBy(notice => notice.Id)]
        };
    }

    // Null when it isn't about the user.
    static Notice Describe(JsonNode thread, JsonNode page)
    {
        var openedByUser = (bool?)page?["viewerDidAuthor"] == true;
        // What another person opened in the user's repository is in OpenedByOthers while it's open, so this is for what's new
        // there after that. The user hears of it from GitHub when they closed it or wrote something there.
        if (!openedByUser && (bool?)page?["repository"]?["owner"]["isViewer"] == true && IsByPerson(page))
        {
            return Describe(page);
        }
        var (subject, address) = (thread["subject"], AddressOf(thread));
        var name = Subjects.GetValueOrDefault((string)subject["type"]).Name ?? "thread";
        var why = (string)thread["reason"] switch
        {
            "mention" => "You were mentioned",
            // On an issue, this comes before a mention, so it can be that as well.
            "assign" => $"You were assigned to this {name}",
            "review_requested" => "You were asked for a review",
            // GitHub gives a single reason. That the user closed an issue, for example, can hide that they opened it.
            var reason when reason == "author" || openedByUser => $"Your {name}",
            _ => null
        };
        return why is null ? null : new((string)thread["id"], (string)subject["title"], $"{why} in {thread["repository"]["full_name"]}.",
            (DateTimeOffset)thread["updated_at"], $"Open {(address is null ? "notifications" : name)}", address ?? "https://github.com/notifications");
    }

    // What another person opened in the user's repository. Null when it's closed and nobody else wrote anything after that.
    static Notice Describe(JsonNode page)
    {
        var last = ((JsonNode[])[page, .. page["comments"]["nodes"].AsArray(), .. page["reviews"]?["nodes"].AsArray() ?? []])
            .Where(text => !(bool)text["viewerDidAuthor"] && IsByPerson(text)).MaxBy(text => (DateTimeOffset)text["at"]);
        var at = (DateTimeOffset)last["at"];
        if (at <= (DateTimeOffset?)page["closedAt"])
        {
            return null;
        }
        var (name, address) = (Subjects[(string)page["__typename"]].Name, (string)page["url"]);
        // GitHub doesn't say who it was once their account is gone.
        return new(address, (string)page["title"], $"{(string)last["author"]?["login"] ?? "Someone"} {(last == page ? "opened" : "commented on")} this {name} in {page["repository"]["nameWithOwner"]}.",
            at, $"Open {name}", address, IsByOthers: true);
    }

    static bool IsByPerson(JsonNode text) => (string)text["author"]?["__typename"] != "Bot";

    // GitHub gives the address for apps, which ends the same. It's null for what has no page like that.
    static string AddressOf(JsonNode thread) =>
        Subjects.GetValueOrDefault((string)thread["subject"]["type"]).Folder is { } folder && (string)thread["subject"]["url"] is { } address
            ? $"{thread["repository"]["html_url"]}/{folder}/{address.Split('/')[^1]}"
            : null;

    // The issues and pull requests at these addresses, by address. GitHub has null for anything else.
    async Task<Dictionary<string, JsonNode>> Pages(IEnumerable<string> addresses, Access access, CancellationToken ct)
    {
        var pages = new Dictionary<string, JsonNode>();
        foreach (var some in addresses.Where(address => address is not null).Distinct().Chunk(PageSize))
        {
            var questions = some.Select((address, index) => $$"""t{{index}}: resource(url: "{{address}}") { ...Page }""");
            var answer = await Ask(new { query = $"{{ {string.Join(' ', questions)} }} {Page}" }, access, ct);
            foreach (var (index, address) in some.Index())
            {
                pages.Add(address, answer[$"t{index}"]);
            }
        }
        return pages;
    }

    async IAsyncEnumerable<Notice> OpenedByOthers(Access access, [EnumeratorCancellation] CancellationToken ct)
    {
        JsonNode found = null;
        do
        {
            found = (await Ask(new { query = OpenPages, variables = new { after = (string)found?["pageInfo"]["endCursor"] } }, access, ct))["search"];
            foreach (var page in found["nodes"].AsArray().Where(page => page is not null && IsByPerson(page)))
            {
                yield return Describe(page);
            }
        }
        while ((bool)found["pageInfo"]["hasNextPage"]);
    }

    // The past months each time, as GitHub adds to a day after it's over. What a plan includes is already taken off.
    async Task<SourceData> Spending(Access access, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
        var month = new DateOnly(today.Year, today.Month, 1);
        var usage = await Usage(month, access, ct);
        // It gives one month at a time.
        var past = await Task.WhenAll(Enumerable.Range(1, Cost.PastMonths).Select(back => Usage(month.AddMonths(-back), access, ct)));
        return new()
        {
            Costs = [.. past.Append(usage).SelectMany(items => items).Where(item => (decimal)item["netAmount"] != 0).Select(item => new Cost(
                DateOnly.ParseExact(((string)item["date"])[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture),
                Cost.For((string)item["repositoryName"], (string)item["sku"]), (decimal)item["netAmount"], "USD"))],
            CostsSince = month.AddMonths(-Cost.PastMonths),
            Minutes = await Minutes(usage, access, ct)
        };
    }

    async Task<JsonArray> Usage(DateOnly month, Access access, CancellationToken ct)
    {
        try
        {
            return (await Get($"/users/{access.Settings["Login"]}/settings/billing/usage?year={month.Year}&month={month.Month}", access, ct))["usageItems"].AsArray();
        }
        // It hides what a sign-in may not see.
        catch (ProviderException e) when (e.Status == HttpStatusCode.NotFound)
        {
            throw new ProviderException(Problem.Consent, "GitHub needs your OK to show what you pay.");
        }
    }

    // GitHub shows this on its billing page, but not here, so it's added up. Builds of public repositories are free.
    async Task<BuildMinutes> Minutes(JsonArray usage, Access access, CancellationToken ct)
    {
        if (!Included.TryGetValue((string)(await Get("/user", access, ct))["plan"]?["name"] ?? "", out var included))
        {
            return null;
        }
        var free = await List("/user/repos?visibility=public&affiliation=owner", PageSize, access, ct).Select(repo => Name((string)repo["full_name"])).ToHashSetAsync(cancellationToken: ct);
        var counted = usage.Where(item => (string)item["unitType"] == "Minutes" && !free.Contains(Name((string)item["repositoryName"]))).ToList();
        return new(Count(counted), included, "https://github.com/settings/billing")
        {
            // Which workflow it was, GitHub only says on its own pages.
            Runners = [.. counted.GroupBy(item => (Repo: Name((string)item["repositoryName"]), Runner: ((string)item["sku"]).Replace("Actions ", "")))
                .Select(group => new RunnerMinutes(group.Key.Repo, group.Key.Runner, Count(group),
                    group.Key.Repo is null ? null : $"https://github.com/{access.Settings["Login"]}/{group.Key.Repo}/actions"))
                .Where(runner => runner.Used > 0).OrderByDescending(runner => runner.Used)]
        };

        static int Count(IEnumerable<JsonNode> items) => (int)(items.Sum(item => (decimal)item["grossAmount"]) / LinuxMinute);

        static string Name(string repository) => string.IsNullOrEmpty(repository) ? null : repository.Split('/')[^1];
    }

    // GitHub's other API answers 200 even when it's busy, and says so inside.
    async Task<JsonNode> Ask(object question, Access access, CancellationToken ct)
    {
        var answer = await api.Post("https://api.github.com/graphql", access.Token, question, ct);
        return answer["data"] ?? throw new ProviderException(Problem.Temporary, (string)answer["errors"][0]["message"]);
    }

    Task<JsonNode> Get(string path, Access access, CancellationToken ct) => Send(HttpMethod.Get, path, access, ct);

    async Task<JsonNode> Send(HttpMethod method, string path, Access access, CancellationToken ct)
    {
        var request = Api.Request(method, "https://api.github.com" + path, access.Token ??= await Token(access, ct));
        request.Headers.Add("X-GitHub-Api-Version", "2026-03-10");
        return await api.Send(request, ct);
    }

    async Task<string> Token(Access access, CancellationToken ct)
    {
        var user = access.Settings.GetValueOrDefault("Login") is { } login ? $" --user {login}" : "";
        return (await cli.Ask(Tool, $"auth token --hostname github.com{user}", ct)).Trim();
    }
}
