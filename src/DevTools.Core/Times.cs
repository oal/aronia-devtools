using System.Globalization;

namespace Aronia.DevTools.Core;

/// <summary>What the values of a date column are.</summary>
public enum TimeShape
{
    /// <summary>A moment, shown in this computer's time zone.</summary>
    Moment,
    /// <summary>A day of the calendar, the same everywhere.</summary>
    Day,
    /// <summary>A time of the day without a day, the same everywhere.</summary>
    Clock,
}

/// <summary>The one place that turns the ticks of a date column into text, and what a person types into ticks. Ticks of a moment are UTC.</summary>
public static class Times
{
    /// <summary>The time zone that moments are shown in. Only tests change it.</summary>
    public static TimeZoneInfo Zone { get; set; } = TimeZoneInfo.Local;

    public static string Text(long ticks, TimeShape shape = TimeShape.Moment, bool seconds = false, TimeZoneInfo? zone = null) => shape switch
    {
        TimeShape.Day => Of(ticks, shape, zone).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        TimeShape.Clock => Of(ticks, shape, zone).ToString(ticks % TimeSpan.TicksPerMinute == 0 ? "HH:mm" : "HH:mm:ss", CultureInfo.InvariantCulture),
        _ => Of(ticks, shape, zone).ToString(seconds ? "yyyy-MM-dd HH:mm:ss" : "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
    };

    /// <summary>The day that a value is on, or the time of the day when it has no day.</summary>
    public static string Rounded(long ticks, TimeShape shape, TimeZoneInfo? zone = null) =>
        Of(ticks, shape, zone).ToString(shape == TimeShape.Clock ? "HH:mm" : "yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>The ticks of what a person typed: a year, a month, a day, or a time, which is in this time zone unless it says another. Null when it is none.</summary>
    public static long? Read(string text, TimeShape shape, TimeZoneInfo? zone = null)
    {
        if (shape == TimeShape.Clock)
        {
            return TimeOnly.TryParse(text, CultureInfo.InvariantCulture, out var clock) ? OfClock(clock) : null;
        }
        var full = text.Length == 4 ? text + "-01-01" : text.Length == 7 ? text + "-01" : text;
        if (!DateTime.TryParse(full, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var date)) { return null; }
        // One that names a zone of its own.
        if (date.Kind != DateTimeKind.Unspecified) { return date.ToUniversalTime().Ticks; }
        if (shape == TimeShape.Day) { return date.Ticks; }
        zone ??= Zone;
        // Where the clocks go forward an hour is missing, and a day may begin after midnight.
        while (zone.IsInvalidTime(date)) { date = date.AddMinutes(15); }
        return Math.Max(0, date.Ticks - zone.GetUtcOffset(date).Ticks);
    }

    /// <summary>A time of the day as a column keeps it: a day late, since zero means no value there.</summary>
    public static long OfClock(TimeOnly time) => TimeSpan.TicksPerDay + time.Ticks;

    private static DateTime Of(long ticks, TimeShape shape, TimeZoneInfo? zone)
    {
        var time = new DateTime(ticks, DateTimeKind.Utc);
        return shape == TimeShape.Moment ? TimeZoneInfo.ConvertTimeFromUtc(time, zone ?? Zone) : time;
    }
}
