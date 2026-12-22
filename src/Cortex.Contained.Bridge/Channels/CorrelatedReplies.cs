using Cortex.Contained.Contracts.Channels;
using Cortex.Contained.Contracts.Hub;
using Cortex.Contained.Contracts.Messages;

namespace Cortex.Contained.Bridge.Channels;

/// <summary>The correlation id of an inbound message, and the end of a voice reply that will never come.</summary>
internal static partial class CorrelatedReplies
{
    /// <summary>The id the message goes to the agent with: the channel's own, when it chose one.</summary>
    public static string CorrelationOf(InboundMessage message)
        => message.Properties?.GetValueOrDefault(IChannelWithCorrelatedReplies.CorrelationProperty) ?? Guid.NewGuid().ToString("N");

    /// <summary>
    /// A voice message that did not reach the agent gets no reply: an empty completion ends the voice channel's
    /// turn for it. A held turn's offer or discard is not a turn of its own, so it ends nothing.
    /// </summary>
    public static async Task EndUnansweredAsync(IChannel channel, InboundMessage message, string correlationId, ILogger logger)
    {
        if (channel is not IChannelWithCorrelatedReplies voice
            || message.Properties?.ContainsKey("voice") != true
            || HeldTurnRequest.FromProperties(message.Properties) is { Action: not HeldTurnAction.Release })
        {
            return;
        }

        try
        {
            await voice.FinalizeStreamingAsync(
                message.ConversationId,
                new OutboundMessage
                {
                    MessageId = Guid.NewGuid().ToString("N"),
                    ConversationId = message.ConversationId,
                    ChannelId = message.ChannelId,
                    Content = new MessageContent { Text = string.Empty },
                    CorrelationId = correlationId,
                },
                CancellationToken.None).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // best effort; the voice engine's own turn limit ends the turn otherwise
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogEndFailed(logger, message.ConversationId, ex.GetType().Name);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not end the unanswered voice reply for {ConversationId} ({ErrorType})")]
    private static partial void LogEndFailed(ILogger logger, string conversationId, string errorType);
}
