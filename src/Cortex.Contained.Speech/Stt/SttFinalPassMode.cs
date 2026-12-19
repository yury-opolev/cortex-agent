namespace Cortex.Contained.Speech.Stt;

/// <summary>How the authoritative final transcription of an utterance is produced.</summary>
public enum SttFinalPassMode
{
    /// <summary>Detailed pass with word timing (the long-standing default).</summary>
    Detailed,

    /// <summary>Plain <see cref="ISpeechToText.TranscribeAsync"/> pass; partial passes still use word timing.</summary>
    Plain,
}

/// <summary>Strict parser for the <c>speech.stt.finalPass</c> setting.</summary>
public static class SttFinalPassModeParser
{
    /// <summary>Null/blank means the default; anything unrecognised is rejected, never guessed.</summary>
    public static SttFinalPassMode Parse(string? value)
    {
        return value?.Trim().ToUpperInvariant() switch
        {
            null or "" or "DETAILED" => SttFinalPassMode.Detailed,
            "PLAIN" => SttFinalPassMode.Plain,
            _ => throw new ArgumentException(
                $"Unknown speech.stt.finalPass '{value}'. Use 'detailed' (default) or 'plain'.", nameof(value)),
        };
    }
}
