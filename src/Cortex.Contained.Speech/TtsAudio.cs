namespace Cortex.Contained.Speech;

/// <summary>
/// Distinguishes a deliberate "nothing to say" from a failed synthesis. Both are zero-length
/// audio, so the former is a dedicated instance compared by reference.
/// </summary>
public static class TtsAudio
{
    /// <summary>
    /// Returned when the sidecar validated the text as unpronounceable (HTTP 204). Not a fault:
    /// no health signal and no "trouble speaking" notice. An empty <c>200</c> remains a fault.
    /// </summary>
    public static readonly byte[] NoSpeech = (byte[])Array.CreateInstance(typeof(byte), 0);

    /// <summary>True when <paramref name="audio"/> is the <see cref="NoSpeech"/> marker.</summary>
    public static bool IsNoSpeech(byte[] audio) => ReferenceEquals(audio, NoSpeech);
}
