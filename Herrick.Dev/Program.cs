using System.Windows.Forms;
using Herrick.Dev.Services;
using Velopack;

namespace Herrick.Dev;

static class Program
{
    /// <summary>Starts the dashboard and its tray icon. Launching it again opens the dashboard instead.</summary>
    [STAThread]
    static int Main(string[] args)
    {
        var isJustInstalled = false;
        // First, as Velopack requires: the installer runs the app to install, update and uninstall it. Uninstalling takes the
        // app out of Start with Windows. The settings and data stay.
        VelopackApp.Build()
            .OnFirstRun(_ => isJustInstalled = true)
            .OnBeforeUninstallFastCallback(_ => StartWithWindows.Forget())
            .Run();
        ApplicationConfiguration.Initialize();

        WebApplication app;
        try
        {
            app = Server.Build(args);
        }
        // dotnet ef stops the app here on purpose, once it has seen how it's put together.
        catch (Exception e) when (e is not HostAbortedException)
        {
            return Fail(e.Message);
        }

        var options = app.Services.GetRequiredService<AppOptions>();
        using var instance = new Mutex(true, $@"Local\Herrick.Dev.{options.Port}", out var isFirst);
        if (!isFirst)
        {
            Shell.Open(options.Url);
            return 0;
        }

        try
        {
            app.Start();
        }
        catch (IOException e)
        {
            return Fail($"{e.Message}\n\nTo use another port, change it in {app.Services.GetRequiredService<SettingsFile>().Path}.");
        }
        if (isJustInstalled)
        {
            Shell.Open(options.Url);
        }
        Application.Run(ActivatorUtilities.CreateInstance<Tray>(app.Services));
        // A page that's open connects again while the app closes, and could keep it for as long as this allows.
        app.StopAsync(TimeSpan.FromSeconds(3)).GetAwaiter().GetResult();
        return 0;
    }

    // Startup has no window to report to.
    static int Fail(string reason)
    {
        MessageBox.Show($"Herrick.Dev could not start.\n\n{reason}", "Herrick.Dev", MessageBoxButtons.OK, MessageBoxIcon.Error);
        return 1;
    }
}
