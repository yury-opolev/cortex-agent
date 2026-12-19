using Cortex.Contained.Speech.Stt;

namespace Cortex.Contained.Channels.Discord;

/// <summary>Drops the streamed audio of utterances that bypass STT, without touching the next one.</summary>
internal static class UtteranceDiscard
{
    /// <summary>True (after discarding through <paramref name="mark"/>) when the utterance is below the speech energy threshold.</summary>
    public static bool IfQuiet(StreamingSttCoordinator stt, long mark, float rms, float threshold)
    {
        if (rms >= threshold)
        {
            return false;
        }

        stt.DiscardUtterance(mark);
        return true;
    }
}