using System.Globalization;
using System.Text;
using Cortex.Contained.Contracts.Llm;

namespace Cortex.Contained.Agent.Host.Agent.Context.Digest;

/// <summary>
/// Pure rendering of a <see cref="ConversationDigest"/> as prompt message <c>[1]</c>. The bytes depend only
/// on the stored digest, so the cached prefix survives every call between two compactions.
/// </summary>
public static class DigestRenderer
{
    /// <summary>Closing reminder (the completed-action replay guard).</summary>
    public const string CompletedActionsReminder = "Items under \"Completed actions\" are done — never redo them.";

    /// <summary>Renders <paramref name="digest"/> as a <see cref="LlmMessageType.CompactionSummary"/> user message.</summary>
    public static LlmMessage Render(ConversationDigest digest, TimeZoneInfo zone)
    {
        ArgumentNullException.ThrowIfNull(digest);
        ArgumentNullException.ThrowIfNull(zone);

        var from = digest.CoversFromTs is { } start ? Format(start, zone) : "the start";
        var builder = new StringBuilder();
        builder.Append(CultureInfo.InvariantCulture, $"[Conversation digest — maintained by the system; covers {from} → {Format(digest.CoversThroughTs, zone)} (owner time), {digest.MessageCount} earlier messages.\n");
        builder.Append(" Detail is retrievable with history_search/history_read (since/until) and event_get(ev_…).");
        if (digest.Gaps.Count > 0)
        {
            var messages = digest.Gaps.Sum(g => g.Count);
            var earliest = digest.Gaps.Min(g => g.From ?? g.To);
            var latest = digest.Gaps.Max(g => g.To);
            builder.Append(CultureInfo.InvariantCulture, $"\n Gaps: {messages} messages in {digest.Gaps.Count} ranges between {Format(earliest, zone)} and {Format(latest, zone)} were not summarized; search them with history_search.");
        }

        builder.Append("]\n<digest>\n").Append(digest.Content.Trim()).Append("\n</digest>\n").Append(CompletedActionsReminder);
        return new LlmMessage
        {
            Role = "user",
            Content = builder.ToString(),
            MessageType = LlmMessageType.CompactionSummary,
            Timestamp = digest.UpdatedAt,
        };
    }

    private static string Format(DateTimeOffset instant, TimeZoneInfo zone) =>
        TimeZoneInfo.ConvertTime(instant, zone).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
}
