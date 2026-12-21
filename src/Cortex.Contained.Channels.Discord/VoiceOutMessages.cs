namespace Cortex.Contained.Channels.Discord;

/// <summary>Shared constants of the voice-out in-band markers.</summary>
internal static class VoiceOutMarker
{
    /// <summary>"Not a segment-end marker" value of <c>SegmentEndToken</c>.</summary>
    public const long None = -1;

    /// <summary>Writes <paramref name="marker"/> to the playback queue; false when the queue is closed.</summary>
    public static async Task<bool> ForwardAsync(System.Threading.Channels.ChannelWriter<AudioItem> writer, AudioItem marker, CancellationToken ct)
    {
        try
        {
            await writer.WriteAsync(marker, ct).ConfigureAwait(false);
            return true;
        }
        catch (System.Threading.Channels.ChannelClosedException)
        {
            return false;
        }
    }
}

/// <summary>A queued sentence, or an in-band marker (end of response / end of a pre-tool segment). A marker
/// travels through the same ordered queues so it fires only after every prior sentence's audio has played.
/// <para>
/// <paramref name="LanguageHint"/>, when non-null, is forwarded to
/// <see cref="ITextToSpeech.SynthesizeAsync"/> on synthesis to route to a
/// per-language voice (e.g. <c>"en"</c> for wizard prompts). When null,
/// the producer falls back to the pipeline's default language hint provider
/// (used for ordinary agent replies driven by the sticky channel store).
/// </para></summary>
internal readonly record struct SentenceMsg(string? Sentence, bool EndOfResponse, string? LanguageHint = null, long SegmentEndToken = VoiceOutMarker.None)
{
    public bool IsMarker => this.EndOfResponse || this.SegmentEndToken != VoiceOutMarker.None;
}

/// <summary>One synthesized sentence (or an end-of-response / segment-end marker): source text, playable PCM,
/// frame count, and the barge-in epoch it was produced under.</summary>
internal sealed record AudioItem(string Sentence, byte[] Pcm, int TotalFrames, int Epoch, bool EndOfResponse = false, long SegmentEndToken = VoiceOutMarker.None)
{
    public bool IsMarker => this.EndOfResponse || this.SegmentEndToken != VoiceOutMarker.None;
}