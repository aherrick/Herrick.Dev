using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Windows.Forms;
using Herrick.Dev.Services;
using Microsoft.Win32;

namespace Herrick.Dev;

/// <summary>
/// The tray icon. Click it for the dashboard; right-click for the version, the settings, to start with Windows, update or
/// exit. It also notifies the user when something new needs attention.
/// </summary>
sealed class Tray : ApplicationContext
{
    readonly Updates updates;
    readonly DashboardService dashboards;
    readonly News news;
    readonly SynchronizationContext ui;
    readonly NotifyIcon icon;
    readonly string name;

    public Tray(AppOptions options, SettingsFile settings, Updates updates, DashboardService dashboards, News news)
    {
        (this.updates, this.dashboards, this.news) = (updates, dashboards, news);
        var menu = new ContextMenuStrip();
        // Creating the first control installs the UI thread's context. A download's progress is posted to it.
        ui = SynchronizationContext.Current;
        // The version running, which opens the project on GitHub. A copy run from a build has none.
        name = updates.Version is { } running ? $"Herrick.Dev v{running}" : "Herrick.Dev (build)";
        menu.Items.Add(name, null, (_, _) => Shell.Open(Updates.Repository));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Open dashboard", null, (_, _) => Shell.Open(options.Url));
        menu.Items.Add("Open settings", null, (_, _) => Shell.Open(settings.Path));
        menu.Items.Add("Open data folder", null, (_, _) => Shell.Open(options.Folder));
        menu.Items.Add(new ToolStripSeparator());
        var startup = new ToolStripMenuItem("Start with Windows") { Checked = StartWithWindows.IsOn };
        startup.Click += (_, _) => Toggle(startup);
        menu.Items.Add(startup);
        menu.Items.Add(new ToolStripSeparator());
        var update = new ToolStripMenuItem("Check for updates");
        update.Click += async (_, _) => await Update(update);
        menu.Items.Add(update);
        menu.Items.Add("Exit", null, (_, _) => ExitThread());
        icon = new NotifyIcon { Icon = AppIcon(), Text = name, ContextMenuStrip = menu, Visible = true };
        icon.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left)
            {
                Shell.Open(options.Url);
            }
        };
        icon.BalloonTipClicked += (_, _) => Shell.Open(options.Url);
        // By the clock rather than after a sync, as things also expire without one. What several accounts have to say is
        // then in one notification too, as Windows shows only the last of several.
        var timer = new System.Windows.Forms.Timer { Interval = 30_000, Enabled = true };
        timer.Tick += (_, _) => Summarize();
        Summarize();
    }

    // The icon's tip has the version, then how much needs attention. What's new also gets a notification.
    async void Summarize()
    {
        var alerts = (await dashboards.Load()).Alerts;
        icon.Text = alerts.Count == 0 ? name : $"{name}\n{Count(alerts)}";
        var fresh = news.Take(alerts);
        if (fresh.Count > 0)
        {
            icon.ShowBalloonTip(5000, Count(fresh), string.Join('\n', fresh.Select(alert => alert.Title)), ToolTipIcon.None);
        }
    }

    static string Count(List<Alert> alerts) => alerts.Count == 1 ? "1 thing needs attention" : $"{alerts.Count} things need attention";

    // Looks for a new version. A notification says when this one is up to date; a new one is offered in a dialog, then
    // downloaded and installed. Installing exits for the installer, which starts the new version.
    async Task Update(ToolStripMenuItem update)
    {
        if (updates.Installed is not { } manager)
        {
            Notify("Only an installed copy updates itself. This one runs from a build.");
            return;
        }
        update.Enabled = false;
        try
        {
            update.Text = "Checking for updates…";
            if (await manager.CheckForUpdatesAsync() is not { } found)
            {
                Notify($"Herrick.Dev {updates.Version} is up to date.");
                return;
            }
            var version = found.TargetFullRelease.Version;
            if (!AskToUpdate($"{version}"))
            {
                return;
            }
            Notify($"Downloading {version}. Herrick.Dev restarts when it's done.");
            await manager.DownloadUpdatesAsync(found, percent => ui.Post(_ => update.Text = $"Downloading… {percent}%", null));
            // Installs once this app exits, then starts the new version. Exit straight after: the installer waits only a
            // minute.
            manager.WaitExitThenApplyUpdates(found.TargetFullRelease, silent: true, restart: true);
            ExitThread();
        }
        // Whatever went wrong, the version that's running still works.
        catch (Exception e)
        {
            Notify($"Herrick.Dev could not update: {e.Message}", ToolTipIcon.Warning);
        }
        finally
        {
            update.Text = "Check for updates";
            update.Enabled = true;
        }
    }

    // The Windows dialog that offers a new version: Yes downloads and installs it.
    bool AskToUpdate(string available) => TaskDialog.ShowDialog(new TaskDialogPage
    {
        Caption = "Herrick.Dev",
        Heading = $"Herrick.Dev {available} is available",
        Text = $"You have {updates.Version}. Download and install it now? Herrick.Dev restarts to finish.",
        Icon = TaskDialogIcon.Information,
        Buttons = { TaskDialogButton.Yes, TaskDialogButton.Cancel }
    }) == TaskDialogButton.Yes;

    void Toggle(ToolStripMenuItem startup)
    {
        try
        {
            StartWithWindows.Set(!startup.Checked);
            startup.Checked = StartWithWindows.IsOn;
        }
        catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            Notify($"Start with Windows was not changed: {e.Message}", ToolTipIcon.Error);
        }
    }

    void Notify(string message, ToolTipIcon kind = ToolTipIcon.Info) => icon.ShowBalloonTip(5000, "Herrick.Dev", message, kind);

    protected override void ExitThreadCore()
    {
        icon.Visible = false;
        icon.Dispose();
        base.ExitThreadCore();
    }

    // The exe's own icon, at the size the taskbar shows icons, which grows with the display's scale.
    static Icon AppIcon()
    {
        using var stream = typeof(Tray).Assembly.GetManifestResourceStream("icon.ico");
        return new Icon(stream, SystemInformation.SmallIconSize);
    }
}

/// <summary>
/// Whether Windows starts the app when the user signs in: a value under their own Run key that names this exe, which needs
/// no administrator. After the exe moves, turn it off and on again.
/// </summary>
static class StartWithWindows
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string Name = "Herrick.Dev";

    static string Command => $"\"{Environment.ProcessPath}\"";

    public static bool IsOn
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return string.Equals(key?.GetValue(Name) as string, Command, StringComparison.OrdinalIgnoreCase);
        }
    }

    public static void Set(bool on)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (on)
        {
            key.SetValue(Name, Command);
        }
        else
        {
            key.DeleteValue(Name, throwOnMissingValue: false);
        }
    }

    /// <summary>Turns it off for this exe, and leaves another copy's alone.</summary>
    public static void Forget()
    {
        if (IsOn)
        {
            Set(false);
        }
    }
}

/// <summary>Opens a page, file or folder the way Explorer would.</summary>
static class Shell
{
    public static void Open(string target)
    {
        try
        {
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true })?.Dispose();
        }
        catch (Win32Exception e)
        {
            MessageBox.Show($"Cannot open {target}.\n\n{e.Message}", "Herrick.Dev", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }
}
