namespace Cortex.Contained.Contracts.Channels;

/// <summary>
/// A streaming channel that needs to know which message the agent is answering: a voice channel binds the
/// reply to the turn that asked for it and learns that a tool started even without any text before it.
/// </summary>
public interface IChannelWithCorrelatedReplies : IChannelWithStreaming
{
    /// <summary>Inbound message property: the correlation id the message must be sent to the agent with.</summary>
    const string CorrelationProperty = "correlationId";

    Task SendStreamingChunkAsync(string conversationId, string partialText, string? correlationId, CancellationToken ct = default);

    Task NotifyToolStartedAsync(string conversationId, string? correlationId, CancellationToken ct = default);
}
