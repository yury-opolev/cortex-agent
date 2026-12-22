namespace Cortex.Contained.Channels.Discord;

/// <summary>Ends the legacy turn logic's reply when the agent's generation was aborted (no end-of-response follows).</summary>
internal static class VoiceReplyAbort
{
    public static void EndAbortedReply(this VoiceTurnArbiter? arbiter, IVoiceReplySink? sink, VoiceReplyStream stream)
    {
        stream.Reset(); // the aborted reply's unfinished sentence is never spoken

        // A lead-in still playing: close the reply behind it, or its segment marker would leave the turn open.
        if (arbiter?.OnAgentAborted() == true)
        {
            sink?.MarkEndOfResponse();
        }
    }
}
