namespace Herrick.Dev.Services;

/// <summary>Remembers what the user was notified about, also after a restart, so that nothing is told twice.</summary>
public sealed class News(AppOptions options)
{
    readonly string path = Path.Combine(options.Folder, "notified.txt");

    /// <summary>Picks out what's new since the last time. What went away and came back is new again.</summary>
    public List<Alert> Take(Dashboard dashboard)
    {
        string[] told = File.Exists(path) ? File.ReadAllLines(path) : [];
        // The app itself keeps trying the ones with a retry, so the user has nothing to do yet.
        List<Alert> current = [.. dashboard.Alerts.Where(alert => alert.Retry is null), .. dashboard.Info];
        string[] keys = [.. current.Select(alert => alert.Key)];
        if (!keys.SequenceEqual(told))
        {
            File.WriteAllLines(path, keys);
        }
        return current.FindAll(alert => !told.Contains(alert.Key));
    }

    /// <summary>"2 things need attention, 1 new GitHub notification", which is where all info is from so far.</summary>
    public static string Count(List<Alert> alerts)
    {
        var info = alerts.Count(alert => alert.IsInfo);
        var rest = alerts.Count - info;
        List<string> counts = [];
        if (rest > 0)
        {
            counts.Add(rest == 1 ? "1 thing needs attention" : $"{rest} things need attention");
        }
        if (info > 0)
        {
            counts.Add(info == 1 ? "1 new GitHub notification" : $"{info} new GitHub notifications");
        }
        return string.Join(", ", counts);
    }
}
