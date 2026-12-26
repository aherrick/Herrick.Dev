using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Herrick.Dev.Providers;

/// <summary>A Google service account's key, which Google Play and Google Cloud both take.</summary>
public sealed class GoogleKey(Api api, TimeProvider time)
{
    // Always Google's own address. The one in the key file could name any server.
    const string TokenUrl = "https://oauth2.googleapis.com/token";

    const string Console = "https://console.cloud.google.com";

    public static Step Create { get; } = new("Create a service account in Google Cloud, in any project. Any name will do, and you can skip the optional parts.",
        "Create a service account", $"{Console}/iam-admin/serviceaccounts/create");

    public static Step Download { get; } = new("Open the service account, then Keys, Add key, Create new key and JSON. Google downloads a file. Choose it below, and you get the address for the next step.",
        "Open service accounts", $"{Console}/iam-admin/serviceaccounts");

    public static Step TurnOn(string api, string id) => new($"In the same project, turn on the {api}.", "Open it", $"{Console}/apis/library/{id}.googleapis.com");

    public static Field Field { get; } = new("ServiceAccountKey", "Service account key", "What's in the JSON file Google downloads when you create the key.")
    {
        IsSecret = true,
        File = ".json"
    };

    public static string Email(Access access) => (string)Parse(access)["client_email"];

    /// <summary>A token for this sync that can do no more than the scopes allow.</summary>
    public async Task<string> Token(Access access, string scopes, CancellationToken ct)
    {
        if (access.Token is null)
        {
            var file = Parse(access);
            using var key = RSA.Create();
            key.ImportFromPem((string)file["private_key"]);
            var now = time.GetUtcNow();
            var assertion = Jwt.Create(new { alg = "RS256", typ = "JWT" }, new
            {
                iss = (string)file["client_email"],
                scope = scopes,
                aud = TokenUrl,
                iat = now.ToUnixTimeSeconds(),
                exp = now.AddMinutes(30).ToUnixTimeSeconds()
            }, content => key.SignData(content, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
            access.Token = await Exchange(assertion, ct);
        }
        return access.Token;
    }

    async Task<string> Exchange(string assertion, CancellationToken ct)
    {
        try
        {
            var answer = await api.Send(new(HttpMethod.Post, TokenUrl)
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["grant_type"] = "urn:ietf:params:oauth:grant-type:jwt-bearer",
                    ["assertion"] = assertion
                })
            }, ct);
            return (string)answer["access_token"];
        }
        // What Google says once the key or its service account is deleted.
        catch (ProviderException e) when (e.Code == "invalid_grant")
        {
            throw new ProviderException(Problem.SignIn, e.Message) { Code = e.Code };
        }
    }

    static JsonObject Parse(Access access)
    {
        try
        {
            if (JsonNode.Parse(access.Secrets["ServiceAccountKey"]) is JsonObject file && (string)file["type"] == "service_account")
            {
                return file;
            }
        }
        catch (JsonException)
        {
            // Handled below, along with JSON that's something else.
        }
        throw new ProviderException(Problem.Setup, "The key isn't what's in a Google service account's JSON file.");
    }
}
