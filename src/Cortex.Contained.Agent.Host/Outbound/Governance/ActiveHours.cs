namespace Cortex.Contained.Agent.Host.Outbound.Governance;

/// <summary>
/// The owner's active window in the owner's zone. Windows may cross midnight (start after end). Local wall times are
/// converted to instants DST-safely: a time inside a spring-forward gap moves to the first valid local time, an
/// ambiguous autumn time takes its first occurrence.
/// </summary>
public static class ActiveHours
{
    private const int MaxGapSteps = 16;

    /// <summary>True when <paramref name="now"/> is inside [<paramref name="start"/>, <paramref name="end"/>) in <paramref name="zone"/>.</summary>
    public static bool IsActive(DateTimeOffset now, TimeZoneInfo zone, TimeOnly start, TimeOnly end)
    {
        ArgumentNullException.ThrowIfNull(zone);
        if (start == end)
        {
            throw new ArgumentException("The active window needs a start different from its end.", nameof(end));
        }

        var local = TimeOnly.FromTimeSpan(TimeZoneInfo.ConvertTime(now, zone).TimeOfDay);
        return start < end ? local >= start && local < end : local >= start || local < end;
    }

    /// <summary><paramref name="now"/> when active, otherwise the next instant the window opens.</summary>
    public static DateTimeOffset NextStart(DateTimeOffset now, TimeZoneInfo zone, TimeOnly start, TimeOnly end)
    {
        if (IsActive(now, zone, start, end))
        {
            return now;
        }

        var today = LocalDate(now, zone);
        var candidate = ToInstant(today, start, zone);
        return candidate > now ? candidate : ToInstant(today.AddDays(1), start, zone);
    }

    /// <summary>The next full owner-local hour, moved to the next window start when it falls outside the window.</summary>
    public static DateTimeOffset NextFullHourWithin(DateTimeOffset now, TimeZoneInfo zone, TimeOnly start, TimeOnly end)
    {
        ArgumentNullException.ThrowIfNull(zone);
        var local = TimeZoneInfo.ConvertTime(now, zone);
        var nextHour = new DateTimeOffset(local.Year, local.Month, local.Day, local.Hour, 0, 0, local.Offset).AddHours(1);
        return NextStart(nextHour, zone, start, end);
    }

    /// <summary>Owner-local midnight that starts the day of <paramref name="now"/>.</summary>
    public static DateTimeOffset DayStart(DateTimeOffset now, TimeZoneInfo zone) => ToInstant(LocalDate(now, zone), TimeOnly.MinValue, zone);

    /// <summary><paramref name="start"/> on the owner-local day after <paramref name="now"/>.</summary>
    public static DateTimeOffset NextDayStart(DateTimeOffset now, TimeZoneInfo zone, TimeOnly start) => ToInstant(LocalDate(now, zone).AddDays(1), start, zone);

    /// <summary>The instant of local <paramref name="date"/> + <paramref name="time"/> in <paramref name="zone"/>.</summary>
    public static DateTimeOffset ToInstant(DateOnly date, TimeOnly time, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        var local = date.ToDateTime(time, DateTimeKind.Unspecified);
        for (var step = 0; step < MaxGapSteps && zone.IsInvalidTime(local); step++)
        {
            local = local.AddMinutes(15);
        }

        if (zone.IsAmbiguousTime(local))
        {
            // The larger offset is the earlier instant: the first occurrence of the repeated hour.
            return new DateTimeOffset(local, zone.GetAmbiguousTimeOffsets(local).Max());
        }

        return new DateTimeOffset(local, zone.GetUtcOffset(local));
    }

    private static DateOnly LocalDate(DateTimeOffset instant, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, zone).DateTime);
    }
}
