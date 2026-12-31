using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Herrick.Dev.Data;

namespace Herrick.Dev.Providers;

/// <summary>App Store versions and customer reviews, signing certificates and provisioning profiles, from App Store Connect.</summary>
public sealed class Apple(Api api, Logos logos, TimeProvider time) : Provider
{
    public override string Id => "apple";

    public override string Name => "Apple";

    public override string Shows => "App Store versions and their review status, customer reviews, signing certificates and provisioning profiles";

    public override Step[] Steps =>
    [
        new("In App Store Connect, open Users and Access, then Integrations, and choose Team Keys. An individual key can't read certificates or profiles.",
            "Open App Store Connect", "https://appstoreconnect.apple.com/access/integrations/api"),
        new("Generate a key with the Developer role. If Apple refuses it certificates and profiles, generate one with a higher role."),
        new("Download its .p8 file, which Apple offers only once, and copy the Key ID and Issuer ID. Herrick.Dev never needs your .p12 signing identity.")
    ];

    public override string Charges => "Free with your Apple Developer membership.";

    public override Field[] Fields =>
    [
        new("IssuerId", "Issuer ID"),
        new("KeyId", "Key ID"),
        new("PrivateKey", "Private key", "What's in the AuthKey .p8 file, from BEGIN to END.") { IsSecret = true, File = ".p8" }
    ];

    public override Source[] Sources =>
    [
        new("releases", "releases", Section.Apps, TimeSpan.FromHours(1), "a team key with the Developer role", Releases),
        new("reviews", "customer reviews", Section.Info, TimeSpan.FromHours(1), "a team key with the Developer role", Reviews),
        new("signing", "certificates and profiles", Section.Renewals, TimeSpan.FromDays(1),
            "a team key that can read Certificates, Identifiers & Profiles", Signing)
    ];

    public override string ManageUrl => "https://appstoreconnect.apple.com";

    public override string Choices => "apps";

    public override async Task<Account> Verify(Access access, CancellationToken ct)
    {
        var apps = await Apps(access, ct);
        return new(access.Settings["IssuerId"], $"Team {access.Settings["IssuerId"][..8]}", apps);
    }

    async Task<List<Choice>> Apps(Access access, CancellationToken ct) =>
        [.. (await Get("/v1/apps?fields[apps]=name,bundleId&limit=200", access, ct))["data"].AsArray()
            .Select(app => new Choice((string)app["id"], (string)app["attributes"]["name"]))];

    async Task<List<Choice>> Tracked(Access access, CancellationToken ct) => [.. (await Apps(access, ct)).Where(app => access.Tracks(app.Id))];

    static string PageOf(Choice app) => $"https://appstoreconnect.apple.com/apps/{app.Id}/distribution";

    async Task<SourceData> Releases(Access access, CancellationToken ct)
    {
        var releases = await Task.WhenAll((await Tracked(access, ct)).Select(app => Releases(app, access, ct)));
        return new() { Apps = [.. releases.SelectMany(rows => rows).OrderBy(app => app.Name)] };
    }

    // One row for each platform the app is on, as each has versions of its own, and Apple reviews them one by one.
    async Task<List<AppRelease>> Releases(Choice app, Access access, CancellationToken ct)
    {
        var answer = await Get($"/v1/apps/{app.Id}/appStoreVersions?include=appStoreVersionPhasedRelease&limit=50", access, ct);
        var (icon, logo) = await Icon(app.Id, access, ct);
        var platforms = answer["data"].AsArray().GroupBy(version => (string)version["attributes"]["platform"]).ToList();
        if (platforms.Count == 0)
        {
            return [new(app.Id, app.Name, "App Store", null, null, ReleaseState.None, null, PageOf(app), icon, logo)];
        }
        return [.. platforms.Select(versions => Release(app, versions, answer["included"]?.AsArray() ?? []) with { Icon = icon, Logo = logo })];
    }

    async Task<SourceData> Reviews(Access access, CancellationToken ct)
    {
        var reviews = await Task.WhenAll((await Tracked(access, ct)).Select(app => Reviews(app, access, ct)));
        return new() { Reviews = [.. reviews.SelectMany(list => list)] };
    }

    // The latest ones without a reply. Whoever only gave stars isn't among them.
    async Task<List<Review>> Reviews(Choice app, Access access, CancellationToken ct)
    {
        var answer = await Get($"/v1/apps/{app.Id}/customerReviews?exists[publishedResponse]=false&sort=-createdDate&limit=50", access, ct);
        return [.. answer["data"].AsArray().Select(review =>
        {
            var about = review["attributes"];
            return new Review((string)review["id"], app.Name, (int)about["rating"], (string)about["title"], (string)about["body"],
                (string)about["reviewerNickname"], (DateTimeOffset)about["createdDate"], $"{PageOf(app)}/activity/ios/ratingsResponses");
        })];
    }

    // The one in the newest build, as the App Store only has those of apps that are live. Apple gives an address to fill in
    // the size and format in.
    async Task<(string Icon, string Logo)> Icon(string app, Access access, CancellationToken ct)
    {
        var builds = await Get($"/v1/builds?filter[app]={app}&sort=-uploadedDate&limit=1&fields[builds]=iconAssetToken", access, ct);
        if (builds["data"].AsArray() is not [{ } build] || (string)build["attributes"]["iconAssetToken"]?["templateUrl"] is not { } address)
        {
            return default;
        }
        // Apple never makes one larger than it is, so this gives all there is to cut the logo out of.
        return (At(64), await logos.Of(At(512), ct));

        string At(int size) => address.Replace("{w}x{h}", $"{size}x{size}").Replace("{f}", "png");
    }

