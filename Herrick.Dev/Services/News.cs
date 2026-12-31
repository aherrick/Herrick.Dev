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

    /// <summary>"2 things need attention, 1 new GitHub notification". Windows has no room to name several kinds of info.</summary>
    public static string Count(List<Alert> alerts)
    {
        var info = alerts.FindAll(alert => alert.IsInfo);
        var rest = alerts.Count - info.Count;
        List<string> counts = [];
        if (rest > 0)
        {
            counts.Add(rest == 1 ? "1 thing needs attention" : $"{rest} things need attention");
        }
        if (info.Count > 0)
        {
            var what = info.TrueForAll(alert => alert.Info == info[0].Info) ? info[0].Info : "notification";
            counts.Add(info.Count == 1 ? $"1 new {what}" : $"{info.Count} new {what}s");
        }
        return string.Join(", ", counts);
    }
}
