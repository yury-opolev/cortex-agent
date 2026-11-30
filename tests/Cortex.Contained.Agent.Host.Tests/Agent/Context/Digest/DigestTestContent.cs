using Cortex.Contained.Agent.Host.Agent.Context.Digest;

namespace Cortex.Contained.Agent.Host.Tests.Agent.Context.Digest;

internal static class DigestTestContent
{
    /// <summary>A merge result with all five headings.</summary>
    public const string Valid =
        "## Instructions and preferences\n- Owner prefers metric units.\n"
        + "## Decisions and discoveries\n- (none)\n"
        + "## Completed actions\n- 2026-11-29 sent the weekly report (ev_abc)\n"
        + "## Open items\n- (none)\n"
        + "## References\n- (none)";

    public static ConversationDigest Digest(
        string conversationId = "conv-1",
        string channelId = "conv-1",
        int version = 1,
        DateTimeOffset? from = null,
        DateTimeOffset? through = null,
        string content = Valid) => new()
        {
            ConversationId = conversationId,
            ChannelId = channelId,
            Version = version,
            Content = content,
            CoversFromTs = from,
            CoversThroughTs = through ?? new DateTimeOffset(2026, 11, 29, 10, 0, 0, TimeSpan.Zero),
            MessageCount = 4,
            Source = DigestSources.Merge,
            UpdatedAt = new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero),
        };
}
