using Cortex.Contained.Channels.Discord.Dialog;
using Microsoft.Extensions.Time.Testing;

namespace Cortex.Contained.Channels.Discord.Tests.Dialog;

public sealed class MicrophonePumpTests
{
    [Fact]
    public void ToDialogFrame_Turns20msOfDiscordStereoInto20msOf16kMono()
    {
        var frame = MicrophonePump.ToDialogFrame(new byte[MicrophonePump.DiscordFrameBytes]);

        Assert.Equal(MicrophonePump.DialogFrameBytes, frame.Length);
    }

    [Fact]
    public void SilenceClock_OwesOneFramePer20msWithoutAudio()
    {
        var time = new FakeTimeProvider();
        var clock = new SilenceClock(time);

        time.Advance(TimeSpan.FromMilliseconds(45));
        Assert.Equal(2, clock.TakeOwedFrames());

        time.Advance(TimeSpan.FromMilliseconds(15));
        Assert.Equal(1, clock.TakeOwedFrames());
        Assert.Equal(0, clock.TakeOwedFrames());
    }

    [Fact]
    public void SilenceClock_RealAudioRestartsTheClock_AndAStallIsCapped()
    {
        var time = new FakeTimeProvider();
        var clock = new SilenceClock(time);
        time.Advance(TimeSpan.FromMilliseconds(30));
        clock.MarkAudio();
        Assert.Equal(0, clock.TakeOwedFrames());

        time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(SilenceClock.MaxBurstFrames, clock.TakeOwedFrames());
        Assert.Equal(0, clock.TakeOwedFrames());
    }

    [Fact]
    public async Task RunAsync_SendsTheOwnersFrameThenSilenceWhileDiscordSendsNothing()
    {
        var sent = new List<byte[]>();
        var input = new OneFrameThenSilentStream();
        var pump = new MicrophonePump(input, pcm => { lock (sent) { sent.Add(pcm.ToArray()); } }, TimeProvider.System);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pump.RunAsync(cts.Token));

        lock (sent)
        {
            Assert.True(sent.Count >= 5, $"expected real-time silence filler, got {sent.Count} frames");
            Assert.All(sent, frame => Assert.Equal(MicrophonePump.DialogFrameBytes, frame.Length));
            Assert.Contains(sent[0], b => b != 0);
            Assert.All(sent.Skip(1), frame => Assert.All(frame, b => Assert.Equal(0, b)));
        }
    }

    /// <summary>One loud Discord frame, then reads that block until cancelled (Discord sends nothing in silence).</summary>
    private sealed class OneFrameThenSilentStream : Stream
    {
        private bool delivered;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!this.delivered)
            {
                this.delivered = true;
                buffer.Span[..MicrophonePump.DiscordFrameBytes].Fill(0x40);
                return MicrophonePump.DiscordFrameBytes;
            }

            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
