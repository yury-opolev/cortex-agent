namespace Cortex.Contained.Contracts.Messages;

/// <summary>
/// A message from the agent, heading to an external channel.
/// </summary>
public sealed record OutboundMessage
{
    /// <summary>Agent-assigned message ID.</summary>
    public required string MessageId { get; init; }

    /// <summary>Target conversation ID.</summary>
    public required string ConversationId { get; init; }

    /// <summary>Target channel ID.</summary>
    public required string ChannelId { get; init; }

    /// <summary>Message content.</summary>
    public required MessageContent Content { get; init; }

    /// <summary>ID of the message being replied to, if any.</summary>
    public string? ReplyToMessageId { get; init; }

    /// <summary>Thread ID, if targeting a thread.</summary>
    public string? ThreadId { get; init; }

    /// <summary>
    /// When true, this message is pre-tool narration ("thinking") rather than the final
    /// answer. Streaming channels (web chat) render it in a dimmed, collapsible lane;
    /// non-streaming channels (Discord/voice) ignore it. Defaults to false.
    /// </summary>
    public bool IsThinking { get; init; }

    /// <summary>
    /// When the agent recorded this message in its history store, if known. Channels that
    /// expose a replay cursor to an external client (see the connector plugin system) must
    /// use this value rather than their own clock, so the cursor a client sends back matches
    /// exactly what a later history query compares against.
    /// </summary>
    public DateTimeOffset? Timestamp { get; init; }

    /// <summary>Correlation ID of the message this completion answers.</summary>
    public string? CorrelationId { get; init; }

    /// <summary>The generation was aborted: the completion only ends the reply it belongs to.</summary>
    public bool IsAborted { get; init; }
}
