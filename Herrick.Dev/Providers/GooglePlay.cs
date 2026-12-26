using System.Text.Json.Nodes;
using Herrick.Dev.Data;

namespace Herrick.Dev.Providers;

/// <summary>What each app has live on Google Play, and what's in review.</summary>
public sealed class GooglePlay(Api api, GoogleKey key) : Provider
{
    const string Scopes = "https://www.googleapis.com/auth/androidpublisher https://www.googleapis.com/auth/playdeveloperreporting";

    // An app that isn't in production yet shows the widest test it's in.
    static readonly (string Track, string Name)[] Tests =
        [("beta", "open testing"), ("alpha", "closed testing"), ("internal", "internal testing")];

    public override string Id => "googleplay";

    public override string Name => "Google Play";

    public override string Shows => "Live versions, reviews and rollouts of your Android apps";

    public override Step[] Steps =>
    [
        GoogleKey.Create,
        GoogleKey.TurnOn("Google Play Android Developer API", "androidpublisher"),
        GoogleKey.TurnOn("Google Play Developer Reporting API", "playdeveloperreporting"),
        GoogleKey.Download,
        new("In Play Console, pick the developer account that has your apps, then Invite new users. Enter the address, and under Give account-wide permissions, choose View app information.",
            "Open Play Console", "https://play.google.com/console/developers/users-and-permissions")
    ];

    public override string Charges => "Free.";

    public override Field[] Fields => [GoogleKey.Field];

    public override Source[] Sources =>
    [
        new("releases", "releases", Section.Apps, TimeSpan.FromHours(1), "View app information in Play Console", Releases)
    ];

    public override string ManageUrl => "https://play.google.com/console";

    public override string Choices => "apps";

    // Google doesn't refuse an account that was never invited, or by a developer account without apps.
    public override string NoChoices => "This service account doesn't see any apps yet. They show up once it's invited in the developer account that has them.";

    public override string Address(Access access) => GoogleKey.Email(access);

    public override async Task<Account> Verify(Access access, CancellationToken ct) =>
        new(GoogleKey.Email(access), GoogleKey.Email(access), await Apps(access, ct));

    async Task<SourceData> Releases(Access access, CancellationToken ct)
    {
        var apps = (await Apps(access, ct)).Where(app => access.Tracks(app.Id));
        return new() { Apps = [.. await Task.WhenAll(apps.Select(app => Release(app, access, ct)))] };
    }

    async Task<List<Choice>> Apps(Access access, CancellationToken ct)
    {
        var apps = new List<Choice>();
        string next = null;
        do
        {
            var page = await api.Get($"https://playdeveloperreporting.googleapis.com/v1beta1/apps:search?pageSize=100&pageToken={next}",
                await key.Token(access, Scopes, ct), ct);
            apps.AddRange((page["apps"]?.AsArray() ?? []).Select(app => new Choice((string)app["packageName"], (string)app["displayName"])));
            next = (string)page["nextPageToken"];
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

    AppRelease Row(Choice app, string live, string next, ReleaseState state, string detail) =>
        new(app.Id, app.Name, Name, live, next, state, detail, ManageUrl);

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
}
