using Cortex.Contained.Agent.Host.Outbound;

namespace Cortex.Contained.Agent.Host.Agent;

/// <summary><c>reply_outcome.outcome</c> values.</summary>
public static class ReplyOutcomes
{
    /// <summary>The final text was sent.</summary>
    public const string Replied = "replied";

    /// <summary>The turn ended without final text; nothing was sent.</summary>
    public const string Empty = "empty";

    /// <summary>The turn ended without final text, but a pre-tool segment reached the owner.</summary>
    public const string SegmentOnly = "segment_only";

    /// <summary>An LLM error or doom-loop notice ended the turn.</summary>
    public const string ErrorNotice = "error_notice";

    /// <summary>The reply send failed.</summary>
    public const string ReplyFailed = "reply_failed";

    /// <summary>Stopped (abort, barge-in) before any reply.</summary>
    public const string Cancelled = "cancelled";

    /// <summary>A directed message answered by another message's turn.</summary>
    public const string Merged = "merged";
}

/// <summary>How a turn's generation ended.</summary>
public enum ReplyTurnEnd
{
    /// <summary>Normally (final text, an empty ending, or round budget).</summary>
    Completed,

    /// <summary>LLM error or doom loop (a notice was sent).</summary>
    Errored,

    /// <summary>Cancelled.</summary>
    Cancelled,
}

/// <summary>Pure turn-end decision of a directed turn.</summary>
public static class ReplyRule
{
    /// <summary>The <see cref="ReplyOutcomes"/> value of a turn.</summary>
    /// <param name="obligation">The turn's obligation.</param>
    /// <param name="end">How generation ended.</param>
    /// <param name="segmentDelivered">A pre-tool segment reached (or may have reached) the owner.</param>
    public static string Decide(ReplyObligation obligation, ReplyTurnEnd end, bool segmentDelivered)
    {
        ArgumentNullException.ThrowIfNull(obligation);
        if (obligation.Reply is { } reply)
        {
            return reply.State == OutboxState.Failed ? ReplyOutcomes.ReplyFailed : ReplyOutcomes.Replied;
        }

        return end switch
        {
            ReplyTurnEnd.Cancelled => ReplyOutcomes.Cancelled,
            ReplyTurnEnd.Errored => ReplyOutcomes.ErrorNotice,
            _ => segmentDelivered ? ReplyOutcomes.SegmentOnly : ReplyOutcomes.Empty,
        };
    }
}