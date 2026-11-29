using Cortex.Contained.Contracts.Llm;

namespace Cortex.Contained.Agent.Host.Agent.Context.Digest;

/// <summary>Pure coverage arithmetic for the next digest version.</summary>
internal static class DigestCoverage
{
    /// <summary>
    /// The next version after <paramref name="previous"/> once <paramref name="segment"/> is evicted:
    /// version +1, start kept (or the segment's earliest dated message), end extended, evidence range
    /// extended, cumulative message count, gaps appended.
    /// </summary>
    public static ConversationDigest Extend(
        ConversationDigest? previous,
        IReadOnlyList<LlmMessage> segment,
        string content,
        IReadOnlyList<DigestGap> newGaps,
        string source,
        string conversationId,
        string channelId,
        DateTimeOffset now,
        DateTimeOffset? windowStart = null)
    {
        ArgumentNullException.ThrowIfNull(segment);
        ArgumentNullException.ThrowIfNull(newGaps);
        var (segmentFrom, segmentThrough) = Range(segment);
        var through = segmentThrough ?? now;

        // Replies without a time (restored snapshots, undated seeds) would leave the coverage at their
        // user message: extend it to just before the first dated message that stays in the window.
        if (segment.Any(m => m.Timestamp == default))
        {
            var bound = windowStart is { } start ? start - TimeSpan.FromMilliseconds(1) : now;
            through = segmentThrough is { } dated && dated > bound ? dated : bound;
        }

        if (previous is not null && previous.CoversThroughTs > through)
        {
            through = previous.CoversThroughTs;
        }

        var evidence = segment.Select(m => m.EvidenceId).Where(id => !string.IsNullOrEmpty(id)).ToList();
        return new ConversationDigest
        {
            ConversationId = conversationId,
            ChannelId = channelId,
            Version = (previous?.Version ?? 0) + 1,
            Content = content,
            CoversFromTs = previous is null ? segmentFrom : previous.CoversFromTs,
            CoversThroughTs = through,
            FirstEvidenceId = previous?.FirstEvidenceId ?? evidence.FirstOrDefault(),
            LastEvidenceId = evidence.LastOrDefault() ?? previous?.LastEvidenceId,
            MessageCount = (previous?.MessageCount ?? 0) + segment.Count,
            Gaps = [.. (previous?.Gaps ?? Array.Empty<DigestGap>()), .. newGaps],
            Source = source,
            UpdatedAt = now,
        };
    }

    /// <summary>A gap covering <paramref name="messages"/>.</summary>
    public static DigestGap GapFor(IReadOnlyList<LlmMessage> messages, string reason, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var (from, through) = Range(messages);
        return new DigestGap(from, through ?? now, messages.Count, reason);
    }

    private static (DateTimeOffset? From, DateTimeOffset? Through) Range(IReadOnlyList<LlmMessage> messages)
    {
        var dated = messages.Where(m => m.Timestamp != default).Select(m => m.Timestamp).ToList();
        return dated.Count == 0 ? (null, null) : (dated.Min(), dated.Max());
    }
}
