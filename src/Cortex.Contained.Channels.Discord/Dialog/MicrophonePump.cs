using Cortex.Contained.Speech;

namespace Cortex.Contained.Channels.Discord.Dialog;

/// <summary>
/// Keeps cortex-dialog's audio clock running when Discord sends nothing. Discord stops sending
/// frames while the user is silent, but Silero VAD and Smart Turn measure silence in audio, so
/// without filler the end of speech would only be noticed after the VAD's idle timeout.
/// </summary>
internal sealed class SilenceClock
{
    internal static readonly TimeSpan FramePeriod = TimeSpan.FromMilliseconds(20);

    /// <summary>After a stall (e.g. a paused process) at most one second of silence is sent at once.</summary>
    internal const int MaxBurstFrames = 50;

    private readonly TimeProvider time;
    private long lastTicks;

    public SilenceClock(TimeProvider time)
    {
        this.time = time;
        this.lastTicks = time.GetUtcNow().UtcTicks;
    }

    /// <summary>A real frame was sent: the clock restarts from now.</summary>
    public void MarkAudio() => this.lastTicks = this.time.GetUtcNow().UtcTicks;

    /// <summary>How many 20 ms silence frames are due since the last frame sent.</summary>
    public int TakeOwedFrames()
    {
        var now = this.time.GetUtcNow().UtcTicks;
        var owed = (now - this.lastTicks) / FramePeriod.Ticks;
        if (owed <= 0)
        {
            return 0;
        }

        if (owed > MaxBurstFrames)
        {
            this.lastTicks = now;
            return MaxBurstFrames;
        }

        this.lastTicks += owed * FramePeriod.Ticks;
        return (int)owed;
    }
}

/// <summary>
/// The owner's microphone → cortex-dialog: Discord's 20 ms 48 kHz stereo frames become 20 ms
/// 16 kHz mono frames, and silence fills the gaps between them in real time.
/// </summary>
internal sealed class MicrophonePump
{
    internal const int DiscordFrameBytes = 3840;
    internal const int DialogFrameBytes = 640;

    private static readonly TimeSpan PollBudget = TimeSpan.FromMilliseconds(40);
    private static readonly byte[] SilenceFrame = new byte[DialogFrameBytes];

    private readonly Stream input;
    private readonly Action<ReadOnlyMemory<byte>> send;
    private readonly SilenceClock clock;

    public MicrophonePump(Stream input, Action<ReadOnlyMemory<byte>> send, TimeProvider time)
    {
        this.input = input;
        this.send = send;
        this.clock = new SilenceClock(time);
    }

    /// <summary>Runs until the stream ends, or until <paramref name="ct"/> is cancelled (then throws <see cref="OperationCanceledException"/>).</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        var buffer = new byte[DiscordFrameBytes];
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var read = await this.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (read == 0)
            {
                return;
            }

            if (read > 0)
            {
                this.clock.MarkAudio();
                this.send(ToDialogFrame(buffer.AsSpan(0, read)));
                continue;
            }

            for (var owed = this.clock.TakeOwedFrames(); owed > 0; owed--)
            {
                this.send(SilenceFrame);
            }
        }
    }

    internal static byte[] ToDialogFrame(ReadOnlySpan<byte> stereo48k)
        => AudioConverter.Resample(
            AudioConverter.StereoToMono(stereo48k),
            AudioFormat.Discord.SampleRate,
            AudioFormat.Whisper.SampleRate);

    /// <summary>Bytes read; 0 when the stream ended; -1 when no frame came within the poll budget.</summary>
    private async Task<int> ReadAsync(byte[] buffer, CancellationToken ct)
    {
        using var poll = CancellationTokenSource.CreateLinkedTokenSource(ct);
        poll.CancelAfter(PollBudget);
        try
        {
            return await this.input.ReadAsync(buffer, poll.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return -1;
        }
    }
}
