using Cortex.Contained.Agent.Host.Memory;
using Cortex.Contained.Agent.Host.Outbound.Governance;

namespace Cortex.Contained.Agent.Host.Consolidation;

/// <summary>One maintenance window [<see cref="Start"/>, <see cref="End"/>).</summary>
/// <param name="Start">First instant of the window.</param>
/// <param name="End">First instant after the window.</param>
/// <param name="Target">The reviewed day when it is fixed (manual runs); otherwise derived from <see cref="End"/>.</param>
public sealed record NightWindow(DateTimeOffset Start, DateTimeOffset End, DateOnly? Target = null)
{
    /// <summary>The day the window reviews: the fixed target, else the owner-local date of <see cref="End"/> minus one day.</summary>
    public DateOnly TargetDate(TimeZoneInfo zone) => this.Target ?? NightlyTaskScheduler.OwnerToday(this.End, zone).AddDays(-1);

    /// <summary>True when <paramref name="instant"/> is inside the window.</summary>
    public bool Contains(DateTimeOffset instant) => instant >= this.Start && instant < this.End;
}

/// <summary>
/// The owner-zone night window (spec §2.1). Windows may cross midnight (start after end). Local times are converted
/// DST-safely with <see cref="ActiveHours.ToInstant"/>.
/// </summary>
public static class NightlyWindow
{
    /// <summary>Length of a manual run's window.</summary>
    public static readonly TimeSpan ManualRunLength = TimeSpan.FromMinutes(150);

    /// <summary>The window that starts on owner-local <paramref name="startDay"/>.</summary>
    public static NightWindow For(DateOnly startDay, TimeZoneInfo zone, TimeOnly start, TimeOnly end)
    {
        ArgumentNullException.ThrowIfNull(zone);
        if (start == end)
        {
            throw new ArgumentException("The night window needs a start different from its end.", nameof(end));
        }

        var endDay = start < end ? startDay : startDay.AddDays(1);
        return new NightWindow(ActiveHours.ToInstant(startDay, start, zone), ActiveHours.ToInstant(endDay, end, zone));
    }

    /// <summary>The window containing <paramref name="now"/>, or null.</summary>
    public static NightWindow? OpenAt(DateTimeOffset now, TimeZoneInfo zone, TimeOnly start, TimeOnly end)
    {
        var today = NightlyTaskScheduler.OwnerToday(now, zone);
        var yesterdays = For(today.AddDays(-1), zone, start, end);
        if (yesterdays.Contains(now))
        {
            return yesterdays;
        }

        var todays = For(today, zone, start, end);
        return todays.Contains(now) ? todays : null;
    }

    /// <summary>The first window that starts after <paramref name="now"/>.</summary>
    public static NightWindow NextAfter(DateTimeOffset now, TimeZoneInfo zone, TimeOnly start, TimeOnly end)
    {
        var today = NightlyTaskScheduler.OwnerToday(now, zone);
        for (var offset = 0; offset < 3; offset++)
        {
            var window = For(today.AddDays(offset), zone, start, end);
            if (window.Start > now)
            {
                return window;
            }
        }

        return For(today.AddDays(3), zone, start, end);
    }

    /// <summary>A manual run's window: [<paramref name="now"/>, now + <see cref="ManualRunLength"/>).</summary>
    public static NightWindow Manual(DateTimeOffset now) => new(now, now + ManualRunLength);

    /// <summary>
    /// A manual run's window reviewing the owner-local day before today, so a run late in the evening (whose window
    /// ends after midnight) never takes over the coming night's run.
    /// </summary>
    public static NightWindow Manual(DateTimeOffset now, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(zone);
        return new NightWindow(now, now + ManualRunLength, NightlyTaskScheduler.OwnerToday(now, zone).AddDays(-1));
    }
}
