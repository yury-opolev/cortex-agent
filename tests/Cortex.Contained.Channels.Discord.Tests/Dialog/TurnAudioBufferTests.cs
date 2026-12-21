using Cortex.Contained.Channels.Discord.Dialog;

namespace Cortex.Contained.Channels.Discord.Tests.Dialog;

public sealed class TurnAudioBufferTests
{
    private static byte[] Frames(int count, byte value) => Enumerable.Repeat(value, count * MicrophonePump.DialogFrameBytes).ToArray();

    [Fact]
    public void Slice_ReturnsTheTurnsAudioWithAMarginOnBothSides()
    {
        var buffer = new TurnAudioBuffer();
        buffer.Append(Frames(50, 0));
        buffer.Append(Frames(50, 7));
        buffer.Append(Frames(50, 0));

        var pcm = buffer.Slice(startMs: 1000, endMs: 2000);

        Assert.Equal((1000 + 600) * TurnAudioBuffer.BytesPerMs, pcm.Length);
        Assert.Equal(1000 * TurnAudioBuffer.BytesPerMs, pcm.Count(b => b == 7));
    }

    [Fact]
    public void Slice_IsClippedToWhatWasSent()
    {
        var buffer = new TurnAudioBuffer();
        buffer.Append(Frames(10, 3));

        Assert.Equal(200 * TurnAudioBuffer.BytesPerMs, buffer.Slice(startMs: 100, endMs: 5000).Length);
        Assert.Empty(buffer.Slice(startMs: 900, endMs: 1000));
    }

    [Fact]
    public void Slice_KeepsOnlyTheLastThirtySeconds()
    {
        var buffer = new TurnAudioBuffer();
        buffer.Append(Frames(500, 1));
        buffer.Append(Frames(1500, 2));

        var pcm = buffer.Slice(startMs: 0, endMs: 40_000);

        Assert.Equal((int)TurnAudioBuffer.Capacity.TotalMilliseconds * TurnAudioBuffer.BytesPerMs, pcm.Length);
        Assert.All(pcm, b => Assert.Equal(2, b));
    }

    [Fact]
    public void Reset_StartsThePositionsOfANewConnectionAtZero()
    {
        var buffer = new TurnAudioBuffer();
        buffer.Append(Frames(100, 1));
        buffer.Reset();
        buffer.Append(Frames(10, 9));

        Assert.All(buffer.Slice(startMs: 0, endMs: 200), b => Assert.Equal(9, b));
    }
}
