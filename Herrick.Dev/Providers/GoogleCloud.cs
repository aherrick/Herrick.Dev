using System.Globalization;
using System.Text.RegularExpressions;
using Herrick.Dev.Data;

namespace Herrick.Dev.Providers;

/// <summary>
/// Google Cloud projects, and what they cost. Google has no API for costs: it exports them to a BigQuery table, so
/// spending needs that export.
/// </summary>
public sealed partial class GoogleCloud(Api api, GoogleKey key, TimeProvider time) : Provider
{
    const string Scopes = "https://www.googleapis.com/auth/cloud-platform.read-only";

    public override string Id => "googlecloud";

    public override string Name => "Google Cloud";

    public override string Shows => "Month-to-date spending and your projects";

    public override Step[] Steps =>
    [
        GoogleKey.Create,
        GoogleKey.TurnOn("Cloud Resource Manager API", "cloudresourcemanager"),
        GoogleKey.Download,
        new("Give the address the Browser role on each project to show.", "Open IAM", "https://console.cloud.google.com/iam-admin/iam"),
        new("For spending, turn on the Standard usage cost export to BigQuery. Google starts filling the table within a day.",
            "Open Billing export", "https://console.cloud.google.com/billing/export"),
        new("Then give the address BigQuery Data Viewer on that table and BigQuery Job User on its project.")
    ];

    public override string Charges =>
        "Listing projects is free. Spending runs one small BigQuery query a day, limited to 10 GB. BigQuery's first 1 TB each month is free.";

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
        new("projects", "projects", Section.Resources, TimeSpan.FromHours(1), "the Browser role on each project", Projects),
        new(Source.Spending, "spending", Section.Spending, TimeSpan.FromDays(1),
            "BigQuery Data Viewer on the billing table and BigQuery Job User on its project", Spending) { Setting = "BillingTable" }
    ];

    public override string ManageUrl => "https://console.cloud.google.com/billing";

    public override string Address(Access access) => GoogleKey.Email(access);

    public override async Task<Account> Verify(Access access, CancellationToken ct)
    {
        // BigQuery shows the ID as project:dataset.table in places.
        var table = access.Settings["BillingTable"] = access.Settings.GetValueOrDefault("BillingTable", "").Trim().Replace(':', '.');
        if (table.Length > 0 && !TableId().IsMatch(table))
        {
            throw new ProviderException(Problem.Setup, "The billing table's ID has three parts: project.dataset.table.");
        }
        await key.Token(access, Scopes, ct);
        return new(GoogleKey.Email(access), GoogleKey.Email(access), []);
    }

    async Task<SourceData> Projects(Access access, CancellationToken ct)
    {
        var projects = new List<Resource>();
        string next = null;
        do
        {
            var page = await api.Get($"https://cloudresourcemanager.googleapis.com/v3/projects:search?pageSize=100&pageToken={next}",
                await key.Token(access, Scopes, ct), ct);
            projects.AddRange((page["projects"]?.AsArray() ?? [])
                .Where(project => (string)project["state"] == "ACTIVE")
                .Select(project => new Resource((string)project["displayName"], "Project", (string)project["projectId"], null,
                    $"https://console.cloud.google.com/home/dashboard?project={(string)project["projectId"]}")));
            next = (string)page["nextPageToken"];
        }
        while (!string.IsNullOrEmpty(next));
        return new() { Resources = [.. projects.OrderBy(project => project.Name)] };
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
