namespace Cortex.Contained.Speech.Tts;

/// <summary>
/// Deadlines for reading a synthesized PCM stream after the response headers arrived
/// (HttpClient.Timeout only covers the wait for headers when headers-read streaming).
/// </summary>
/// <param name="Idle">Longest allowed wait for a single read.</param>
/// <param name="Overall">Total allowed time inside sidecar reads, excluding playback.</param>
public sealed record SpeechStreamTimeouts(TimeSpan Idle, TimeSpan Overall)
{
    /// <summary>15 s idle, 120 s overall (matches the 120 s sidecar HttpClient timeout).</summary>
    public static SpeechStreamTimeouts Default { get; } = new(TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(120));
}
