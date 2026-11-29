using Cortex.Contained.Agent.Host.Outbound;
using Cortex.Contained.Contracts.Llm;

namespace Cortex.Contained.Agent.Host.Agent;

/// <summary><c>reply_outcome.outcome</c> values (spec B4).</summary>
public static class ReplyOutcomes
{
    /// <summary>The final text was sent.</summary>
    public const string Replied = "replied";

    /// <summary>The agent chose silence with <c>no_reply</c>.</summary>
    public const string NoReply = "no_reply";

    /// <summary>Only a pre-tool segment reached the owner.</summary>
    public const string SegmentOnly = "segment_only";

    /// <summary>Undelivered assistant text was sent as the reply.</summary>
    public const string FallbackText = "fallback_text";

    /// <summary>The configured fallback notice was sent.</summary>
    public const string FallbackNotice = "fallback_notice";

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
    /// <summary>Normally (final text, <c>no_reply</c>, nudge round, or round budget).</summary>
    Completed,

    /// <summary>LLM error or doom loop (a notice was sent).</summary>
    Errored,

    /// <summary>Cancelled.</summary>
    Cancelled,
}

/// <summary>What the runtime still has to send to settle the obligation.</summary>
public enum ReplyFallbackAction
{
    /// <summary>Nothing.</summary>
    None,

    /// <summary>Send <see cref="ReplyObligation.UndeliveredText"/> as the reply.</summary>
    SendUndeliveredText,

    /// <summary>Send the fallback notice.</summary>
    SendNotice,
}

/// <summary>The turn-end decision.</summary>
/// <param name="Outcome">A <see cref="ReplyOutcomes"/> value.</param>
/// <param name="Action">What still has to be sent.</param>
public sealed record ReplyDecision(string Outcome, ReplyFallbackAction Action);

/// <summary>Pure reply-rule decisions and texts (spec B2/B3).</summary>
public static class ReplyRule
{
    /// <summary>Name of the built-in <c>no_reply</c> tool.</summary>
    public const string NoReplyToolName = "no_reply";

    /// <summary>The ephemeral nudge (never stored in history or the snapshot).</summary>
    public const string NudgeText =
        "<harness>You ended without replying to the owner. Reply now in plain text, or call no_reply(reason). Do not start new work.</harness>";

    /// <summary>Static system-prompt line (cache-stable), appended when the rule is enabled.</summary>
    public const string SystemPromptNote =
        "\n\nAnswer the owner in plain text. If a message truly needs no answer, call `no_reply(reason)` instead of ending silently.";

    /// <summary>Tool result for calls the nudge round does not execute.</summary>
    public const string SkippedToolResult = "skipped: reply required";

    /// <summary>True for the <c>no_reply</c> tool.</summary>
    /// <param name="toolName">The tool name.</param>
    public static bool IsNoReply(string toolName) => string.Equals(toolName, NoReplyToolName, StringComparison.Ordinal);

    /// <summary>One nudge per enforced directed turn that has neither replied nor chosen silence.</summary>
    /// <param name="obligation">The turn's obligation.</param>
    /// <param name="options">Reply rule settings.</param>
    public static bool ShouldNudge(ReplyObligation obligation, ReplyRuleOptions options)
    {
        ArgumentNullException.ThrowIfNull(obligation);
        ArgumentNullException.ThrowIfNull(options);
        return obligation.Required && options.Nudge && !obligation.Nudged && obligation.Reply is null && !obligation.NoReplyRequested;
    }

    /// <summary>Inserts the nudge just before a trailing state tail (so the tail stays last), otherwise at the end.</summary>
    /// <param name="messages">The built prompt list.</param>
    public static void InsertNudge(List<LlmMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var at = messages.Count > 0 && messages[^1].MessageType == LlmMessageType.StateTail ? messages.Count - 1 : messages.Count;
        messages.Insert(at, new LlmMessage { Role = "user", Content = NudgeText });
    }

    /// <summary>The outcome of a turn and the fallback still to send (spec B3 order).</summary>
    /// <param name="obligation">The turn's obligation.</param>
    /// <param name="end">How generation ended.</param>
    public static ReplyDecision Decide(ReplyObligation obligation, ReplyTurnEnd end)
    {
        ArgumentNullException.ThrowIfNull(obligation);
        if (obligation.Reply is { } reply)
        {
            return new ReplyDecision(reply.State == OutboxState.Failed ? ReplyOutcomes.ReplyFailed : ReplyOutcomes.Replied, ReplyFallbackAction.None);
        }

        return end switch
        {
            ReplyTurnEnd.Cancelled => new ReplyDecision(ReplyOutcomes.Cancelled, ReplyFallbackAction.None),
            ReplyTurnEnd.Errored => new ReplyDecision(ReplyOutcomes.ErrorNotice, ReplyFallbackAction.None),
            _ when obligation.NoReplyRequested => new ReplyDecision(ReplyOutcomes.NoReply, ReplyFallbackAction.None),
            _ when obligation.SegmentDelivered => new ReplyDecision(ReplyOutcomes.SegmentOnly, ReplyFallbackAction.None),
            _ when obligation.UndeliveredText is { Length: > 0 } => new ReplyDecision(ReplyOutcomes.FallbackText, ReplyFallbackAction.SendUndeliveredText),
            _ => new ReplyDecision(ReplyOutcomes.FallbackNotice, ReplyFallbackAction.SendNotice),
        };
    }

    /// <summary>The fallback notice for the channel kind.</summary>
    /// <param name="options">Reply rule settings.</param>
    /// <param name="isVoice">The channel is voice.</param>
    public static string FallbackNoticeFor(ReplyRuleOptions options, bool isVoice)
    {
        ArgumentNullException.ThrowIfNull(options);
        return isVoice ? options.VoiceFallbackNotice : options.FallbackNotice;
    }
}
