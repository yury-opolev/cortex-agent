using Cortex.Contained.Channels.Discord.Dialog;

namespace Cortex.Contained.Channels.Discord.Tests.Dialog;

public sealed class DialogAudioPlayerTests
{
    [Fact]
    public async Task PlayAsync_CutsArbitraryChunksInto20msStereoFrames()
    {
        var sink = new RecordingAudioSink();
        var player = new DialogAudioPlayer(sink, gain: 1.0f);

        await player.PlayAsync(new byte[1000], CancellationToken.None);
        Assert.Empty(sink.Frames);

        await player.PlayAsync(new byte[2840], CancellationToken.None);

        Assert.Equal(2, sink.Frames.Count);
        Assert.All(sink.Frames, frame => Assert.Equal(3840, frame.Length));
    }

    [Fact]
    public async Task PlayAsync_AppliesTheOutputGain()
    {
        var sink = new RecordingAudioSink();
        var pcm = new byte[DialogAudioPlayer.MonoFrameBytes];
        pcm[0] = 100;

        await new DialogAudioPlayer(sink, gain: 2.0f).PlayAsync(pcm, CancellationToken.None);

        var frame = Assert.Single(sink.Frames);
        Assert.Equal(200, frame[0]);
        Assert.Equal(200, frame[2]);
    }

    [Fact]
    public async Task Clear_DropsThePartialFrame()
    {
        var sink = new RecordingAudioSink();
        var player = new DialogAudioPlayer(sink, gain: 1.0f);
        await player.PlayAsync(new byte[1000], CancellationToken.None);

        player.Clear();
        await player.PlayAsync(new byte[1000], CancellationToken.None);

        Assert.Empty(sink.Frames);
    }

    [Fact]
    public async Task PlayAsync_UnavailableSink_WritesNothing()
    {
        var sink = new RecordingAudioSink();
        sink.SetUnavailable();

        await new DialogAudioPlayer(sink, gain: 1.0f).PlayAsync(new byte[3840], CancellationToken.None);

        Assert.Empty(sink.Frames);
    }

    [Fact]
    public async Task SharedAudioOutSink_ForwardsUntilDisposed_ThenDisposesTheInnerSink()
    {
        var inner = new RecordingAudioSink();
        var shared = new SharedAudioOutSink(inner);
        await shared.WriteFrameAsync(new byte[3840], CancellationToken.None);

        await shared.DisposeAsync();
        await shared.WriteFrameAsync(new byte[3840], CancellationToken.None);

        Assert.Single(inner.Frames);
        Assert.False(inner.IsAvailable);
        Assert.False(shared.IsAvailable);
    }
}
