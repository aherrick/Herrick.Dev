using System.Diagnostics;
using System.Text.Json.Nodes;

namespace Herrick.Dev.Providers;

/// <summary>
/// The Azure CLI, Microsoft's command-line tool for Azure. It keeps the user signed in, so this app needs no sign-in of its
/// own.
/// </summary>
public class AzureCli(Network network)
{
    /// <summary>Who's signed in, and the directory they're working in.</summary>
    public Task<JsonNode> Account(CancellationToken ct) => Run("account show", TimeSpan.FromMinutes(1), ct);

    /// <summary>A short-lived token to read Azure with.</summary>
    public async Task<string> Token(string tenant, CancellationToken ct) =>
        (string)(await Run($"account get-access-token --tenant {tenant}", TimeSpan.FromMinutes(1), ct))["accessToken"];

    /// <summary>Opens Microsoft's sign-in page in the browser, and waits until the user is done there.</summary>
    /// <param name="tenant">The directory to sign in to, or null for any.</param>
    public Task SignIn(string tenant, CancellationToken ct) =>
        Run(tenant is null ? "login" : $"login --tenant {tenant}", TimeSpan.FromMinutes(10), ct);

    async Task<JsonNode> Run(string command, TimeSpan limit, CancellationToken ct)
    {
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(ct);
        patience.CancelAfter(limit);
        try
        {
            var (hasWorked, output, error) = await Start($"{command} --output json --only-show-errors", patience.Token);
            return hasWorked ? JsonNode.Parse(output) : throw Failure(error);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ProviderException(Problem.Temporary, "The Azure CLI took too long to answer.");
        }
    }

    ProviderException Failure(string error)
    {
        if (network.IsOffline)
        {
            return new(Problem.Offline, "This PC is offline.");
        }
        // Whenever signing in would help, its advice is to run that command.
        return new(error.Contains("az login") ? Problem.SignIn : Problem.Temporary, error.Split("ERROR: ")[^1].Split('\n')[0].Trim());
    }

    protected virtual async Task<(bool HasWorked, string Output, string Error)> Start(string arguments, CancellationToken ct)
    {
        var path = Find() ?? throw new ProviderException(Problem.Setup, "The Azure CLI isn't on this PC yet. Install it, then try again.");
        using var process = Process.Start(new ProcessStartInfo(path, arguments)
        {
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            KillOnParentExit = true,
            Environment =
            {
                ["AZURE_CORE_COLLECT_TELEMETRY"] = "false",
                // Signs in through the browser the user is in already. The Windows dialog could open behind it.
                ["AZURE_CORE_ENABLE_BROKER_ON_WINDOWS"] = arguments.StartsWith("login") ? "false" : null
            }
        });
        try
        {
            var (output, error) = await process.ReadAllTextAsync(ct);
            await process.WaitForExitAsync(ct);
            return (process.ExitCode == 0, output, error);
        }
        catch (OperationCanceledException)
        {
            // The tool itself runs in a process below this one.
            process.Kill(entireProcessTree: true);
            throw;
        }
    }

    // Looks where its installer puts it as well, as a running app doesn't hear of changes to the PATH.
    static string Find() => Environment.ExpandEnvironmentVariables(@"%PATH%;%ProgramFiles%\Microsoft SDKs\Azure\CLI2\wbin")
        .Split(';', StringSplitOptions.RemoveEmptyEntries)
        .Select(folder => Path.Combine(folder, "az.cmd"))
        .FirstOrDefault(File.Exists);
}
