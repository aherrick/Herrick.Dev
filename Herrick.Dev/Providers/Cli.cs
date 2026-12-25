using System.Diagnostics;
using System.Text;

namespace Herrick.Dev.Providers;

/// <summary>A provider's own command-line tool, which keeps the user signed in.</summary>
/// <param name="Folder">Where its installer puts it.</param>
/// <param name="SignedOut">What its errors say when signing in would help.</param>
public sealed record Tool(string Name, string File, string Folder, params string[] SignedOut);

/// <summary>Runs those tools, so that this app needs no key and no sign-in of its own.</summary>
public class Cli(Network network)
{
    /// <summary>Gives a tool's answer to a command.</summary>
    public Task<string> Ask(Tool tool, string command, CancellationToken ct) => Run(tool, command, null, TimeSpan.FromMinutes(1), ct);

    /// <summary>Has a tool sign the user in, and waits until they're done in the browser.</summary>
    /// <param name="hear">Takes each line the tool writes meanwhile, or null when none of them matter.</param>
    public Task SignIn(Tool tool, string command, Action<string> hear, CancellationToken ct) =>
        Run(tool, command, hear, TimeSpan.FromMinutes(10), ct);

    async Task<string> Run(Tool tool, string command, Action<string> hear, TimeSpan limit, CancellationToken ct)
    {
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(ct);
        patience.CancelAfter(limit);
        try
        {
            var (hasWorked, output, error) = await Start(tool, command, hear, patience.Token);
            return hasWorked ? output : throw Failure(tool, error);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ProviderException(Problem.Temporary, $"The {tool.Name} took too long to answer.");
        }
    }

    ProviderException Failure(Tool tool, string error)
    {
        if (network.IsOffline)
        {
            return new(Problem.Offline, "This PC is offline.");
        }
        // Azure's comes after anything Python had to say, with advice on the lines below it. GitHub's is the last line.
        var message = error.Split("ERROR: ") is [_, .., var azure] ? azure.Split('\n')[0] : error.TrimEnd().Split('\n')[^1];
        return new(Array.Exists(tool.SignedOut, error.Contains) ? Problem.SignIn : Problem.Temporary, message.Trim());
    }

    protected virtual async Task<(bool HasWorked, string Output, string Error)> Start(Tool tool, string command, Action<string> hear,
        CancellationToken ct)
    {
        var path = Find(tool) ?? throw new ProviderException(Problem.Setup, $"The {tool.Name} isn't on this PC yet. Install it, then try again.");
        using var process = Process.Start(new ProcessStartInfo(path, command)
        {
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            KillOnParentExit = true,
            Environment =
            {
                ["AZURE_CORE_COLLECT_TELEMETRY"] = "false",
                ["GH_TELEMETRY"] = "false",
                // Signs in to Azure through the browser the user is in already. The Windows dialog could open behind it.
                ["AZURE_CORE_ENABLE_BROKER_ON_WINDOWS"] = command.StartsWith("login") ? "false" : null,
                // The GitHub CLI would prefer these to its own sign-in, but they're for other programs and may not see much.
                ["GH_TOKEN"] = null,
                ["GITHUB_TOKEN"] = null
            }
        });
        var (output, error) = (new StringBuilder(), new StringBuilder());
        try
        {
            await foreach (var line in process.ReadAllLinesAsync(ct))
            {
                (line.StandardError ? error : output).AppendLine(line.Content);
                hear?.Invoke(line.Content);
            }
            await process.WaitForExitAsync(ct);
            return (process.ExitCode == 0, $"{output}", $"{error}");
        }
        catch (OperationCanceledException)
        {
            // Azure's tool itself runs in a process below this one.
            process.Kill(entireProcessTree: true);
            throw;
        }
    }

    // Looks where its installer puts it as well, as a running app doesn't hear of changes to the PATH.
    static string Find(Tool tool) => Environment.ExpandEnvironmentVariables($"%PATH%;{tool.Folder}")
        .Split(';', StringSplitOptions.RemoveEmptyEntries)
        .Select(folder => Path.Combine(folder, tool.File))
        .FirstOrDefault(File.Exists);
}
