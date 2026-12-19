using Cortex.Contained.Speech;
using Cortex.Contained.Speech.Stt;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Channels.Discord.Tests;

public class UtteranceDiscardTests
{
    private static (StreamingSttCoordinator Coordinator, List<int> Lengths, WhisperStreamingSpeechToText Streaming) Make()
    {
        var lengths = new List<int>();
        var batch = Substitute.For<ISpeechToText>();
        batch.TranscribeDetailedAsync(Arg.Any<byte[]>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                lengths.Add(call.Arg<byte[]>().Length);
                return Task.FromResult<DetailedTranscription?>(new DetailedTranscription("text"));
            });
        var streaming = new WhisperStreamingSpeechToText(batch, NullLogger<WhisperStreamingSpeechToText>.Instance);
        return (new StreamingSttCoordinator(batch, streaming, true), lengths, streaming);
    }

    [Fact]
    public async Task QuietUtterance_IsDiscardedEvenWhenTheNextUtteranceAlreadyStarted()
    {
        var (stt, lengths, streaming) = Make();
        using var _ = streaming;
        stt.FeedFrame16k(new byte[3000]);
        var mark = stt.MarkUtteranceEnd();
        stt.FeedFrame16k(new byte[1000]); // next utterance arrives before the discard runs

        Assert.True(UtteranceDiscard.IfQuiet(stt, mark, rms: 0.001f, threshold: 0.01f));
        await stt.FinalizeAsync([]);

        Assert.Equal([1000], lengths);
    }

    [Fact]
    public async Task AudibleUtterance_IsNotDiscarded()
    {
        var (stt, lengths, streaming) = Make();
        using var _ = streaming;
        stt.FeedFrame16k(new byte[3000]);
        var mark = stt.MarkUtteranceEnd();

        Assert.False(UtteranceDiscard.IfQuiet(stt, mark, rms: 0.5f, threshold: 0.01f));
        await stt.FinalizeAsync([]);

        Assert.Equal([3000], lengths);
    }
}