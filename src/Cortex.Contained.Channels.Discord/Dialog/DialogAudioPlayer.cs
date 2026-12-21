using Cortex.Contained.Speech;

namespace Cortex.Contained.Channels.Discord.Dialog;

/// <summary>
/// cortex-dialog's reply audio (48 kHz mono s16le, any chunk size) → Discord's 20 ms 48 kHz
/// stereo frames through the session's <see cref="IAudioOutSink"/>, with the configured gain.
/// Used only from the dialog receive loop, so it is never re-entered.
/// </summary>
internal sealed class DialogAudioPlayer
{
    internal const int MonoFrameBytes = 1920;

    private readonly IAudioOutSink sink;
    private readonly float gain;
    private readonly byte[] pending = new byte[MonoFrameBytes];
    private int pendingLength;

    public DialogAudioPlayer(IAudioOutSink sink, float gain)
    {
        this.sink = sink;
        this.gain = gain;
    }

    public async Task PlayAsync(ReadOnlyMemory<byte> pcm, CancellationToken ct)
    {
        var offset = 0;
        while (offset < pcm.Length)
        {
            var take = Math.Min(MonoFrameBytes - this.pendingLength, pcm.Length - offset);
            pcm.Slice(offset, take).CopyTo(this.pending.AsMemory(this.pendingLength));
            this.pendingLength += take;
            offset += take;
            if (this.pendingLength == MonoFrameBytes)
            {
                this.pendingLength = 0;
                await this.WriteFrameAsync(ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Drops a partial frame (the reply was interrupted).</summary>
    public void Clear() => this.pendingLength = 0;

    private ValueTask WriteFrameAsync(CancellationToken ct)
    {
        if (!this.sink.IsAvailable)
        {
            return ValueTask.CompletedTask;
        }

        var frame = AudioConverter.MonoToStereo(this.pending);
        AudioConverter.ApplyGain(frame, this.gain);
        return this.sink.WriteFrameAsync(frame, ct);
    }
}
