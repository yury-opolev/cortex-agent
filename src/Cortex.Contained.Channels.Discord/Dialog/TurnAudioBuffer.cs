namespace Cortex.Contained.Channels.Discord.Dialog;

/// <summary>
/// The last <see cref="Capacity"/> of the 16 kHz mono microphone audio sent on the current dialog
/// connection, addressed by stream position (ms since the connection opened; the pump sends every
/// 20 ms, silence included, so cortex-dialog counts the same positions). A <c>user_turn</c> says where
/// its speech starts and ends, and the turn's audio is cut out for speaker verification, the
/// enrollment wizard and the recorder. Appended from the pump, read from the dialog loop: locked.
/// </summary>
internal sealed class TurnAudioBuffer
{
    internal const int BytesPerMs = 32;
    internal static readonly TimeSpan Capacity = TimeSpan.FromSeconds(30);

    /// <summary>Audio kept before and after the turn's speech: the VAD reports its edges late and early.</summary>
    internal static readonly TimeSpan Margin = TimeSpan.FromMilliseconds(300);

    private readonly Lock gate = new();
    private readonly byte[] ring = new byte[(int)Capacity.TotalMilliseconds * BytesPerMs];
    private long written;

    /// <summary>A new connection: positions start again at 0.</summary>
    public void Reset()
    {
        lock (this.gate)
        {
            this.written = 0;
        }
    }

    public void Append(ReadOnlySpan<byte> pcm)
    {
        lock (this.gate)
        {
            foreach (var value in pcm)
            {
                this.ring[this.written % this.ring.Length] = value;
                this.written++;
            }
        }
    }

    /// <summary>The 16-bit PCM between the two positions (widened by <see cref="Margin"/>, clipped to what is still kept).</summary>
    public byte[] Slice(int startMs, int endMs)
    {
        lock (this.gate)
        {
            var oldest = Math.Max(0, this.written - this.ring.Length);
            var from = Math.Clamp(((long)startMs - (long)Margin.TotalMilliseconds) * BytesPerMs, oldest, this.written);
            var to = Math.Clamp(((long)endMs + (long)Margin.TotalMilliseconds) * BytesPerMs, from, this.written);
            var pcm = new byte[to - from];
            for (var i = 0; i < pcm.Length; i++)
            {
                pcm[i] = this.ring[(from + i) % this.ring.Length];
            }

            return pcm;
        }
    }
}
