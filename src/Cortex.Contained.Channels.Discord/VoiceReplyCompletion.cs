using Cortex.Contained.Contracts.Messages;

namespace Cortex.Contained.Channels.Discord;

/// <summary>
/// Routes the agent's streamed reply to the voice handler. A voice engine also gets the correlation id of the
/// message being answered, so it can tell its turn's reply from other output of the conversation.
/// </summary>
internal static class VoiceReplyCompletion
{
    public static Task Chunk(DiscordVoiceHandler? handler, string text, string? correlationId)
    {
        if (handler?.engine is { } engine)
        {
            engine.OnAgentText(text, correlationId);
        }
        else
        {
            handler?.AcceptTextChunk(text);
        }

        return Task.CompletedTask;
    }

    public static Task ToolStarted(DiscordVoiceHandler? handler, string? correlationId)
    {
        handler?.engine?.OnAgentToolStarted(correlationId);
        return Task.CompletedTask;
    }

    /// <summary>Completes a segment or reply; an aborted one only closes what the legacy turn logic still holds open.</summary>
    public static void Complete(DiscordVoiceHandler? handler, OutboundMessage final)
    {
        if (handler?.engine is { } engine)
        {
            Complete(new EngineReply(engine, final.CorrelationId, final.IsAborted), final.IsThinking);
        }
        else if (final.IsAborted)
        {
            handler?.AbortReply();
        }
        else
        {
            Complete(handler, final.IsThinking);
        }
    }

    /// <summary>
    /// A pre-tool segment (<paramref name="isThinking"/>) only flushes its pending text to
    /// speech: ending the response there would return the conversation to Listening while the
    /// agent is still running its tool. Only the final reply ends the response.
    /// </summary>
    public static void Complete(IVoiceReplyTarget? target, bool isThinking)
    {
        if (target is null)
        {
            return;
        }

        if (isThinking)
        {
            target.FlushPendingSentence();
        }
        else
        {
            target.FlushAccumulator();
        }
    }

    private sealed class EngineReply(IVoiceEngine engine, string? correlationId, bool aborted) : IVoiceReplyTarget
    {
        public void FlushPendingSentence() => engine.OnAgentSegmentEnd(correlationId);

        public void FlushAccumulator() => engine.OnAgentDone(correlationId, aborted);
    }
}
