using Velopack;
using Velopack.Locators;
using Velopack.Sources;

namespace Herrick.Dev.Services;

/// <summary>
/// Updates an installed copy from the GitHub releases, by itself or when the user asks. A copy run from a build isn't
/// installed, so it never updates.
/// </summary>
public sealed class Updates
{
    /// <summary>The project on GitHub, where the releases are.</summary>
    public const string Repository = "https://github.com/aherrick/Herrick.Dev";

    readonly Presence presence;
    readonly UpdateManager manager;
    readonly VelopackAsset stuck;

    /// <param name="manager">Only the tests give one, as they run the app without Velopack.</param>
    public Updates(Presence presence, UpdateManager manager = null)
    {
        this.presence = presence;
        // Reads only the newest release, through GitHub's latest-release link. Velopack's GitHub source reads each of the 10
        // newest releases, one after another, at about 3 seconds apiece.
        this.manager = manager ?? (VelopackLocator.IsCurrentSet ? new(new SimpleWebSource($"{Repository}/releases/latest/download/")) : null);
        // Velopack installs what was downloaded before the app starts, so a version that still waits by now couldn't be installed.
        stuck = Installed?.UpdatePendingRestart;
    }

    /// <summary>What updates an installed copy. Null for a copy run from a build.</summary>
    public UpdateManager Installed => manager is { IsInstalled: true } ? manager : null;

    /// <summary>The version running, such as 1.0.2, when installed.</summary>
    public string Version => Installed?.CurrentVersion.ToString();

    /// <summary>The app with its version. A copy run from a build has none.</summary>
    public string Name => Version is { } running ? $"Herrick.Dev v{running}" : "Herrick.Dev (build)";

    /// <summary>
    /// Downloads a newer version if there is one, and returns it once it can be installed without asking. That restarts the
    /// app, so not while the user is at the dashboard. Nor again after it failed, as that would go on forever: such a version
    /// waits for the user to ask, or for the next time the app starts.
    /// </summary>
    public async Task<VelopackAsset> GetReady()
    {
        if (Installed is not { } installed || await installed.CheckForUpdatesAsync() is not { TargetFullRelease: var newest } found)
        {
            return null;
        }
        await installed.DownloadUpdatesAsync(found);
        return presence.IsHere || newest.Version == stuck?.Version ? null : newest;
    }
}
