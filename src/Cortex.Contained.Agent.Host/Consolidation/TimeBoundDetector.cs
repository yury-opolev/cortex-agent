using System.Globalization;
using System.Text.RegularExpressions;

namespace Cortex.Contained.Agent.Host.Consolidation;

/// <summary>A date a memory is bound to.</summary>
/// <param name="Date">The latest date the memory refers to (on/after its anchor).</param>
/// <param name="Kind"><c>absolute</c>, <c>weekday</c> or <c>relative</c>.</param>
public sealed record TimeBoundMatch(DateOnly Date, string Kind);

/// <summary>
/// Deterministic detection of time-bound memories (spec §2.6, plan decision C3): ISO, dotted and month-name dates,
/// weekdays and relative phrases, resolved against <c>anchor</c> = the owner-local date the memory was last written.
/// Only dates on/after the anchor count (the memory looked forward when written); the latest one wins. Recurring
/// phrases ("every Tuesday", "Mondays", "birthday") make a memory not time-bound. English only.
/// </summary>
public static partial class TimeBoundDetector
{
    private const string Months = "jan(?:uary)?|feb(?:ruary)?|mar(?:ch)?|apr(?:il)?|may|june?|july?|aug(?:ust)?|sep(?:t(?:ember)?)?|oct(?:ober)?|nov(?:ember)?|dec(?:ember)?";
    private const string MonthKeys = "janfebmaraprmayjunjulaugsepoctnovdec";

    /// <summary>The latest forward-looking date in <paramref name="content"/>, or null.</summary>
    public static TimeBoundMatch? Detect(string content, DateOnly anchor)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (Recurring().IsMatch(content))
        {
            return null;
        }

        TimeBoundMatch? best = null;
        foreach (var (date, kind) in Candidates(content, anchor))
        {
            if (date >= anchor && (best is null || date > best.Date))
            {
                best = new TimeBoundMatch(date, kind);
            }
        }

        return best;
    }

    private static IEnumerable<(DateOnly Date, string Kind)> Candidates(string content, DateOnly anchor)
    {
        foreach (Match match in IsoDate().Matches(content))
        {
            if (TryDate(Number(match, "y"), Number(match, "m"), Number(match, "d"), out var date))
            {
                yield return (date, "absolute");
            }
        }

        foreach (Match match in DottedDate().Matches(content))
        {
            if (TryDate(Number(match, "y"), Number(match, "m"), Number(match, "d"), out var date))
            {
                yield return (date, "absolute");
            }
        }

        foreach (Match match in MonthDay().Matches(content))
        {
            if (TryMonthName(match, anchor, out var date))
            {
                yield return (date, "absolute");
            }
        }

        foreach (Match match in DayMonth().Matches(content))
        {
            if (TryMonthName(match, anchor, out var date))
            {
                yield return (date, "absolute");
            }
        }

        foreach (Match match in Weekday().Matches(content))
        {
            var day = Enum.Parse<DayOfWeek>(match.Groups["wd"].Value, ignoreCase: true);
            yield return (NextWeekday(anchor, day, match.Groups["next"].Success), "weekday");
        }

        foreach (Match match in RelativePhrase().Matches(content))
        {
            yield return (ResolveRelative(anchor, match.Groups["rel"].Value), "relative");
        }
    }

    private static int Number(Match match, string group) =>
        int.Parse(match.Groups[group].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture);

    private static bool TryDate(int year, int month, int day, out DateOnly date)
    {
        date = default;
        if (year is < 1900 or > 2200 || month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month))
        {
            return false;
        }

        date = new DateOnly(year, month, day);
        return true;
    }

    /// <summary>A month-name date; without a year, the first occurrence on/after the anchor.</summary>
    private static bool TryMonthName(Match match, DateOnly anchor, out DateOnly date)
    {
        var month = (MonthKeys.IndexOf(match.Groups["mon"].Value[..3].ToLowerInvariant(), StringComparison.Ordinal) / 3) + 1;
        var day = Number(match, "d");
        if (match.Groups["y"].Success)
        {
            return TryDate(Number(match, "y"), month, day, out date);
        }

        if (TryDate(anchor.Year, month, day, out date) && date >= anchor)
        {
            return true;
        }

        return TryDate(anchor.Year + 1, month, day, out date);
    }

    private static DateOnly NextWeekday(DateOnly anchor, DayOfWeek day, bool next)
    {
        var delta = ((int)day - (int)anchor.DayOfWeek + 7) % 7;
        if (next && delta == 0)
        {
            delta = 7;
        }

        return anchor.AddDays(delta);
    }

    private static DateOnly ResolveRelative(DateOnly anchor, string phrase)
    {
        var normalized = WhiteSpace().Replace(phrase.ToLowerInvariant(), " ");
        var sunday = anchor.AddDays((7 - (int)anchor.DayOfWeek) % 7);
        return normalized switch
        {
            "tomorrow" => anchor.AddDays(1),
            "this week" or "this weekend" => sunday,
            "next week" => sunday.AddDays(7),
            "this month" => new DateOnly(anchor.Year, anchor.Month, DateTime.DaysInMonth(anchor.Year, anchor.Month)),
            _ => anchor,
        };
    }

    [GeneratedRegex(@"\b(?<y>\d{4})-(?<m>\d{1,2})-(?<d>\d{1,2})\b", RegexOptions.CultureInvariant)]
    private static partial Regex IsoDate();

    [GeneratedRegex(@"\b(?<d>\d{1,2})\.(?<m>\d{1,2})\.(?<y>\d{4})\b", RegexOptions.CultureInvariant)]
    private static partial Regex DottedDate();

    [GeneratedRegex(@"\b(?<mon>" + Months + @")\.?\s+(?<d>\d{1,2})(?:st|nd|rd|th)?\b(?:,?\s+(?<y>\d{4})\b)?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MonthDay();

    [GeneratedRegex(@"\b(?<d>\d{1,2})(?:st|nd|rd|th)?\s+(?:of\s+)?(?<mon>" + Months + @")\b\.?(?:,?\s+(?<y>\d{4})\b)?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DayMonth();

    [GeneratedRegex(@"\b(?<next>next\s+)?(?<wd>monday|tuesday|wednesday|thursday|friday|saturday|sunday)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Weekday();

    [GeneratedRegex(@"\b(?<rel>today|tonight|tomorrow|this\s+weekend|this\s+week|next\s+week|this\s+month)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RelativePhrase();

    [GeneratedRegex(@"\b(?:every|each)\s+(?:day|week|month|year|morning|evening|night|weekend|monday|tuesday|wednesday|thursday|friday|saturday|sunday)\b|\b(?:mondays|tuesdays|wednesdays|thursdays|fridays|saturdays|sundays|weekly|daily|monthly|yearly|annually|birthday|anniversary)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Recurring();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhiteSpace();
}
