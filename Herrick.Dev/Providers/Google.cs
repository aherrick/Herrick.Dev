using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Herrick.Dev.Data;

namespace Herrick.Dev.Providers;

/// <summary>
/// What Android apps have live on Google Play and in review, and what Google Cloud projects cost. One service account can
/// see both, and nobody has to set up more than they use. Google has no API for costs: it exports them to BigQuery, so
/// spending needs that export.
/// </summary>
public sealed partial class Google(Api api, GoogleKey key, Logos logos, TimeProvider time) : Provider
{
    const string Console = "https://console.cloud.google.com";
    const string PlayConsole = "https://play.google.com/console";
    const string ForApps = "Only for Android apps";
    const string ForCloud = "Only for Google Cloud spending";
    const string Scopes = "https://www.googleapis.com/auth/androidpublisher https://www.googleapis.com/auth/playdeveloperreporting "
        + "https://www.googleapis.com/auth/cloud-platform.read-only";

    // An app that isn't in production yet shows the widest test it's in.
    static readonly (string Track, string Name)[] Tests =
        [("beta", "open testing"), ("alpha", "closed testing"), ("internal", "internal testing")];

    // The address of each app's icon, and when that was last looked up.
    readonly ConcurrentDictionary<string, (string Icon, DateTimeOffset At)> icons = [];

    public override string Id => "google";

    public override string Name => "Google";

