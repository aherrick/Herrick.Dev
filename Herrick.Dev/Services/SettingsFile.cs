using System.Security.Cryptography;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Herrick.Dev.Providers;

namespace Herrick.Dev.Services;

/// <summary>
/// appsettings.json: the keys and IDs the user gives for each provider, as plain text. What's filled in there is what's
/// connected, whether it was typed in an editor or in the app. A provider the user signs in to has no part in it.
/// </summary>
public sealed class SettingsFile
{
    const int DefaultPort = 7342;

    static readonly JsonSerializerOptions Json = new()
    {
        // As forgiving as .NET is with its own settings files.
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        // A name that's there twice is a mistake to point out, not a reason to pick one.
        AllowDuplicateProperties = false,
        WriteIndented = true,
        // Keys are full of "+", which would come out as "\u002B".
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    readonly Lock gate = new();
    Dictionary<string, Dictionary<string, string>> sections;

    public SettingsFile(string path)
    {
        Path = path;
        var root = File.Exists(path) ? Load() : [];
        sections = Sections(root);
        Port = root["Port"] is { } port ? int.Parse(port.ToString()) : DefaultPort;
    }

    public string Path { get; }

    /// <summary>The dashboard's port, as it was when the app started.</summary>
    public int Port { get; }

    /// <summary>What's wrong with the file as the user left it, or null.</summary>
    public string Problem { get; private set; }

    /// <summary>Leaves a blank file to fill in, unless there's one already.</summary>
    public void Create(IEnumerable<Provider> providers)
    {
        if (File.Exists(Path))
        {
            return;
        }
        var root = new JsonObject { ["Port"] = Port };
        foreach (var provider in providers.Where(provider => !provider.SignsIn))
        {
            Fill(root, provider, new());
        }
        Save(root);
    }

    /// <summary>Takes in what the user changed. While there's a mistake in it, what it said before still counts.</summary>
    public void Refresh()
    {
        lock (gate)
        {
            try
            {
                (sections, Problem) = (Sections(Load()), null);
            }
            catch (ProviderException e)
            {
                Problem = e.Message;
            }
        }
    }

    /// <summary>What's filled in for a provider, by the name of the field.</summary>
    public Dictionary<string, string> Read(Provider provider)
    {
        var section = sections.GetValueOrDefault(NameOf(provider), []);
        return provider.Fields.Where(field => section.GetValueOrDefault(field.Key) is { Length: > 0 })
            .ToDictionary(field => field.Key, field => section[field.Key]);
    }

    /// <summary>Stands for exactly these values, to notice a change without keeping a key anywhere else.</summary>
    public static string Mark(Dictionary<string, string> values) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(values)));

    /// <summary>Saves what was entered in the app. Whatever isn't given is left blank.</summary>
    public void Write(Provider provider, Access access)
    {
        if (provider.SignsIn)
        {
            return;
        }
        lock (gate)
        {
            // From the file as it is now, so that nothing the user just typed in there gets lost.
            var root = Load();
            Fill(root, provider, access);
            Save(root);
            (sections, Problem) = (Sections(root), null);
        }
    }

    JsonObject Load()
    {
        try
        {
            var root = JsonSerializer.Deserialize<JsonObject>(File.ReadAllText(Path), Json) ?? throw new JsonException();
            JoinGoogle(root);
            return root;
        }
        // Twice the same name, in different capitals, is an ArgumentException.
        catch (Exception e) when (e is JsonException or ArgumentException)
        {
            var place = e is JsonException { LineNumber: { } line } ? $"near line {line + 1} of" : "in";
            throw new ProviderException(Providers.Problem.Setup, $"There's a mistake {place} {Path}.");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new ProviderException(Providers.Problem.Setup, $"The settings can't be read. {e.Message}");
        }
    }

    // Google Play and Google Cloud had a part of their own each, with the same kind of key, before they became one.
    static void JoinGoogle(JsonObject root)
    {
        var (play, cloud) = (root["GooglePlay"] as JsonObject, root["GoogleCloud"] as JsonObject);
        if (root["Google"] is not null || (play ?? cloud) is null)
        {
            return;
        }
        JsonNode[] keys = [play?["ServiceAccountKey"], cloud?["ServiceAccountKey"]];
        root.Remove("GooglePlay");
        root.Remove("GoogleCloud");
        root["Google"] = new JsonObject(root.Options)
        {
            ["ServiceAccountKey"] = Array.Find(keys, key => Text(key).Length > 0)?.DeepClone() ?? "",
            ["BillingDataset"] = cloud?["BillingTable"]?.DeepClone() ?? ""
        };
    }

    void Save(JsonObject root)
    {
        // Written beside the old file, then swapped in, so a crash halfway can't lose both.
        var draft = System.IO.Path.ChangeExtension(Path, ".new.json");
        try
        {
            File.WriteAllText(draft, root.ToJsonString(Json) + Environment.NewLine);
            File.Move(draft, Path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new ProviderException(Providers.Problem.Setup, $"The settings can't be saved. {e.Message}");
        }
    }

    static void Fill(JsonObject root, Provider provider, Access access)
    {
        if (root[NameOf(provider)] is not JsonObject section)
        {
            root[NameOf(provider)] = section = [with(root.Options)];
        }
        foreach (var field in provider.Fields)
        {
            var value = access.Settings.GetValueOrDefault(field.Key) ?? access.Secrets.GetValueOrDefault(field.Key, "");
            section[field.Key] = field.IsList ? new JsonArray([.. access.Lines(field.Key).Select(line => JsonValue.Create(line))])
                : field.File == ".json" && value.Length > 0 ? JsonNode.Parse(value)
                : value;
        }
    }

    static Dictionary<string, Dictionary<string, string>> Sections(JsonObject root) => root
        .Where(section => section.Value is JsonObject)
        .ToDictionary(section => section.Key, section => section.Value.AsObject()
            .ToDictionary(value => value.Key, value => Text(value.Value), StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);

    // A list becomes lines. Google's keys are JSON themselves, so one can be pasted in as it is.
    static string Text(JsonNode node) => node switch
    {
        null => "",
        JsonArray list => string.Join('\n', list.Select(Text)),
        JsonObject json => json.ToJsonString(),
        _ => node.ToString().Trim()
    };

    static string NameOf(Provider provider) => provider.Name.Replace(" ", "");
}
