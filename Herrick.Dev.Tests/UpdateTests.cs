using Herrick.Dev.Services;
using Velopack;
using Velopack.Locators;

namespace Herrick.Dev.Tests;

/// <summary>When a new version installs by itself. The one that's running is 1.0.2.</summary>
public sealed class UpdateTests : IAsyncDisposable
{
    readonly TestApp app = new();

    public ValueTask DisposeAsync() => app.DisposeAsync();

    [Fact]
    public async Task ItWaitsUntilTheUserHasLeftTheDashboard()
    {
        var releases = new FakeReleases { Newest = "1.0.3" };
        var updates = new Updates(app.Get<Presence>(), releases);
        Assert.Equal("1.0.3", $"{(await updates.GetReady()).Version}");
        await using (var home = await OpenHome.In(app))
        {
            await home.Turn(isHere: true);
            app.Time.Now += TimeSpan.FromHours(8);
            Assert.Null(await updates.GetReady());
            // It's there by the time they leave.
            Assert.Equal("1.0.3", releases.Downloaded);

            // They only went to get a key, and come back with it.
            await home.Turn(isHere: false);
            app.Time.Now += TimeSpan.FromMinutes(9);
            Assert.Null(await updates.GetReady());
            await home.Turn(isHere: true);
            app.Time.Now += TimeSpan.FromMinutes(1);
            Assert.Null(await updates.GetReady());

            await home.Turn(isHere: false);
            app.Time.Now += TimeSpan.FromMinutes(10);
            Assert.NotNull(await updates.GetReady());
            await home.Turn(isHere: true);
        }
        // Closing the page is leaving it, too.
        Assert.Null(await updates.GetReady());
        app.Time.Now += TimeSpan.FromMinutes(10);
        Assert.NotNull(await updates.GetReady());
    }

    [Fact]
    public async Task OneThatCouldNotBeInstalledIsNotTriedAgain()
    {
        // The installer started the old version again, and left the new one where it was.
        var releases = new FakeReleases(waiting: "1.0.3") { Newest = "1.0.3" };
        var updates = new Updates(app.Get<Presence>(), releases);
        Assert.Null(await updates.GetReady());
        // The one after it may do better.
        releases.Newest = "1.0.4";
        Assert.Equal("1.0.4", $"{(await updates.GetReady()).Version}");
    }

    [Fact]
    public async Task TheNewestVersionStaysAsItIs()
    {
        var releases = new FakeReleases();
        Assert.Null(await new Updates(app.Get<Presence>(), releases).GetReady());
        Assert.Null(releases.Downloaded);
        // A copy run from a build has nothing to update.
        Assert.Null(await app.Get<Updates>().GetReady());
    }

    /// <param name="waiting">The version that was downloaded before the app started. It's the one that's running after an update.</param>
    sealed class FakeReleases(string waiting = "1.0.2") : UpdateManager("https://releases.example", null,
        new TestVelopackLocator("Herrick.Dev.Desktop", "1.0.2", "", null, null, null, localPackage: Release(waiting)))
    {
        /// <summary>The newest version, or null when that's the one that's running.</summary>
        public string Newest { get; set; }

        public string Downloaded { get; private set; }

        static VelopackAsset Release(string version) => new() { Version = SemanticVersion.Parse(version) };

        public override Task<UpdateInfo> CheckForUpdatesAsync() => Task.FromResult(Newest is null ? null : new UpdateInfo(Release(Newest), false));

        public override Task DownloadUpdatesAsync(UpdateInfo updates, Action<int> progress = null, CancellationToken cancelToken = default)
        {
            Downloaded = $"{updates.TargetFullRelease.Version}";
            return Task.CompletedTask;
        }
    }
}
