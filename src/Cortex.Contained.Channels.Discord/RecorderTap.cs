using Cortex.Contained.Contracts.Recording;

namespace Cortex.Contained.Channels.Discord;

/// <summary>Best-effort tap of committed utterances into the runtime recorder; never throws.</summary>
internal static class RecorderTap
{
    public static void Record(
        IRecordingController? recorder,
        ulong voiceChannelId,
        byte[] pcm16k,
        string utteranceId,
        string? transcription,
        Action<string, string> onFailure)
    {
        if (recorder is null)
        {
            return;
        }

        try
        {
            recorder.RecordCommittedUtterance(
                ChannelKey.ForDiscord(voiceChannelId),
                pcm16k,
                utteranceId,
                transcription ?? string.Empty,
                reason: "discord-commit");
        }
        catch (Exception ex)
        {
            onFailure(utteranceId, ex.Message);
        }
    }
}