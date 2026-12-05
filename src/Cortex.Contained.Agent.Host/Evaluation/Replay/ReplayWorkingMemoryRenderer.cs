using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Cortex.Contained.Agent.Host.Evaluation.Replay;

/// <summary>
/// The per-turn working-memory block (owner decision 1): its own XML element, separate from
/// <c>&lt;state_snapshot&gt;</c>, with each live thread's channels, start and age. Threads past the TTL are not
/// rendered; at most <c>MaxThreads</c> are. Thread text cannot close or reopen the element.
/// </summary>
public static partial class ReplayWorkingMemoryRenderer
{
    public static string? Render(ReplayWorkingMemoryState state, DateTimeOffset now, TimeZoneInfo zone, ReplayWorkingMemoryProfile profile)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(zone);
        ArgumentNullException.ThrowIfNull(profile);
        var live = state.Threads.Where(t => t.TouchedAt >= now - TimeSpan.FromHours(profile.ThreadTtlHours)).Take(profile.MaxThreads).ToList();
        if (live.Count == 0 || state.UpdatedAt is not { } updated)
        {
            return null;
        }

        var builder = new StringBuilder();
        builder.Append(CultureInfo.InvariantCulture, $"<working_memory source=\"your own running notes\" updated=\"{TimeZoneInfo.ConvertTime(updated, zone):yyyy-MM-dd HH:mm}\">");
        foreach (var thread in live)
        {
            builder.Append("\n- ").Append(Neutralise(thread.Title))
                .Append(" · ").Append(string.Join(", ", thread.Channels))
                .Append(CultureInfo.InvariantCulture, $" · since {TimeZoneInfo.ConvertTime(thread.StartedAt, zone):HH:mm}")
                .Append(" · touched ").Append(Age(now - thread.TouchedAt))
                .Append(": ").Append(Neutralise(thread.State));
        }

        return builder.Append("\n</working_memory>").ToString();
    }

    internal static string Age(TimeSpan age) => age switch
    {
        _ when age < TimeSpan.FromMinutes(1) => "just now",
        _ when age < TimeSpan.FromHours(1) => string.Create(CultureInfo.InvariantCulture, $"{(int)age.TotalMinutes}m ago"),
        _ when age < TimeSpan.FromHours(48) => string.Create(CultureInfo.InvariantCulture, $"{(int)age.TotalHours}h ago"),
        _ => string.Create(CultureInfo.InvariantCulture, $"{(int)age.TotalDays}d ago"),
    };

    private static string Neutralise(string text) => FenceTag().Replace(text, "‹$1working_memory");

    [GeneratedRegex("<(/?)\\s*working_memory", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FenceTag();
}
