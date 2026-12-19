using Cortex.Contained.Speech.Stt;

namespace Cortex.Contained.Speech.Tests;

public sealed class StreamingSttCoordinatorBudgetTests
{
    private sealed class HangingStreaming : IStreamingSpeechToText
    {
        public bool IsReady => true;

        public void AcceptAudio(ReadOnlySpan<byte> pcm16kMono)
        {
        }

        public string GetPartialResult() => string.Empty;

        public async Task<string> GetFinalResultAsync(CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return string.Empty;
        }

        public long BytesAccepted => 0;

        public void DiscardThrough(long mark)
        {
        }

        public void Reset()
        {
        }

        public void Dispose()
        {
        }
    }

    [Fact]
    public async Task FinalizeAsync_StreamingExceedsBudget_ThrowsTimeoutNotCancellation()
    {
        var sut = new StreamingSttCoordinator(
            Substitute.For<ISpeechToText>(), new HangingStreaming(), true, TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAsync<TimeoutException>(() => sut.FinalizeAsync([1, 2]));
    }

    [Fact]
    public async Task FinalizeAsync_BatchExceedsBudget_ThrowsTimeout()
    {
        var batch = Substitute.For<ISpeechToText>();
        batch.TranscribeAsync(Arg.Any<byte[]>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());
                return (string?)null;
            });
        var sut = new StreamingSttCoordinator(batch, null, false, TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAsync<TimeoutException>(() => sut.FinalizeAsync([1, 2]));
    }

    [Fact]
    public async Task FinalizeAsync_CallerCancels_PropagatesCancellationNotTimeout()
    {
        var sut = new StreamingSttCoordinator(
            Substitute.For<ISpeechToText>(), new HangingStreaming(), true, TimeSpan.FromMinutes(5));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sut.FinalizeAsync([1, 2], cts.Token));
    }

    [Fact]
    public async Task FinalizeAsync_StreamingFailure_PropagatesOriginalError()
    {
        var streaming = Substitute.For<IStreamingSpeechToText>();
        streaming.GetFinalResultAsync(Arg.Any<CancellationToken>())
            .Returns<string>(_ => throw new HttpRequestException("down"));
        var sut = new StreamingSttCoordinator(Substitute.For<ISpeechToText>(), streaming, true);

        await Assert.ThrowsAsync<HttpRequestException>(() => sut.FinalizeAsync([1]));
        streaming.DidNotReceive().Reset();
    }

    [Fact]
    public async Task FinalizeAsync_WithRealStreaming_KeepsAudioFedAfterFinalizationStarted()
    {
        var gate = new TaskCompletionSource<DetailedTranscription?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lengths = new List<int>();
        var batch = Substitute.For<ISpeechToText>();
        batch.TranscribeDetailedAsync(Arg.Any<byte[]>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                lengths.Add(call.Arg<byte[]>().Length);
                return lengths.Count == 1 ? gate.Task : Task.FromResult<DetailedTranscription?>(new DetailedTranscription("next"));
            });
        using var streaming = new WhisperStreamingSpeechToText(
            batch, Microsoft.Extensions.Logging.Abstractions.NullLogger<WhisperStreamingSpeechToText>.Instance);
        var sut = new StreamingSttCoordinator(batch, streaming, true);
        sut.FeedFrame16k(new byte[3000]);

        var first = sut.FinalizeAsync([]);
        sut.FeedFrame16k(new byte[1000]);
        gate.SetResult(new DetailedTranscription("first"));
        await first;
        var second = await sut.FinalizeAsync([]);

        Assert.Equal("next", second);
        Assert.Equal([3000, 1000], lengths);
    }

    [Fact]
    public async Task DiscardUtterance_DropsDiscardedAudioSoItNeverLeaksIntoTheNextUtterance()
    {
        var lengths = new List<int>();
        var batch = Substitute.For<ISpeechToText>();
        batch.TranscribeDetailedAsync(Arg.Any<byte[]>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                lengths.Add(call.Arg<byte[]>().Length);
                return Task.FromResult<DetailedTranscription?>(new DetailedTranscription("next"));
            });
        using var streaming = new WhisperStreamingSpeechToText(
            batch, Microsoft.Extensions.Logging.Abstractions.NullLogger<WhisperStreamingSpeechToText>.Instance);
        var sut = new StreamingSttCoordinator(batch, streaming, true);
        sut.FeedFrame16k(new byte[3000]); // quiet or enrollment utterance that never reaches STT

        sut.DiscardUtterance(sut.MarkUtteranceEnd());
        sut.FeedFrame16k(new byte[1000]);
        await sut.FinalizeAsync([]);

        Assert.Equal([1000], lengths);
    }

    [Fact]
    public async Task DiscardUtterance_LateDiscard_KeepsAudioFedAfterTheDiscardedUtteranceEnded()
    {
        var lengths = new List<int>();
        var batch = Substitute.For<ISpeechToText>();
        batch.TranscribeDetailedAsync(Arg.Any<byte[]>(), Arg.Any<string?>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                lengths.Add(call.Arg<byte[]>().Length);
                return Task.FromResult<DetailedTranscription?>(new DetailedTranscription("next"));
            });
        using var streaming = new WhisperStreamingSpeechToText(
            batch, Microsoft.Extensions.Logging.Abstractions.NullLogger<WhisperStreamingSpeechToText>.Instance);
        var sut = new StreamingSttCoordinator(batch, streaming, true);
        sut.FeedFrame16k(new byte[3000]); // utterance A (quiet / enrollment)
        var mark = sut.MarkUtteranceEnd();
        sut.FeedFrame16k(new byte[1000]); // utterance B starts before A is discarded

        sut.DiscardUtterance(mark);
        await sut.FinalizeAsync([]);

        Assert.Equal([1000], lengths);
    }

    [Fact]
    public void DiscardUtterance_InBatchMode_IsANoOp()
    {
        var streaming = Substitute.For<IStreamingSpeechToText>();
        var sut = new StreamingSttCoordinator(Substitute.For<ISpeechToText>(), streaming, useStreaming: false);

        sut.DiscardUtterance(sut.MarkUtteranceEnd());

        streaming.DidNotReceive().DiscardThrough(Arg.Any<long>());
    }
}
