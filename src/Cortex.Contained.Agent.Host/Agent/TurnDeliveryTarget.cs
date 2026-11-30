using Cortex.Contained.Agent.Host.Outbound;

namespace Cortex.Contained.Agent.Host.Agent;

/// <summary>Where one turn's output goes and how its sends are keyed.</summary>
/// <param name="ReplyConversationId">Bridge routing id for the turn's sends.</param>
/// <param name="ChannelId">Channel the turn's rows are stored under.</param>
/// <param name="CorrelationId">The turn's correlation id; reply/segment/notice keys derive from it.</param>
/// <param name="UseProactiveDelivery">Scheduled task / timer: the final text is a task record, never a reply.</param>
/// <param name="IsVoice">Voice turn: voice expiry, never retried.</param>
/// <param name="FinalKind"><see cref="OutboundKind.Reply"/> or <see cref="OutboundKind.Followup"/>.</param>
/// <param name="FollowupSourceId">Subagent task id (or correlation id) a follow-up answers.</param>
/// <param name="FinalCorrelationId">Correlation id keying the final reply when it answers a merged directed message.</param>
/// <param name="BufferStream">Do not stream chunks (a governed follow-up may be queued or muted; only the final send carries text).</param>
internal sealed record TurnDeliveryTarget(
    string ReplyConversationId,
    string ChannelId,
    string CorrelationId,
    bool UseProactiveDelivery,
    bool IsVoice = false,
    OutboundKind FinalKind = OutboundKind.Reply,
    string? FollowupSourceId = null,
    string? FinalCorrelationId = null,
    bool BufferStream = false);
