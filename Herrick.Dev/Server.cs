using Herrick.Dev.Components;
using Herrick.Dev.Data;
using Herrick.Dev.Providers;
using Herrick.Dev.Services;
using Microsoft.EntityFrameworkCore;

namespace Herrick.Dev;

/// <summary>Where the app listens and keeps its files.</summary>
public sealed record AppOptions(int Port, string Folder)
{
    public string Url => $"http://localhost:{Port}";
}

/// <summary>The dashboard and its background sync, in one local app that only answers this PC.</summary>
public static class Server
{
    /// <param name="configure">Replaces services, which is how the tests stand in for the providers.</param>
    public static WebApplication Build(string[] args, Action<IServiceCollection> configure = null)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,
            ApplicationName = typeof(Server).Assembly.GetName().Name,
            ContentRootPath = AppContext.BaseDirectory
        });
        // Finds the CSS and scripts when the app runs from a build instead of a published copy.
        builder.WebHost.UseStaticWebAssets();

        // Everything is kept here, the settings too, as an update replaces the folder the app itself is in.
        var folder = Directory.CreateDirectory(builder.Configuration["DataFolder"] ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Herrick.Dev")).FullName;
        var settings = new SettingsFile(Path.Combine(folder, "appsettings.json"));
        var options = new AppOptions(builder.Configuration.GetValue("Port", settings.Port), folder);
        builder.Logging.ClearProviders().AddProvider(new FileLog(Path.Combine(folder, "logs")));

        // Listens on this PC only, whatever --urls or ASPNETCORE_URLS says.
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.ListenLocalhost(options.Port));
        // Requests must name this PC, which stops a web page reaching the app through DNS rebinding.
        builder.Configuration["AllowedHosts"] = "localhost;127.0.0.1;[::1]";

        var services = builder.Services;
        services.AddSingleton(options);
        services.AddSingleton(settings);
        services.AddSingleton(TimeProvider.System);
        services.AddDbContextFactory<AppDb>(db => db.UseSqlite($"Data Source={Path.Combine(folder, "herrick-dev.db")}"));

        services.AddSingleton<HttpMessageHandler>(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });
        services.AddSingleton<Network>();
        services.AddSingleton<Api>();
        services.AddSingleton<Logos>();
        services.AddSingleton<GoogleKey>();
        services.AddSingleton<Cli>();
        // The order they're offered in.
        services.AddSingleton<Provider, Azure>();
        services.AddSingleton<Provider, GitHub>();
        services.AddSingleton<Provider, Apple>();
        services.AddSingleton<Provider, Google>();
        services.AddSingleton<Provider, X>();
        services.AddSingleton<Provider, BrightData>();
        services.AddSingleton<Provider, Websites>();

        services.AddSingleton<Clock>();
        services.AddSingleton(Clones.OnThisPc());
        services.AddSingleton<ConnectionService>();
        services.AddSingleton<DashboardService>();
        services.AddSingleton<News>();
        services.AddSingleton<SyncService>();
        services.AddSingleton<Worker>();
        services.AddHostedService(provider => provider.GetRequiredService<Worker>());
        services.AddSingleton<Presence>();
        services.AddSingleton<Updates>();
        services.AddRazorComponents().AddInteractiveServerComponents();
        configure?.Invoke(services);

        var app = builder.Build();
        settings.Create(app.Services.GetServices<Provider>());
        using (var db = app.Services.GetRequiredService<IDbContextFactory<AppDb>>().CreateDbContext())
        {
            db.Database.Migrate();
        }

        // Pages open in the browser can send requests here too. Only the dashboard's own may.
        app.Use((context, next) =>
        {
            var origin = context.Request.Headers.Origin.ToString();
            if (origin.Length == 0 || origin == $"{context.Request.Scheme}://{context.Request.Host}")
            {
                return next(context);
            }
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        });
        app.UseExceptionHandler("/error", createScopeForErrors: true);
        app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
        app.MapStaticAssets();
        app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
        return app;
    }
}
