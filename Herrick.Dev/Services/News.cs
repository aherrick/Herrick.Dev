namespace Herrick.Dev.Services;

/// <summary>Remembers what the user was notified about, also after a restart, so that nothing is told twice.</summary>
public sealed class News(AppOptions options)
{
    readonly string path = Path.Combine(options.Folder, "notified.txt");

    /// <summary>Picks out what's new since the last time. What went away and came back is new again.</summary>
    public List<Alert> Take(List<Alert> alerts)
    {
        string[] told = File.Exists(path) ? File.ReadAllLines(path) : [];
        // The app itself keeps trying the ones with a retry, so the user has nothing to do yet.
        var current = alerts.FindAll(alert => alert.Retry is null);
        string[] keys = [.. current.Select(alert => alert.Key)];
        if (!keys.SequenceEqual(told))
        {
            File.WriteAllLines(path, keys);
        }
        return current.FindAll(alert => !told.Contains(alert.Key));
    }
}
