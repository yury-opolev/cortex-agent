namespace Cortex.Contained.Channels.Discord;

/// <summary>Where streamed reply sentences go: the voice-out pipeline in production.</summary>
internal interface IVoiceReplySink
{
    bool TryEnqueue(string text, string? languageHint = null);

    void MarkEndOfResponse();

    /// <summary>Marks the end of a pre-tool segment in-band; its token is the sink's enqueue sequence at this point.</summary>
    void MarkSegmentEnd();
}
