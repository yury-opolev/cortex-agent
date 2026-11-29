using System.Globalization;

namespace Cortex.Contained.Agent.Host.Agent.Context;

/// <summary>Owner-local times and compact ages for the state snapshot (invariant English).</summary>
public static class StateTime
{
    /// <summary><c>HH:mm</c> on the owner's current day, else <c>ddd HH:mm</c>.</summary>
    public static string Clock(DateTimeOffset instant, DateTimeOffset now, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        var local = TimeZoneInfo.ConvertTime(instant, zone);
        var today = TimeZoneInfo.ConvertTime(now, zone);
        return local.Date == today.Date
            ? local.ToString("HH:mm", CultureInfo.InvariantCulture)
            : local.ToString("ddd HH:mm", CultureInfo.InvariantCulture);
    }

    /// <summary><c>42m</c>, <c>2h10m</c>, <c>3h</c>, <c>1d2h</c>, <c>2d</c> (absolute value, truncated).</summary>
    public static string Span(TimeSpan span)
    {
        var d = span.Duration();
        if (d.TotalHours < 1)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{(int)d.TotalMinutes}m");
        }

        if (d.TotalDays < 1)
        {
            return d.Minutes == 0
                ? string.Create(CultureInfo.InvariantCulture, $"{(int)d.TotalHours}h")
                : string.Create(CultureInfo.InvariantCulture, $"{(int)d.TotalHours}h{d.Minutes}m");
        }

        return d.Hours == 0
            ? string.Create(CultureInfo.InvariantCulture, $"{(int)d.TotalDays}d")
            : string.Create(CultureInfo.InvariantCulture, $"{(int)d.TotalDays}d{d.Hours}h");
    }

    /// <summary><c>2h10m ago</c> for the past, <c>in 3h</c> for the future.</summary>
    public static string Relative(DateTimeOffset instant, DateTimeOffset now) =>
        instant <= now ? Span(now - instant) + " ago" : "in " + Span(instant - now);
}