    static AppRelease Release(Choice app, IGrouping<string, JsonNode> versions, JsonArray included)
    {
        var newest = versions.OrderByDescending(version => (DateTimeOffset?)version["attributes"]["createdDate"]).ToList();
        var live = newest.Find(version => State(version) is ReleaseState.Live or ReleaseState.Removed);
        // Replaced versions have no state here, and one older than the live version was abandoned.
        var next = newest.TakeWhile(version => version != live).FirstOrDefault(version => State(version) != ReleaseState.None);
        var (state, detail) = next is null ? Rollout(live, included) : (State(next), null);
        return new(app.Id, app.Name, Store(versions.Key), Version(live), Version(next), state, detail, PageOf(app))
        {
            // One that was removed from sale has no page anymore.
            Listing = live is not null && State(live) == ReleaseState.Live ? $"https://apps.apple.com/app/id{app.Id}" : null
        };
    }

    static string Version(JsonNode version) => (string)version?["attributes"]["versionString"];

    static ReleaseState State(JsonNode version) =>
        // Being taken off sale only shows in the older of Apple's two state fields.
        (string)version["attributes"]["appStoreState"] is "REMOVED_FROM_SALE" or "DEVELOPER_REMOVED_FROM_SALE"
            ? ReleaseState.Removed
            : (string)version["attributes"]["appVersionState"] switch
            {
                "READY_FOR_DISTRIBUTION" => ReleaseState.Live,
                "WAITING_FOR_REVIEW" => ReleaseState.WaitingForReview,
                "IN_REVIEW" => ReleaseState.InReview,
                "REJECTED" or "METADATA_REJECTED" or "INVALID_BINARY" => ReleaseState.Rejected,
                "PENDING_DEVELOPER_RELEASE" => ReleaseState.Approved,
                "ACCEPTED" or "PENDING_APPLE_RELEASE" or "PROCESSING_FOR_DISTRIBUTION" => ReleaseState.Processing,
                "REPLACED_WITH_NEW_VERSION" => ReleaseState.None,
                _ => ReleaseState.Draft
            };

    // A phased release reaches everyone over seven days. The live version is the one that's rolling out.
    static (ReleaseState, string) Rollout(JsonNode live, JsonArray included)
    {
        if (live is null)
        {
            return (ReleaseState.None, null);
        }
        var phase = (string)live["relationships"]?["appStoreVersionPhasedRelease"]?["data"]?["id"];
        var rollout = included.FirstOrDefault(item => (string)item["id"] == phase)?["attributes"];
        return (string)rollout?["phasedReleaseState"] switch
        {
            "ACTIVE" => (ReleaseState.RollingOut, $"day {(int?)rollout["currentDayNumber"] ?? 1} of 7"),
            "PAUSED" => (ReleaseState.RollingOut, "paused"),
            _ => (State(live), null)
        };
    }

    static string Store(string platform) => platform switch
    {
        "MAC_OS" => "Mac App Store",
        "TV_OS" => "tvOS App Store",
        "VISION_OS" => "visionOS App Store",
        _ => "iOS App Store"
    };

    async Task<SourceData> Signing(Access access, CancellationToken ct)
    {
        const string Certificates = "https://developer.apple.com/account/resources/certificates/list";
        const string Profiles = "https://developer.apple.com/account/resources/profiles/list";
        var certificates = await Get("/v1/certificates?fields[certificates]=displayName,certificateType,expirationDate&limit=200", access, ct);
        var profiles = await Get("/v1/profiles?fields[profiles]=name,expirationDate&limit=200", access, ct);
        return new()
        {
            Renewals =
            [
                .. certificates["data"].AsArray().Select(item => item["attributes"]).Select(certificate => new Renewal(
                    $"{(string)certificate["displayName"]} ({Words((string)certificate["certificateType"])})", RenewalKind.Certificate,
                    (DateTimeOffset)certificate["expirationDate"], Certificates)),
                .. profiles["data"].AsArray().Select(item => item["attributes"]).Select(profile => new Renewal(
                    (string)profile["name"], RenewalKind.Profile, (DateTimeOffset)profile["expirationDate"], Profiles))
            ]
        };
    }

    // IOS_DISTRIBUTION becomes "iOS distribution".
    static string Words(string type) => type.Replace('_', ' ').ToLowerInvariant().Replace("ios", "iOS").Replace("id ", "ID ");

    async Task<JsonNode> Get(string path, Access access, CancellationToken ct)
    {
        access.Token ??= Token(access);
        try
        {
            return await api.Get("https://api.appstoreconnect.apple.com" + path, access.Token, ct);
        }
        // Apple updates its agreements a few times a year, and refuses every request until someone accepts them.
        catch (ProviderException e) when (e.Code?.Contains("AGREEMENT") == true)
        {
            throw new ProviderException(Problem.Setup, "Apple is waiting for you to accept an updated agreement at developer.apple.com/account.");
        }
    }

    string Token(Access access)
    {
        using var key = ECDsa.Create();
        try
        {
            key.ImportFromPem(access.Secrets["PrivateKey"]);
        }
        catch (Exception e) when (e is ArgumentException or CryptographicException)
        {
            throw new ProviderException(Problem.Setup, "The private key isn't what's in an App Store Connect .p8 file, from BEGIN to END.");
        }
        var now = time.GetUtcNow();
        return Jwt.Create(new { alg = "ES256", kid = access.Settings["KeyId"], typ = "JWT" }, new
        {
            iss = access.Settings["IssuerId"],
            iat = now.ToUnixTimeSeconds(),
            exp = now.AddMinutes(15).ToUnixTimeSeconds(),
            aud = "appstoreconnect-v1"
        }, content => key.SignData(content, HashAlgorithmName.SHA256));
    }
}
