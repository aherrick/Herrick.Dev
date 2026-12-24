using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using Herrick.Dev.Providers;

namespace Herrick.Dev.Services;

/// <summary>A trip to Microsoft's sign-in page and back.</summary>
/// <param name="ConnectionId">The connection to repair, or null to add one.</param>
/// <param name="Verifier">Proves that whoever returns with the code is who left for it (PKCE).</param>
public sealed record SignIn(Access Access, int? ConnectionId, string Verifier, DateTimeOffset StartedAt)
{
    public bool IsFinished { get; set; }

    public string Error { get; set; }
}

/// <summary>
/// The sign-ins under way. They're held in memory only, so one that's never finished leaves nothing behind.
/// </summary>
public sealed class SignIns(Azure azure, TimeProvider time)
{
    static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);

    readonly ConcurrentDictionary<string, SignIn> pending = [];

    /// <summary>The address of the page to send the user to.</summary>
    public string Start(Dictionary<string, string> settings, int? connectionId)
    {
        foreach (var (old, _) in pending.Where(entry => time.GetUtcNow() - entry.Value.StartedAt > Lifetime))
        {
            pending.TryRemove(old, out _);
        }
        var (id, verifier) = (Random(), Random());
        pending[id] = new(new() { Settings = settings }, connectionId, verifier, time.GetUtcNow());
        return azure.SignInUrl(settings, id, verifier);
    }

    /// <summary>Handles the user's return, and gives the address of the page to carry on from.</summary>
    public async Task<string> Finish(string id, string code, string error, CancellationToken ct)
    {
        // An ID nobody here started, or one that was used already, could come from any web page.
        if (Find(id) is not { IsFinished: false } signIn)
        {
            return "/connections/add/azure";
        }
        signIn.IsFinished = true;
        if (code is null)
        {
            signIn.Error = error ?? "Microsoft didn't complete the sign-in.";
        }
        else
        {
            try
            {
                await azure.FinishSignIn(signIn.Access, code, signIn.Verifier, ct);
            }
            catch (ProviderException e)
            {
                signIn.Error = e.Message;
            }
        }
        return signIn.ConnectionId is { } connection ? $"/connections/{connection}/reconnect?signin={id}" : $"/connections/add/azure?signin={id}";
    }

    public SignIn Find(string id) => id is null ? null : pending.GetValueOrDefault(id);

    public void Forget(string id)
    {
        if (id is not null)
        {
            pending.TryRemove(id, out _);
        }
    }

    static string Random() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
}