    public override string Shows => "Your Android apps on Google Play, and what your Google Cloud projects cost this month";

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
        new("Open Billing. Without an active billing account, Google can't charge you anything, so there's nothing to set up.", "Open Billing", $"{Console}/billing", ForCloud),
        new("Under Billing export, turn on the export of the standard usage cost to BigQuery. Pick a project that uses that billing account, and create a dataset in it in the US or EU multi-region, so that last month's charges come along.",
            "Open Billing export", $"{Console}/billing/export", ForCloud),
        new("In that project, give the address the roles BigQuery Data Viewer and BigQuery Job User.", "Open IAM", $"{Console}/iam-admin/iam", ForCloud),
        new("Enter the project and the dataset below. The first charges can take a day to show up.", Part: ForCloud)
    ];

    public override string Charges =>
        "Free, apart from spending. That runs one small BigQuery query a day, limited to 10 GB, and BigQuery's first 1 TB each month is free.";

    public override Field[] Fields =>
    [
        GoogleKey.Field,
        new("BillingDataset", "Billing export dataset", "For Google Cloud spending. The project and the dataset, such as my-project.billing.")
        {
            IsOptional = true
        }
    ];

    public override Source[] Sources =>
    [
        new("releases", "releases", Section.Apps, TimeSpan.FromHours(1), "View app information in Play Console", Releases),
        new(Source.Spending, "spending", Section.Spending, TimeSpan.FromDays(1),
            "BigQuery Data Viewer and BigQuery Job User on the project with the billing export", Spending) { Setting = "BillingDataset" }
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
        // BigQuery writes project:dataset in places, and the ID of the table inside starts with the same two.
        var dataset = access.Settings["BillingDataset"] =
            string.Join('.', access.Settings.GetValueOrDefault("BillingDataset", "").Trim().Replace(':', '.').Split('.').Take(2));
        if (dataset.Length > 0 && !DatasetId().IsMatch(dataset))
        {
            throw new ProviderException(Problem.Setup, "The billing export's dataset has two parts: project.dataset.");
        }
        return new(GoogleKey.Email(access), GoogleKey.Email(access), await Apps(access, ct));
    }

    async Task<SourceData> Releases(Access access, CancellationToken ct)
    {
        var apps = await Apps(access, ct);
        return new()
        {
            Apps = [.. await Task.WhenAll(apps.Where(app => access.Tracks(app.Id)).Select(async app => await WithIcon(await Release(app, access, ct), ct)))],
            Note = apps.Count == 0 ? "No apps yet" : null
        };
    }

    async Task<List<Choice>> Apps(Access access, CancellationToken ct)
    {
        var apps = new List<Choice>();
        string next = null;
        do
        {
            try
            {
                var page = await api.Get($"https://playdeveloperreporting.googleapis.com/v1beta1/apps:search?pageSize=100&pageToken={next}",
                    await key.Token(access, Scopes, ct), ct);
                apps.AddRange((page["apps"]?.AsArray() ?? []).Select(app => new Choice((string)app["packageName"], (string)app["displayName"])));
                next = (string)page["nextPageToken"];
            }
            // Whoever has no apps leaves it off.
            catch (ProviderException e) when (e.Code == "SERVICE_DISABLED")
            {
                return [];
            }
        }
        while (!string.IsNullOrEmpty(next));
        return apps;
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
        new(app.Id, app.Name, "Google Play", live, next, state, detail, PlayConsole) { Listing = live is null ? null : Listing(app.Id) };

    static string Listing(string app) => $"https://play.google.com/store/apps/details?id={app}";

    // An app that isn't live has no page in the store yet.
    async Task<AppRelease> WithIcon(AppRelease app, CancellationToken ct) => app.Live is not null && await Icon(app.Id, ct) is { } icon
        ? app with { Icon = $"{icon}=s64", Logo = await logos.Of($"{icon}=s512", ct) }
        : app;

    // Google's API only gives it to whoever opens a draft of the store listing, which would be more than reading. So it's the
    // one on the app's page in the store. That page is large, so it's read once a day.
    async Task<string> Icon(string app, CancellationToken ct)
    {
        var (icon, at) = icons.GetValueOrDefault(app);
        if (time.GetUtcNow() - at < TimeSpan.FromDays(1))
        {
            return icon;
        }
        try
        {
            var found = StoreIcon().Match(Encoding.UTF8.GetString(await api.Download(Listing(app), ct)));
            icon = found.Success ? found.Groups[1].Value : icon;
            icons[app] = (icon, time.GetUtcNow());
        }
        // The releases matter more, and it's tried again along with the next ones.
        catch (ProviderException)
        {
        }
        return icon;
    }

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

    // The past months each time, as Google revises charges too. Days are in Pacific time, as they are in its console.
    async Task<SourceData> Spending(Access access, CancellationToken ct)
    {
        var dataset = access.Settings["BillingDataset"];
        var today = DateOnly.FromDateTime(time.GetUtcNow().UtcDateTime);
        var since = new DateOnly(today.Year, today.Month, 1).AddMonths(-Cost.PastMonths);
        JsonNode answer;
        try
        {
            answer = await api.Post($"https://bigquery.googleapis.com/bigquery/v2/projects/{dataset.Split('.')[0]}/queries",
                await key.Token(access, Scopes, ct), new
                {
                    useLegacySql = false,
                    timeoutMs = 25_000,
                    maximumBytesBilled = "10000000000",
                    // Google makes one table for each billing account, and adds that one's ID to the name.
                    query = $"""
                        SELECT CAST(DATE(usage_start_time, 'America/Los_Angeles') AS STRING), IFNULL(project.name, 'Not tied to a project'), currency,
                          SUM(cost) + SUM(IFNULL((SELECT SUM(credit.amount) FROM UNNEST(credits) AS credit), 0))
                        FROM `{dataset}.gcp_billing_export_v1_*`
                        WHERE usage_start_time >= TIMESTAMP('{since:yyyy-MM-dd}', 'America/Los_Angeles')
                        GROUP BY 1, 2, 3
                        """
                }, ct);
        }
        // What BigQuery says until Google has made the first one.
        catch (ProviderException e) when (e.Message.Contains("does not match any table"))
        {
            return new() { CostsSince = since, Note = "No charges yet. Google can take a day to begin the export." };
        }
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

    // Its size follows after an equals sign.
    [GeneratedRegex("""<meta property="og:image" content="(https://play-lh\.googleusercontent\.com/[^"=]+)""")]
    private static partial Regex StoreIcon();

    [GeneratedRegex(@"^[a-z][a-z0-9-]+\.\w+$")]
    private static partial Regex DatasetId();
}
