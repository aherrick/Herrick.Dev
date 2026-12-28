using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Herrick.Dev.Providers;

/// <summary>Why a source couldn't be read, sorted by what can be done about it.</summary>
public enum Problem
{
    None,
    /// <summary>The credential expired or was rejected. Nothing more is sent until the user replaces it.</summary>
    SignIn,
    /// <summary>The credential works, but isn't allowed to read this.</summary>
    Permission,
    /// <summary>The sign-in works, but was never given this. The user can allow it by signing in once more.</summary>
    Consent,
    /// <summary>An outage, a timeout or a rate limit. It's retried.</summary>
    Temporary,
    /// <summary>This PC has no internet connection. It's retried too, but it isn't the provider's fault.</summary>
    Offline,
    /// <summary>The provider refused the request itself, such as for a billing table that isn't there.</summary>
    Setup
}

public sealed class ProviderException(Problem problem, string message) : Exception(message)
{
    public Problem Problem => problem;

    /// <summary>The provider's own name for the error, such as "invalid_grant".</summary>
    public string Code { get; init; }

    public HttpStatusCode? Status { get; init; }

    /// <summary>How long the provider asked to be left alone.</summary>
    public TimeSpan? RetryAfter { get; init; }
}

/// <summary>Sends every request to a provider, and turns whatever goes wrong into a <see cref="ProviderException"/>.</summary>
public sealed class Api(HttpMessageHandler handler, Network network, TimeProvider time)
{
    readonly HttpClient http = new(handler)
    {
        Timeout = TimeSpan.FromSeconds(30),
        DefaultRequestHeaders = { UserAgent = { new ProductInfoHeaderValue("Herrick.Dev", "1.0") } }
    };

    public Task<JsonNode> Get(string url, string token, CancellationToken ct) =>
        Send(Request(HttpMethod.Get, url, token), ct);

    public Task<JsonNode> Post(string url, string token, object body, CancellationToken ct)
    {
        var request = Request(HttpMethod.Post, url, token);
        request.Content = JsonContent.Create(body);
        return Send(request, ct);
    }

    public async Task<JsonNode> Send(HttpRequestMessage request, CancellationToken ct)
    {
        using var response = await Respond(request, ct);
        return JsonNode.Parse(await response.Content.ReadAsStringAsync(ct));
    }

    /// <summary>A file that anyone can get, such as a picture.</summary>
    public async Task<byte[]> Download(string url, CancellationToken ct)
    {
        using var response = await Respond(Request(HttpMethod.Get, url, null), ct);
        return await response.Content.ReadAsByteArrayAsync(ct);
    }

    async Task<HttpResponseMessage> Respond(HttpRequestMessage request, CancellationToken ct)
    {
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, ct);
        }
        catch (HttpRequestException)
        {
            throw network.IsOffline
                ? new ProviderException(Problem.Offline, "This PC is offline.")
                : new ProviderException(Problem.Temporary, $"{request.RequestUri.Host} can't be reached.");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ProviderException(Problem.Temporary, $"{request.RequestUri.Host} took too long to answer.");
        }

        if (response.IsSuccessStatusCode)
        {
            return response;
        }
        using (response)
        {
            throw await Failure(request.RequestUri.Host, response, ct);
        }
    }

    public static HttpRequestMessage Request(HttpMethod method, string url, string token) => new(method, url)
    {
        Headers = { Authorization = token is null ? null : new AuthenticationHeaderValue("Bearer", token) }
    };

    async Task<ProviderException> Failure(string host, HttpResponseMessage response, CancellationToken ct)
    {
        var (code, message) = Describe(await response.Content.ReadAsStringAsync(ct));
        var wait = RetryAfter(response);
        var problem = response.StatusCode switch
        {
            HttpStatusCode.Unauthorized => Problem.SignIn,
            // GitHub answers 403 when its rate limit runs out, too.
            HttpStatusCode.Forbidden => wait is null ? Problem.Permission : Problem.Temporary,
            HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests => Problem.Temporary,
            >= HttpStatusCode.InternalServerError => Problem.Temporary,
            _ => Problem.Setup
        };
        return new(problem, message ?? $"{host} answered {(int)response.StatusCode} {response.ReasonPhrase}.")
        {
            Code = code,
            Status = response.StatusCode,
            RetryAfter = wait
        };
    }

    // The longest wait any header asks for. Azure has several of its own, such as
    // x-ms-ratelimit-microsoft.costmanagement-entity-retry-after, and GitHub gives the time its limit resets.
    TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        var waits = response.Headers
            .Where(header => header.Key.EndsWith("retry-after", StringComparison.OrdinalIgnoreCase))
            .SelectMany(header => header.Value)
            .Select(value => int.TryParse(value, CultureInfo.InvariantCulture, out var seconds)
                ? TimeSpan.FromSeconds(seconds)
                : DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, out var date) ? date - time.GetUtcNow() : TimeSpan.Zero)
            .ToList();
        if (Header(response, "x-ratelimit-remaining") == "0"
            && long.TryParse(Header(response, "x-ratelimit-reset"), CultureInfo.InvariantCulture, out var reset))
        {
            waits.Add(DateTimeOffset.FromUnixTimeSeconds(reset) - time.GetUtcNow());
        }
        return waits.Count == 0 ? null : waits.Max();
    }

    static string Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? values.First() : null;

    // Every provider words its errors differently: Azure and Google nest them under error, Apple lists them under errors,
    // sign-in services put them in error_description, and the rest have a message or a detail.
    static (string Code, string Message) Describe(string body)
    {
        JsonNode json;
        try
        {
            json = JsonNode.Parse(body);
        }
        catch (JsonException)
        {
            return default;
        }
        if (json is not JsonObject root)
        {
            return default;
        }

        var error = root["errors"] is JsonArray { Count: > 0 } errors ? errors[0] as JsonObject : root["error"] as JsonObject;
        error ??= root;
        // Google's status covers several reasons, and has the one that applies among the details.
        var reason = (error["details"] as JsonArray)?.OfType<JsonObject>().Select(detail => detail["reason"]).FirstOrDefault(why => why is not null);
        var code = reason ?? error["code"] ?? root["error"];
        var message = error["message"] ?? error["detail"] ?? error["error_description"] ?? error["title"];
        // Microsoft adds trace IDs and a time on further lines.
        return (code is JsonValue ? code.ToString() : null, message?.ToString().Split('\n')[0].Trim());
    }
}
