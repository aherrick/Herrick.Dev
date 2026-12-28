using Velopack;
using Velopack.Locators;
using Velopack.Sources;

namespace Herrick.Dev.Services;

/// <summary>
/// Updates an installed copy from the GitHub releases, only when the user asks. A copy run from a build isn't installed, so
/// it never updates.
/// </summary>
public sealed class Updates
{
    /// <summary>The project on GitHub, where the releases are.</summary>
    public const string Repository = "https://github.com/aherrick/Herrick.Dev";

    // Reads only the newest release, through GitHub's latest-release link. Velopack's GitHub source reads each of the 10
    // newest releases, one after another, at about 3 seconds apiece. The tests run the app without Velopack.
    readonly UpdateManager manager = VelopackLocator.IsCurrentSet ? new(new SimpleWebSource($"{Repository}/releases/latest/download/")) : null;

    /// <summary>What updates an installed copy. Null for a copy run from a build.</summary>
    public UpdateManager Installed => manager is { IsInstalled: true } ? manager : null;

    /// <summary>The version running, such as 1.0.2, when installed.</summary>
    public string Version => Installed?.CurrentVersion.ToString();

    /// <summary>The app with its version. A copy run from a build has none.</summary>
    public string Name => Version is { } running ? $"Herrick.Dev v{running}" : "Herrick.Dev (build)";
}
