namespace Cortex.Contained.Channels.Discord;

/// <summary>Where streamed reply sentences go: the voice-out pipeline in production.</summary>
internal interface IVoiceReplySink
{
    bool TryEnqueue(string text, string? languageHint = null);

    void MarkEndOfResponse();
}
