namespace Cortex.Contained.Speech;

/// <summary>A text-to-speech engine that can tell which voice speaks each language.</summary>
public interface IVoiceCatalog
{
    /// <summary>Language (ISO 639-1) → "engine:voice", as the engine would speak it now.</summary>
    IReadOnlyDictionary<string, string> VoiceReferences { get; }
}
