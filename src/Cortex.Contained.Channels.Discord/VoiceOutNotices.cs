namespace Cortex.Contained.Channels.Discord;

/// <summary>Spoken notices through the handler's own TTS pipeline.</summary>
internal static class VoiceOutNotices
{
    /// <summary>Speaks a notice as a response of its own (the baked trouble clip plays once per response); false without a session.</summary>
    public static bool TrySpeakNotice(this VoiceOutPipeline? voiceOut, string text, string? language)
    {
        if (voiceOut?.TryEnqueue(text, language) != true)
        {
            return false;
        }

        voiceOut.MarkEndOfResponse();
        return true;
    }
}
