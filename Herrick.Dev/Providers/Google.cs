using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Herrick.Dev.Data;

namespace Herrick.Dev.Providers;

/// <summary>
/// What Android apps have live on Google Play and in review, and Google Cloud projects with what they cost. One service
/// account can see all of it, and nobody has to give it more than they want to see. Google has no API for costs: it exports
/// them to a BigQuery table, so spending needs that export.
/// </summary>
public sealed partial class Google(Api api, GoogleKey key, TimeProvider time) : Provider
{
    const string Console = "https://console.cloud.google.com";
    const string PlayConsole = "https://play.google.com/console";
    const string ForApps = "Only for Android apps";
    const string ForCloud = "Only for Google Cloud";
    const string Scopes = "https://www.googleapis.com/auth/androidpublisher https://www.googleapis.com/auth/playdeveloperreporting "
        + "https://www.googleapis.com/auth/cloud-platform.read-only";

    // An app that isn't in production yet shows the widest test it's in.
    static readonly (string Track, string Name)[] Tests =
        [("beta", "open testing"), ("alpha", "closed testing"), ("internal", "internal testing")];

    public override string Id => "google";

    public override string Name => "Google";

    public override string Shows => "Your Android apps on Google Play, and your Google Cloud projects with month-to-date spending";

    public override Step[] Steps =>
    [
        new("Create a service account in Google Cloud. Use any project, or create one first. Any name will do, and you can skip the optional parts.",
            "Create a service account", $"{Console}/iam-admin/serviceaccounts/create"),
        new("Open it, then Keys, Add key, Create new key and JSON. Google downloads a file. Choose it below, and you get the address the other steps need.",
            "Open service accounts", $"{Console}/iam-admin/serviceaccounts"),
        TurnOn("Google Play Android Developer API", "androidpublisher", ForApps),
        TurnOn("Google Play Developer Reporting API", "playdeveloperreporting", ForApps),
        new("In Play Console, pick the developer account that has your apps, choose Invite new users and enter the address.",
            "Open Play Console", $"{PlayConsole}/developers/users-and-permissions", ForApps),
        new("Under Give account-wide permissions, choose Give access and tick View app information. Leave everything else off and choose Invite user. Nobody has to accept the invitation.",
            Part: ForApps),
        TurnOn("Cloud Resource Manager API", "cloudresourcemanager", ForCloud),
        new("Give the address the Browser role on each project to show.", "Open IAM", $"{Console}/iam-admin/iam", ForCloud),
        new("For spending, turn on the Standard usage cost export to BigQuery. Google starts filling the table within a day.",
            "Open Billing export", $"{Console}/billing/export", ForCloud),
        new("Then give the address BigQuery Data Viewer on that table and BigQuery Job User on its project.", Part: ForCloud)
    ];

    public override string Charges =>
        "Free, apart from spending. That runs one small BigQuery query a day, limited to 10 GB, and BigQuery's first 1 TB each month is free.";

    public override Field[] Fields =>
    [
        GoogleKey.Field,
        new("BillingTable", "Billing export table", "For spending. Copy the table's ID from BigQuery, such as my-project.billing.gcp_billing_export_v1_012345.")
        {
            IsOptional = true
        }
    ];

    public override Source[] Sources =>
    [
        new("releases", "releases", Section.Apps, TimeSpan.FromHours(1), "View app information in Play Console", Releases),
        new("projects", "projects", Section.Resources, TimeSpan.FromHours(1), "the Browser role on each project", Projects),
        new(Source.Spending, "spending", Section.Spending, TimeSpan.FromDays(1),
            "BigQuery Data Viewer on the billing table and BigQuery Job User on its project", Spending) { Setting = "BillingTable" }
    ];

    public override string ManageUrl => $"{Console}/iam-admin/serviceaccounts";

    public override string Choices => "apps";

    public override string NoChoices =>
        "This service account doesn't see any apps yet. They show up once both Google Play APIs are on and it's invited in the developer account that has them.";

    public override string Address(Access access) => GoogleKey.Email(access);

    static Step TurnOn(string api, string id, string part) =>
        new($"In the same project, turn on the {api}.", "Open it", $"{Console}/apis/library/{id}.googleapis.com", part);

    public override async Task<Account> Verify(Access access, CancellationToken ct)
    {
        // BigQuery shows the ID as project:dataset.table in places.
        var table = access.Settings["BillingTable"] = access.Settings.GetValueOrDefault("BillingTable", "").Trim().Replace(':', '.');
        if (table.Length > 0 && !TableId().IsMatch(table))
        {
            throw new ProviderException(Problem.Setup, "The billing table's ID has three parts: project.dataset.table.");
        }
        return new(GoogleKey.Email(access), GoogleKey.Email(access), await Apps(access, ct));
    }

    async Task<SourceData> Releases(Access access, CancellationToken ct)
    {
        var apps = await Apps(access, ct);
        return new()
        {
            Apps = [.. await Task.WhenAll(apps.Where(app => access.Tracks(app.Id)).Select(app => Release(app, access, ct)))],
            Note = apps.Count == 0 ? "No apps yet" : null
        };
    }

    async Task<List<Choice>> Apps(Access access, CancellationToken ct) =>
        [.. (await Search("https://playdeveloperreporting.googleapis.com/v1beta1", "apps", access, ct))
            .Select(app => new Choice((string)app["packageName"], (string)app["displayName"]))];

