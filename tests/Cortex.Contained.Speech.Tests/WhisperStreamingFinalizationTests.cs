using Cortex.Contained.Speech.Stt;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cortex.Contained.Speech.Tests;

public sealed class WhisperStreamingFinalizationTests
{
    private static WhisperStreamingSpeechToText Make(ISpeechToText stt)
        => new(stt, NullLogger<WhisperStreamingSpeechToText>.Instance);

    private static byte[] Pcm(int bytes, byte value = 0x10)
    {
        var data = new byte[bytes];
        Array.Fill(data, value);
        return data;
    }

    [Fact]
    public async Task Finalize_AudioArrivingDuringDecode_IsPreservedForNextUtterance()
    {
        var stt = new GatedStt();
        using var sut = Make(stt);
        sut.AcceptAudio(Pcm(4000, 1));

        var first = sut.GetFinalResultAsync();
        await stt.WaitForCallAsync(0);
        sut.AcceptAudio(Pcm(2000, 2));
        stt.Complete(0, "first");

        Assert.Equal("first", await first);
        var second = sut.GetFinalResultAsync();
        await stt.WaitForCallAsync(1);
        stt.Complete(1, "second");

        Assert.Equal("second", await second);
        Assert.Equal(4000, stt.Calls[0].Length);
        Assert.All(stt.Calls[0], b => Assert.Equal(1, b));
        Assert.Equal(2000, stt.Calls[1].Length);
        Assert.All(stt.Calls[1], b => Assert.Equal(2, b));
    }

    [Fact]
    public async Task Finalize_AfterCompletion_LeavesNoStateForNextUtterance()
    {
        var stt = new GatedStt();
        using var sut = Make(stt);
        sut.AcceptAudio(Pcm(1000));

        var final = sut.GetFinalResultAsync();
        await stt.WaitForCallAsync(0);
        stt.Complete(0, "done");
        await final;

        Assert.Equal(string.Empty, sut.GetPartialResult());
        Assert.Equal(string.Empty, await sut.GetFinalResultAsync());
        Assert.Single(stt.Calls);
    }

    [Fact]
    public async Task LatePartial_FromFinalizedUtterance_DoesNotLeakIntoNextUtterance()
    {
        var stt = new GatedStt();
        using var sut = Make(stt);
        sut.AcceptAudio(Pcm(4000));

        var partial = sut.TranscribePendingAsync();
        await stt.WaitForCallAsync(0);
        var final = sut.GetFinalResultAsync();
        sut.AcceptAudio(Pcm(2000, 2));

        stt.Complete(0, "stale partial words");
        await partial;

        Assert.Equal(string.Empty, sut.GetPartialResult());
        await stt.WaitForCallAsync(1);
        stt.Complete(1, "final text");
        Assert.Equal("final text", await final);
        Assert.Equal(2000, (await NextFinalCallAsync(sut, stt)).Length);
    }

    [Fact]
    public async Task Finalize_Cancelled_DropsOnlyDetachedAudio()
    {
        var stt = new GatedStt();
        using var sut = Make(stt);
        sut.AcceptAudio(Pcm(4000, 1));
        using var cts = new CancellationTokenSource();

        var cancelled = sut.GetFinalResultAsync(cts.Token);
        await stt.WaitForCallAsync(0);
        sut.AcceptAudio(Pcm(2000, 2));
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        Assert.Equal(2000, (await NextFinalCallAsync(sut, stt)).Length);
    }

    [Fact]
    public async Task Finalize_BackendFails_NextUtteranceStartsClean()
    {
        var stt = new GatedStt();
        using var sut = Make(stt);
        sut.AcceptAudio(Pcm(4000, 1));

        var failed = sut.GetFinalResultAsync();
        await stt.WaitForCallAsync(0);
        sut.AcceptAudio(Pcm(2000, 2));
        stt.Fail(0, new HttpRequestException("sidecar down"));

        await Assert.ThrowsAsync<HttpRequestException>(() => failed);
        Assert.Equal("2", string.Join(',', (await NextFinalCallAsync(sut, stt)).Distinct()));
    }

    private static async Task<byte[]> NextFinalCallAsync(WhisperStreamingSpeechToText sut, GatedStt stt)
    {
        var index = stt.Calls.Count;
        var next = sut.GetFinalResultAsync();
        await stt.WaitForCallAsync(index);
        stt.Complete(index, "next");
        await next;
        return stt.Calls[index];
    }

    private sealed class GatedStt : ISpeechToText
    {
        private readonly List<TaskCompletionSource<DetailedTranscription?>> gates = [];
        private readonly object sync = new();

        public List<byte[]> Calls { get; } = [];

        public bool IsReady => true;

        public Task<string?> TranscribeAsync(byte[] pcmData, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<DetailedTranscription?> TranscribeDetailedAsync(
            byte[] pcmData, string? prompt, CancellationToken cancellationToken = default)
        {
            var gate = new TaskCompletionSource<DetailedTranscription?>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (this.sync)
            {
                this.Calls.Add(pcmData);
                this.gates.Add(gate);
            }

            cancellationToken.Register(() => gate.TrySetCanceled(cancellationToken));
            return gate.Task;
        }

        public async Task WaitForCallAsync(int index)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (true)
            {
                lock (this.sync)
                {
                    if (this.gates.Count > index)
                    {
                        return;
                    }
                }

                await Task.Delay(5, timeout.Token);
            }
        }

        public void Complete(int index, string text)
            => this.gates[index].TrySetResult(new DetailedTranscription(text));

        public void Fail(int index, Exception ex) => this.gates[index].TrySetException(ex);

        public void Dispose()
        {
        }
    }
}
