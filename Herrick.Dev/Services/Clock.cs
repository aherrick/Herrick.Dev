using Herrick.Dev.Data;

namespace Herrick.Dev.Services;

/// <summary>Days in this PC's time zone, and times worded the way people say them.</summary>
public sealed class Clock(TimeProvider time)
{
    public DateOnly Today => DayOf(time.GetUtcNow());

    public DateOnly MonthStart => Today.AddDays(1 - Today.Day);

    public DateOnly LastMonthStart => MonthStart.AddMonths(-1);

    /// <summary>The first day the dashboard shows charges for.</summary>
    public DateOnly HistoryStart => MonthStart.AddMonths(-Cost.PastMonths);

    public DateOnly DayOf(DateTimeOffset at) => DateOnly.FromDateTime(Local(at));

    /// <summary>When a day begins here, in UTC, which is how times are stored.</summary>
    public DateTimeOffset StartOf(DateOnly day)
    {
        var midnight = day.ToDateTime(TimeOnly.MinValue);
        return new DateTimeOffset(midnight, time.LocalTimeZone.GetUtcOffset(midnight)).ToUniversalTime();
    }

    /// <summary>"9:15 AM" today, "yesterday, 9:15 AM", and otherwise the date.</summary>
    public string When(DateTimeOffset at) => (Today.DayNumber - DayOf(at).DayNumber) switch
    {
        0 => $"{Local(at):t}",
        1 => $"yesterday, {Local(at):t}",
        _ => Date(DayOf(at))
    };

    /// <summary>The same with only "yesterday", for where there's little room.</summary>
    public string Briefly(DateTimeOffset at) => DayOf(at) == Today.AddDays(-1) ? "yesterday" : When(at);

    /// <summary>"9:15 AM", with the date unless that's today, for something still to come.</summary>
    public string Soon(DateTimeOffset at) => DayOf(at) > Today ? $"{Date(DayOf(at))}, {Local(at):t}" : $"{Local(at):t}";

    public string Date(DateOnly day) => day.Year == Today.Year ? $"{day:MMM d}" : $"{day:MMM d, yyyy}";

    /// <summary>"today", "in 12 days" or "3 days ago".</summary>
    public string Until(DateOnly day) => (day.DayNumber - Today.DayNumber) switch
    {
        0 => "today",
        1 => "tomorrow",
        -1 => "yesterday",
        > 0 and var days => $"in {days:N0} days",
        var days => $"{-days:N0} days ago"
    };

    /// <summary>"about 6 months", for how long something lasts.</summary>
    public static string Roughly(int days) => days switch
    {
        < 1 => "less than a day",
        1 => "about a day",
        < 14 => $"about {days} days",
        < 60 => $"about {days / 7} weeks",
        < 730 => $"about {days / 30} months",
        _ => "over two years"
    };

    DateTime Local(DateTimeOffset at) => TimeZoneInfo.ConvertTime(at, time.LocalTimeZone).DateTime;
}