    // Everything of one kind that the account sees. An API that's off, or access nobody gave, only means it isn't wanted.
    async Task<List<JsonNode>> Search(string url, string kind, Access access, CancellationToken ct)
    {
        var found = new List<JsonNode>();
        string next = null;
        do
        {
            try
            {
                var page = await api.Get($"{url}/{kind}:search?pageSize=100&pageToken={next}", await key.Token(access, Scopes, ct), ct);
                found.AddRange(page[kind]?.AsArray() ?? []);
                next = (string)page["nextPageToken"];
            }
            catch (ProviderException e) when (e.Code == "SERVICE_DISABLED")
            {
                return [];
            }
        }
        while (!string.IsNullOrEmpty(next));
        return found;
    }

    async Task<AppRelease> Release(Choice app, Access access, CancellationToken ct)
    {
        var production = await Track(app, "production", access, ct);
        var published = production.Where(release => State(release) == ReleaseState.Live).ToList();
        if (production.Find(release => State(release) != ReleaseState.Live) is { } pending)
        {
            return Row(app, Version(published.FirstOrDefault()), Version(pending), State(pending), null);
        }
        // Google leaves out releases that no longer reach anyone, so a second one means the newer is still rolling out.
        if (published is [var newer, var older, ..])
        {
            return Row(app, Version(older), Version(newer), ReleaseState.RollingOut, null);
        }
        if (published is [var live])
        {
            return Row(app, Version(live), null, ReleaseState.Live, null);
        }

        foreach (var (track, name) in Tests)
        {
            if (await Track(app, track, access, ct) is [var test, ..])
            {
                var state = State(test) == ReleaseState.Live ? ReleaseState.Testing : State(test);
                return Row(app, null, Version(test), state, name);
            }
        }
        return Row(app, null, null, ReleaseState.None, null);
    }

    static AppRelease Row(Choice app, string live, string next, ReleaseState state, string detail) =>
        new(app.Id, app.Name, "Google Play", live, next, state, detail, PlayConsole);

    // The newest release first.
    async Task<List<JsonNode>> Track(Choice app, string track, Access access, CancellationToken ct)
    {
        var answer = await api.Get($"https://androidpublisher.googleapis.com/androidpublisher/v3/applications/{app.Id}/tracks/{track}/releases",
            await key.Token(access, Scopes, ct), ct);
        return [.. (answer["releases"]?.AsArray() ?? []).OrderByDescending(release =>
            release["activeArtifacts"]?.AsArray().Max(artifact => (int?)artifact["versionCode"]) ?? 0)];
    }

    static string Version(JsonNode release) => (string)release?["releaseName"];

    static ReleaseState State(JsonNode release) => (string)release["releaseLifecycleState"] switch
    {
        "RELEASE_LIFECYCLE_STATE_PUBLISHED" => ReleaseState.Live,
        "RELEASE_LIFECYCLE_STATE_IN_REVIEW" => ReleaseState.InReview,
        "RELEASE_LIFECYCLE_STATE_QUEUED" => ReleaseState.WaitingForReview,
        "RELEASE_LIFECYCLE_STATE_APPROVED_NOT_PUBLISHED" => ReleaseState.Approved,
        "RELEASE_LIFECYCLE_STATE_NOT_APPROVED" => ReleaseState.Rejected,
        _ => ReleaseState.Draft
    };

    async Task<SourceData> Projects(Access access, CancellationToken ct)
    {
        var projects = await Search("https://cloudresourcemanager.googleapis.com/v3", "projects", access, ct);
        return new()
        {
            Resources = [.. projects.Where(project => (string)project["state"] == "ACTIVE")
                .Select(project => new Resource((string)project["displayName"], "Project", (string)project["projectId"], null,
                    $"{Console}/home/dashboard?project={(string)project["projectId"]}"))
                .OrderBy(project => project.Name)],
            Note = projects.Count == 0
                ? "No projects yet. They show up once the Cloud Resource Manager API is on and the service account has the Browser role on them."
                : null
        };
    }

    // From the start of last month, as Google revises charges too. Days are in Pacific time, as they are in its console.
    async Task<SourceData> Spending(Access access, CancellationToken ct)
    {
        var table = access.Settings["BillingTable"];
        var today = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
        var since = new DateOnly(today.Year, today.Month, 1).AddMonths(-1);
        var answer = await api.Post($"https://bigquery.googleapis.com/bigquery/v2/projects/{table.Split('.')[0]}/queries",
            await key.Token(access, Scopes, ct), new
            {
                useLegacySql = false,
                timeoutMs = 25_000,
                maximumBytesBilled = "10000000000",
                query = $"""
                    SELECT CAST(DATE(usage_start_time, 'America/Los_Angeles') AS STRING), IFNULL(project.name, 'Not tied to a project'), currency,
                      SUM(cost) + SUM(IFNULL((SELECT SUM(credit.amount) FROM UNNEST(credits) AS credit), 0))
                    FROM `{table}`
                    WHERE usage_start_time >= TIMESTAMP('{since:yyyy-MM-dd}', 'America/Los_Angeles')
                    GROUP BY 1, 2, 3
                    """
            }, ct);
        if (!(bool)answer["jobComplete"])
        {
            throw new ProviderException(Problem.Temporary, "BigQuery took too long to answer.");
        }
        return new()
        {
            Costs = [.. (answer["rows"]?.AsArray() ?? []).Select(row => row["f"].AsArray().Select(cell => (string)cell["v"]).ToList())
                .Select(row => new Cost(DateOnly.Parse(row[0], CultureInfo.InvariantCulture), row[1],
                    decimal.Parse(row[3], NumberStyles.Float, CultureInfo.InvariantCulture), row[2]))],
            CostsSince = since
        };
    }

    [GeneratedRegex(@"^[a-z][a-z0-9-]+\.\w+\.[\w-]+$")]
    private static partial Regex TableId();
}
