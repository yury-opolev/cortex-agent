namespace Cortex.Contained.Channels.Discord;

/// <summary>Routes a completed agent message to the voice handler.</summary>
internal static class VoiceReplyCompletion
{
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
}
