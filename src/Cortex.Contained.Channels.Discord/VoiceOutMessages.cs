using Cortex.Contained.Speech;

namespace Cortex.Contained.Channels.Discord;

/// <summary>Shared constants of the voice-out in-band markers.</summary>
internal static class VoiceOutMarker
{
    /// <summary>"Not a segment-end marker" value of <c>SegmentEndToken</c>.</summary>
    public const long None = -1;

    /// <summary>Empties both queues and returns the newest end-of-response / segment-end marker in them.</summary>
    public static SentenceMsg? DrainUnheard(
        System.Threading.Channels.ChannelReader<AudioItem> audioQueue, System.Threading.Channels.ChannelReader<SentenceMsg> sentenceQueue)
    {
        SentenceMsg? newest = null;
        while (audioQueue.TryRead(out var audio))
        {
            audio.Drain?.TrySetResult();
            newest = audio.IsMarker
                ? new SentenceMsg(null, audio.EndOfResponse, SegmentEndToken: audio.SegmentEndToken)
                : newest;
        }

        while (sentenceQueue.TryRead(out var queued))
        {
            queued.Drain?.TrySetResult();
            newest = queued is { IsMarker: true, Drain: null } ? queued : newest;
        }

        return newest;
    }

    /// <summary>Awaits a write to the playback queue; false when the queue is closed.</summary>
    public static async Task<bool> QueuedAsync(ValueTask write)
    {
        try
        {
            await write.ConfigureAwait(false);
            return true;
        }
        catch (System.Threading.Channels.ChannelClosedException)
        {
            return false;
        }
    }
}

/// <summary>A queued sentence, or an in-band marker (end of response / end of a pre-tool segment / drain point). A marker
/// travels through the same ordered queues so it fires only after every prior sentence's audio has played.
/// <para>
/// <paramref name="LanguageHint"/>, when non-null, is forwarded to
/// <see cref="ITextToSpeech.SynthesizeAsync"/> on synthesis to route to a
/// per-language voice (e.g. <c>"en"</c> for wizard prompts). When null,
/// the producer falls back to the pipeline's default language hint provider
/// (used for ordinary agent replies driven by the sticky channel store).
/// </para></summary>
internal readonly record struct SentenceMsg(string? Sentence, bool EndOfResponse, string? LanguageHint = null, long SegmentEndToken = VoiceOutMarker.None, TaskCompletionSource? Drain = null)
{
    public bool IsMarker => this.EndOfResponse || this.SegmentEndToken != VoiceOutMarker.None || this.Drain is not null;
}

/// <summary>One synthesized sentence (or an in-band marker): source text, playable PCM,
/// frame count, and the barge-in epoch it was produced under.</summary>
internal sealed record AudioItem(string Sentence, byte[] Pcm, int TotalFrames, int Epoch, bool EndOfResponse = false, long SegmentEndToken = VoiceOutMarker.None)
{
    public TaskCompletionSource? Drain { get; init; }

    public bool IsMarker => this.EndOfResponse || this.SegmentEndToken != VoiceOutMarker.None;
}

/// <summary>The drain point of the latest enqueue: an in-band marker behind the last queued sentence.</summary>
internal sealed class VoiceOutDrain
{
    private Task latest = Task.CompletedTask;

    public Task Latest => Volatile.Read(ref this.latest);

    public void Mark(System.Threading.Channels.ChannelWriter<SentenceMsg> queue)
    {
        var drain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (queue.TryWrite(new SentenceMsg(null, false, Drain: drain)))
        {
            Volatile.Write(ref this.latest, drain.Task);
        }
    }
}

/// <summary>PCM format conversion for playback.</summary>
internal static class VoiceOutPcm
{
    /// <summary>
    /// Convert a mono PCM buffer to the playable 48 kHz stereo form: resample to
    /// 48 kHz (skipped when <paramref name="needsResample"/> is false), upmix to
    /// stereo, and apply output gain.
    /// </summary>
    public static byte[] ToStereo48k(byte[] monoPcm, bool needsResample, int sourceSampleRate, float gain)
    {
        var pcm48kMono = needsResample
            ? AudioConverter.Resample(monoPcm, sourceSampleRate, 48000)
            : monoPcm;

        var pcm48kStereo = AudioConverter.MonoToStereo(pcm48kMono);
        AudioConverter.ApplyGain(pcm48kStereo, gain);
        return pcm48kStereo;
    }
}