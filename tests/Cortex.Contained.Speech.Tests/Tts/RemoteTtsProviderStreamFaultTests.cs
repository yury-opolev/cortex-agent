using System.Net;
using Cortex.Contained.Speech.Tts;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Speech.Tests.Tts;

public sealed class RemoteTtsProviderStreamFaultTests
{
    private static RemoteTtsProvider Make(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder,
        ISpeechSidecarFaultListener listener,
        TimeSpan? timeout = null,
        SpeechStreamTimeouts? streamTimeouts = null)
    {
        var http = new HttpClient(new DelegateHandler(responder))
        {
            BaseAddress = new Uri("http://localhost:8000"),
            Timeout = timeout ?? TimeSpan.FromSeconds(30),
        };
        return new RemoteTtsProvider("kokoro", http, NullLoggerFactory.Instance,
            [new TtsVoiceInfo("af_heart", "en", VoiceGender.Female)], listener, streamTimeouts);
    }

    private static readonly SpeechStreamTimeouts QuickIdle = new(TimeSpan.FromMilliseconds(100), TimeSpan.FromSeconds(30));

    private sealed class SmallChunksStream(byte[] data) : MemoryStream(data)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => base.ReadAsync(buffer[..Math.Min(2, buffer.Length)], cancellationToken);
    }

    [Theory]
    [InlineData(50, 30000, 200)]
    [InlineData(30000, 100, 250)]
    public async Task PlaybackOrConsumerPause_DoesNotConsumeSidecarReadDeadlines(
        int idleMs, int overallMs, int pauseMs)
    {
        var listener = new TypedFaultRecorder();
        var limits = new SpeechStreamTimeouts(TimeSpan.FromMilliseconds(idleMs), TimeSpan.FromMilliseconds(overallMs));
        var sut = Make(Body(new SmallChunksStream([1, 0, 2, 0])), listener, streamTimeouts: limits);
        await using var stream = sut.SynthesizeStreamingAsync("hi", "af_heart").GetAsyncEnumerator();

        Assert.True(await stream.MoveNextAsync());
        await Task.Delay(pauseMs);
        Assert.True(await stream.MoveNextAsync());
        Assert.False(await stream.MoveNextAsync());
        Assert.Empty(listener.Faults);
        Assert.Single(listener.Successes);
    }

    // Serves `first`, then stalls (or trickles one sample every `trickle`) until cancelled.
    private sealed class StallingStream(byte[] first, TimeSpan? trickle = null) : Stream
    {
        private bool served;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!this.served)
            {
                this.served = true;
                first.CopyTo(buffer);
                return first.Length;
            }

            await Task.Delay(trickle ?? Timeout.InfiniteTimeSpan, cancellationToken);
            buffer.Span[0] = 1;
            buffer.Span[1] = 0;
            return 2;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task StreamStalledAfterHttp200_TimesOutAsTimeoutFaultWithoutReplay()
    {
        var listener = new TypedFaultRecorder();
        var sut = Make(Body(new StallingStream([1, 0, 2, 0])), listener, streamTimeouts: QuickIdle);
        var received = new List<byte[]>();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CollectAsync(sut.SynthesizeStreamingAsync("hi", "af_heart"), received));

        Assert.Single(received);
        Assert.Equal(SpeechSidecarFaultKind.Timeout, Assert.Single(listener.Faults).Kind);
        Assert.Empty(listener.Successes);
    }

    [Fact]
    public async Task SlowTrickleBeyondOverallDeadline_TimesOutEvenWithBytesFlowing()
    {
        var listener = new TypedFaultRecorder();
        var limits = new SpeechStreamTimeouts(TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(300));
        var sut = Make(Body(new StallingStream([1, 0], TimeSpan.FromMilliseconds(100))), listener, streamTimeouts: limits);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CollectAsync(sut.SynthesizeStreamingAsync("hi", "af_heart")));

        Assert.Equal(SpeechSidecarFaultKind.Timeout, Assert.Single(listener.Faults).Kind);
    }

    [Fact]
    public async Task CallerCancelDuringStall_IsNeutral()
    {
        var listener = new TypedFaultRecorder();
        var sut = Make(Body(new StallingStream([1, 0])), listener);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CollectAsync(sut.SynthesizeStreamingAsync("hi", "af_heart", cts.Token)));

        Assert.Empty(listener.Faults);
        Assert.Empty(listener.Successes);
    }

    [Fact]
    public async Task Batch_StalledStream_DiscardsPartialAudioAndReportsTimeout()
    {
        var listener = new TypedFaultRecorder();
        var sut = Make(Body(new StallingStream([1, 0, 2, 0])), listener, streamTimeouts: QuickIdle);

        Assert.Empty(await sut.SynthesizeAsync("hi", "af_heart"));

        Assert.Equal(SpeechSidecarFaultKind.Timeout, Assert.Single(listener.Faults).Kind);
    }

    private static Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Body(Stream body)
        => (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) });

    private static async Task<HttpResponseMessage> Hang(HttpRequestMessage _, CancellationToken ct)
    {
        await Task.Delay(Timeout.Infinite, ct);
        return new HttpResponseMessage();
    }

    private static async Task<List<byte[]>> CollectAsync(IAsyncEnumerable<byte[]> stream, List<byte[]>? into = null)
    {
        var chunks = into ?? [];
        await foreach (var chunk in stream)
        {
            chunks.Add(chunk);
        }

        return chunks;
    }

    private sealed class FailingStream(byte[] first) : Stream
    {
        private bool served;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (this.served)
            {
                throw new IOException("response ended prematurely");
            }

            this.served = true;
            first.CopyTo(buffer);
            return ValueTask.FromResult(first.Length);
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task EmptyStream_ReportsStreamFaultAndNoSuccess()
    {
        var listener = new TypedFaultRecorder();
        var sut = Make(Body(new MemoryStream([])), listener);

        Assert.Empty(await CollectAsync(sut.SynthesizeStreamingAsync("hi", "af_heart")));

        Assert.Equal(SpeechSidecarFaultKind.Stream, Assert.Single(listener.Faults).Kind);
        Assert.Empty(listener.Successes);
    }

    [Fact]
    public async Task MisalignedTail_ReportsStreamFaultAndThrows()
    {
        var listener = new TypedFaultRecorder();
        var sut = Make(Body(new MemoryStream([1, 0, 2, 0, 3])), listener);

        await Assert.ThrowsAsync<InvalidDataException>(() => CollectAsync(sut.SynthesizeStreamingAsync("hi", "af_heart")));

        Assert.Equal(SpeechSidecarFaultKind.Stream, Assert.Single(listener.Faults).Kind);
        Assert.Empty(listener.Successes);
    }

    [Fact]
    public async Task StreamFailingAfterFirstChunk_SurfacesErrorWithoutReplayOrSuccess()
    {
        var listener = new TypedFaultRecorder();
        var sut = Make(Body(new FailingStream([1, 0, 2, 0])), listener);
        var received = new List<byte[]>();

        await Assert.ThrowsAsync<IOException>(
            () => CollectAsync(sut.SynthesizeStreamingAsync("hi", "af_heart"), received));

        Assert.Equal([[1, 0, 2, 0]], received);
        Assert.Equal(SpeechSidecarFaultKind.Stream, Assert.Single(listener.Faults).Kind);
        Assert.Empty(listener.Successes);
    }

    [Fact]
    public async Task Success_IsReportedOnlyAfterTheStreamCompletes()
    {
        var listener = new TypedFaultRecorder();
        var sut = Make(Body(new MemoryStream([1, 0, 2, 0])), listener);

        await using var e = sut.SynthesizeStreamingAsync("hi", "af_heart").GetAsyncEnumerator();
        Assert.True(await e.MoveNextAsync());
        Assert.Empty(listener.Successes);

        Assert.False(await e.MoveNextAsync());
        Assert.Equal(SpeechSidecar.Tts, Assert.Single(listener.Successes));
        Assert.Empty(listener.Faults);
    }

    [Fact]
    public async Task ConsumerAbandoningTheStream_IsNeitherFaultNorSuccess()
    {
        var listener = new TypedFaultRecorder();
        var sut = Make(Body(new MemoryStream([1, 0, 2, 0])), listener);

        await using (var e = sut.SynthesizeStreamingAsync("hi", "af_heart").GetAsyncEnumerator())
        {
            Assert.True(await e.MoveNextAsync());
        }

        Assert.Empty(listener.Successes);
        Assert.Empty(listener.Faults);
    }

    [Fact]
    public async Task HttpClientTimeout_IsReportedAsTimeoutFault()
    {
        var listener = new TypedFaultRecorder();
        var sut = Make(Hang, listener, TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CollectAsync(sut.SynthesizeStreamingAsync("hi", "af_heart")));

        Assert.Equal((SpeechSidecar.Tts, "kokoro", SpeechSidecarFaultKind.Timeout), Assert.Single(listener.Faults));
    }

    [Fact]
    public async Task CallerCancellation_IsNeverASidecarFault()
    {
        var listener = new TypedFaultRecorder();
        var sut = Make(Hang, listener);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CollectAsync(sut.SynthesizeStreamingAsync("hi", "af_heart", cts.Token)));

        Assert.Empty(listener.Faults);
        Assert.Empty(listener.StatusFaults);
    }

    [Fact]
    public async Task ConnectionFailure_IsReportedAsTransportFault()
    {
        var listener = new TypedFaultRecorder();
        var sut = Make((_, _) => throw new HttpRequestException("refused"), listener);

        await Assert.ThrowsAsync<HttpRequestException>(
            () => CollectAsync(sut.SynthesizeStreamingAsync("hi", "af_heart")));

        Assert.Equal(SpeechSidecarFaultKind.Transport, Assert.Single(listener.Faults).Kind);
    }

    [Fact]
    public async Task Batch_StreamFailingAfterFirstChunk_DiscardsPartialAudio()
    {
        var listener = new TypedFaultRecorder();
        var sut = Make(Body(new FailingStream([1, 0, 2, 0])), listener);

        Assert.Empty(await sut.SynthesizeAsync("hi", "af_heart"));

        Assert.Equal(SpeechSidecarFaultKind.Stream, Assert.Single(listener.Faults).Kind);
    }

    [Fact]
    public async Task Batch_TransportFailure_ReturnsEmptyForFallback()
    {
        var listener = new TypedFaultRecorder();
        var sut = Make((_, _) => throw new HttpRequestException("refused"), listener);

        Assert.Empty(await sut.SynthesizeAsync("hi", "af_heart"));

        Assert.Equal(SpeechSidecarFaultKind.Transport, Assert.Single(listener.Faults).Kind);
    }

    [Fact]
    public async Task Batch_CallerCancellation_StillPropagates()
    {
        var listener = new TypedFaultRecorder();
        var sut = Make(Hang, listener);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sut.SynthesizeAsync("hi", "af_heart", cts.Token));

        Assert.Empty(listener.Faults);
    }

    [Fact]
    public async Task ValidatedNoContent_IsANeutralNoSpeechNotAFault()
    {
        var listener = new TypedFaultRecorder();
        var sut = Make((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent)), listener);

        var chunks = await CollectAsync(sut.SynthesizeStreamingAsync("?!", "af_heart"));
        var batch = await sut.SynthesizeAsync("?!", "af_heart");

        Assert.All(chunks, c => Assert.True(TtsAudio.IsNoSpeech(c)));
        Assert.True(TtsAudio.IsNoSpeech(batch));
        Assert.Empty(listener.Faults);
        Assert.Empty(listener.StatusFaults);
        Assert.Empty(listener.Successes);
    }

    private static Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> Busy(
        List<DateTime> calls, string? retryAfter, int busyCount)
        => (_, _) =>
        {
            calls.Add(DateTime.UtcNow);
            if (calls.Count <= busyCount)
            {
                var busy = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                if (retryAfter is not null)
                {
                    busy.Headers.TryAddWithoutValidation("Retry-After", retryAfter);
                }

                return Task.FromResult(busy);
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new MemoryStream([1, 0])) });
        };

    [Fact]
    public async Task Busy429_IsRetriedOnceAfterTheBoundedAdvertisedDelayBeforeAnyAudio()
    {
        var listener = new TypedFaultRecorder();
        var calls = new List<DateTime>();
        var sut = Make(Busy(calls, "30", 1), listener);

        var chunks = await CollectAsync(sut.SynthesizeStreamingAsync("hi", "af_heart"));

        Assert.Equal([[1, 0]], chunks);
        Assert.Equal(2, calls.Count);
        Assert.InRange(calls[1] - calls[0], TimeSpan.FromMilliseconds(800), TimeSpan.FromSeconds(3));
        Assert.Empty(listener.StatusFaults);
        Assert.Single(listener.Successes);
    }

    [Fact]
    public async Task PersistentBusy429_IsRetriedExactlyOnceThenReportedOnce()
    {
        var listener = new TypedFaultRecorder();
        var calls = new List<DateTime>();
        var sut = Make(Busy(calls, "0", 5), listener);

        Assert.Empty(await CollectAsync(sut.SynthesizeStreamingAsync("hi", "af_heart")));

        Assert.Equal(2, calls.Count);
        Assert.Equal(429, Assert.Single(listener.StatusFaults));
    }

    [Fact]
    public async Task Busy429WithoutAdvertisedDelay_IsNotRetried()
    {
        var calls = new List<DateTime>();
        var sut = Make(Busy(calls, null, 5), new TypedFaultRecorder());

        Assert.Empty(await CollectAsync(sut.SynthesizeStreamingAsync("hi", "af_heart")));

        Assert.Single(calls);
    }

    [Fact]
    public async Task CallerCancelDuringBusyDelay_AbortsWithoutRetryOrFault()
    {
        var listener = new TypedFaultRecorder();
        var calls = new List<DateTime>();
        var sut = Make(Busy(calls, "1", 5), listener);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => CollectAsync(sut.SynthesizeStreamingAsync("hi", "af_heart", cts.Token)));

        Assert.Single(calls);
        Assert.Empty(listener.Faults);
        Assert.Empty(listener.StatusFaults);
    }
}